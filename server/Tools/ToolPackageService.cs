using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lernumi.Api.Infrastructure;
using Lernumi.Api.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Lernumi.Api.Tools;

public sealed partial class ToolPackageService(Db db, LocalStorage storage, ILogger<ToolPackageService> logger)
{
    public const int MaxArchiveBytes = 25 * 1024 * 1024;
    private const int MaxUnpackedBytes = 100 * 1024 * 1024;
    private const int MaxFiles = 2000;
    private const int MaxManifestBytes = 16384;
    private static readonly uint[] CrcTable = CreateCrcTable();

    public async Task<ToolVersion> Upload(Guid userId, Guid toolId, IFormFile file, string? notes, bool activate = true)
    {
        if (file.Length > MaxArchiveBytes) throw Invalid("Packages must not exceed 25 MiB.");
        await using var archiveStream = file.OpenReadStream();
        using var buffer = archiveStream.CanSeek ? null : await BufferArchive(archiveStream);
        var source = buffer ?? archiveStream;
        if (source.Length > MaxArchiveBytes) throw Invalid("Packages must not exceed 25 MiB.");
        using var zip = Open(source);
        var entries = ReadEntries(zip, out var unpackedSize);
        var code = await db.Context.Tools.Where(tool => tool.Id == toolId).Select(tool => tool.Code).SingleOrDefaultAsync()
            ?? throw HttpApi.Missing();
        var manifest = await ReadManifest(entries, code);
        var version = manifest.GetProperty("version").GetString()!;
        var id = Guid.CreateVersion7();
        var prefix = $"tool-assets/{toolId}/{id}";
        var archiveKey = $"tool-packages/{toolId}/{id}.zip";
        var hasStoredFiles = false;
        try
        {
            return await db.Transaction(async () =>
            {
                if (await db.One("select id from tools where id = @toolId for update", new { toolId }) is null) throw HttpApi.Missing();
                if (await db.Context.ToolVersions.AnyAsync(row => row.ToolId == toolId && row.Version == version))
                    throw Invalid("This immutable version already exists. Use a new version number.");

                source.Position = 0;
                var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(source));
                source.Position = 0;
                hasStoredFiles = true;
                await storage.WriteAsync(archiveKey, source, MaxArchiveBytes);
                var actualUnpackedSize = 0L;
                foreach (var entry in entries.Values)
                {
                    if (entry.FullName.EndsWith('/')) continue;
                    var remaining = Math.Min(MaxUnpackedBytes - actualUnpackedSize, DocumentService.MaxFileBytes);
                    var bytes = await ReadEntry(entry, remaining, "Could not safely expand the archive.");
                    actualUnpackedSize += bytes.Length;
                    await storage.WriteAsync($"{prefix}/{entry.FullName}", bytes);
                }

                await db.Add(new ToolVersion
                {
                    Id = id, ToolId = toolId, CreatedById = userId, Version = version,
                    EntryPath = manifest.GetProperty("entry").GetString()!, Manifest = manifest.GetRawText(),
                    ArchiveKey = archiveKey, StoragePrefix = prefix, Sha256 = hash,
                    CompressedSize = checked((int)source.Length), UnpackedSize = unpackedSize,
                    FileCount = entries.Count, ReleaseNotes = notes, CreatedAt = DateTime.UtcNow
                });
                if (activate)
                    await db.Context.Tools.Where(row => row.Id == toolId).ExecuteUpdateAsync(setters => setters
                        .SetProperty(row => row.ActiveVersionId, id).SetProperty(row => row.UpdatedAt, DateTime.UtcNow));
                return await db.Context.ToolVersions.SingleAsync(row => row.Id == id);
            });
        }
        catch
        {
            if (hasStoredFiles) RemoveStoredPackage(prefix, archiveKey);
            throw;
        }
    }

    internal void RemoveStoredPackage(ToolVersion row) => RemoveStoredPackage(row.StoragePrefix, row.ArchiveKey);

    private void RemoveStoredPackage(string prefix, string archiveKey)
    {
        try { storage.DeleteDirectory(prefix); storage.Delete(archiveKey); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(error, "Could not remove a failed tool package at {Prefix}", prefix);
        }
    }

    public static bool SafePath(string path)
    {
        if (path.Length == 0 || path.Any(ch => ch < 32 || ch is '\u007f' or '\\' or ':')) return false;
        foreach (var part in path.Split('/'))
        {
            var lower = part.ToLowerInvariant();
            if (lower is "" or "." or ".." or ".git" or "node_modules" || lower.StartsWith(".env", StringComparison.Ordinal))
                return false;
            if (OperatingSystem.IsWindows() && (part.EndsWith('.') || part.EndsWith(' ') ||
                part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || DeviceName().IsMatch(part)))
                return false;
        }
        return true;
    }

    private static ZipArchive Open(Stream stream)
    {
        try { return new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true); }
        catch (InvalidDataException) { throw Invalid("Upload a valid ZIP archive."); }
    }

    private static async Task<MemoryStream> BufferArchive(Stream source)
    {
        try { return new MemoryStream(await LocalStorage.ReadBoundedAsync(source, MaxArchiveBytes), writable: false); }
        catch (InvalidDataException) { throw Invalid("Packages must not exceed 25 MiB."); }
    }

    private static Dictionary<string, ZipArchiveEntry> ReadEntries(ZipArchive zip, out int unpackedSize)
    {
        unpackedSize = 0;
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
        var paths = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        try
        {
            if (zip.Entries.Count > MaxFiles) throw Invalid("Packages may contain at most 2,000 entries.");
            foreach (var entry in zip.Entries)
            {
                var name = entry.FullName;
                var path = name.TrimEnd('/');
                if (!SafePath(path) || !paths.Add(name) || !entries.TryAdd(name, entry))
                    throw Invalid("The archive contains unsafe or duplicate paths.");
                if (((entry.ExternalAttributes >> 16) & 0xf000) == 0xa000 || entry.IsEncrypted)
                    throw Invalid("Symlinks and encrypted entries are not supported.");
                if (entry.Length > DocumentService.MaxFileBytes) throw Invalid("Each package file must be at most 20 MiB.");
                unpackedSize += checked((int)entry.Length);
                if (unpackedSize > MaxUnpackedBytes) throw Invalid("Expanded package exceeds 100 MiB.");
            }
        }
        catch (InvalidDataException) { throw Invalid("Upload a valid ZIP archive."); }

        foreach (var name in paths)
        {
            var path = name.TrimEnd('/');
            if (name != path && paths.Contains(path))
                throw Invalid("The archive contains unsafe or duplicate paths.");
            for (var slash = path.IndexOf('/'); slash >= 0; slash = path.IndexOf('/', slash + 1))
                if (paths.Contains(path[..slash])) throw Invalid("The archive contains unsafe or duplicate paths.");
        }
        return entries;
    }

    private static async Task<JsonElement> ReadManifest(IReadOnlyDictionary<string, ZipArchiveEntry> entries, string code)
    {
        const string missing = "A tool.json manifest is required at the ZIP root.";
        if (!entries.TryGetValue("tool.json", out var manifestEntry) || manifestEntry.Length > MaxManifestBytes)
            throw Invalid(missing);
        var bytes = await ReadEntry(manifestEntry, MaxManifestBytes, missing);
        JsonDocument parsed;
        try { parsed = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32 }); }
        catch (JsonException) { throw Invalid("tool.json must be valid JSON."); }
        using (parsed)
        {
            var manifest = parsed.RootElement;
            string[] allowed = ["schemaVersion", "code", "version", "entry"];
            if (manifest.ValueKind != JsonValueKind.Object ||
                manifest.EnumerateObject().Any(field => !allowed.Contains(field.Name, StringComparer.Ordinal)) ||
                !manifest.TryGetProperty("schemaVersion", out var schemaVersion) || schemaVersion.ValueKind != JsonValueKind.Number ||
                !schemaVersion.TryGetInt32(out var schemaNumber) || schemaNumber != 1 ||
                StringField(manifest, "code") != code ||
                StringField(manifest, "version") is not { } version || version.Length > 80 || !SemanticVersion().IsMatch(version) ||
                StringField(manifest, "entry") is not { } entry || !SafePath(entry) ||
                Encoding.UTF8.GetByteCount(entry) > 300 || !HtmlEntry().IsMatch(entry) || !entries.ContainsKey(entry))
            {
                throw Invalid("Manifest must specify schemaVersion 1, the matching code, a semantic version and an existing HTML entry.");
            }
            return manifest.Clone();
        }
    }

    private static string? StringField(JsonElement json, string name) =>
        json.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;

    private static async Task<byte[]> ReadEntry(ZipArchiveEntry entry, long size, string message)
    {
        try
        {
            await using var stream = entry.Open();
            var bytes = await LocalStorage.ReadBoundedAsync(stream, size);
            if (bytes.LongLength != entry.Length || EntryCrc(bytes) != entry.Crc32) throw Invalid(message);
            return bytes;
        }
        catch (InvalidDataException) { throw Invalid(message); }
        catch (NotSupportedException) { throw Invalid("Symlinks and encrypted entries are not supported."); }
    }

    private static uint[] CreateCrcTable()
    {
        // ZIP entries use the reflected CRC-32 polynomial.
        var values = new uint[256];
        for (uint value = 0; value < 256; value++)
        {
            var crc = value;
            for (var bit = 0; bit < 8; bit++) crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0u : 0xedb88320u);
            values[value] = crc;
        }
        return values;
    }

    private static uint EntryCrc(ReadOnlySpan<byte> data)
    {
        var crc = uint.MaxValue;
        foreach (var value in data) crc = (crc >> 8) ^ CrcTable[(crc ^ value) & 0xff];
        return ~crc;
    }

    private static ApiException Invalid(string message) => HttpApi.Invalid("package", message);

    [GeneratedRegex(@"^[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z.-]+)?(?:\+[0-9A-Za-z.-]+)?\z")]
    private static partial Regex SemanticVersion();

    [GeneratedRegex(@"\.html?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HtmlEntry();

    [GeneratedRegex(@"^(?:con|prn|aux|nul|com[1-9¹²³]|lpt[1-9¹²³])(?:\.|\z)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DeviceName();
}
