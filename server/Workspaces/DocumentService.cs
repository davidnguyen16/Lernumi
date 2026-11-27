using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Lernumi.Api.Infrastructure;
using Lernumi.Api.Tools;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Lernumi.Api.Workspaces;

public sealed partial class DocumentService(Db db, LocalStorage storage)
{
    public const int MaxFileBytes = 20 * 1024 * 1024;
    private static readonly FileExtensionContentTypeProvider ContentTypes = new();

    public async Task<Document> Create(Guid workspaceId, HttpRequest request)
    {
        var input = await RequestFields.Read(request);
        var file = input.File("file");
        var name = input.String("name", 255) ?? file?.FileName;
        if (name is null || name.EnumerateRunes().Count() > 255)
            throw HttpApi.Invalid("name", "Supply a filename of at most 255 characters.");
        ValidateName(name);

        var kind = input.Has("entryKind") ? input.String("entryKind", required: true) : "FILE";
        if (kind is not "FILE" and not "FOLDER") throw HttpApi.Invalid("entryKind", "The selected entry kind is invalid.");
        var parent = input.Id("parentFolderId");
        var reuseExisting = input.Boolean("reuseExisting");
        var content = input.String("content", trim: false);
        if (file is not null && kind == "FOLDER") throw HttpApi.Invalid("file", "The file field is prohibited when entry kind is FOLDER.");
        if (content is not null && (kind == "FOLDER" || file is not null)) throw HttpApi.Invalid("content", "The content field is prohibited.");
        byte[] bytes;
        string? mime = null;
        if (file is not null)
        {
            await using var stream = file.OpenReadStream();
            bytes = await ReadBytes(stream, file.Length);
            mime = InferMediaType(file.FileName, bytes);
        }
        else
        {
            bytes = Encoding.UTF8.GetBytes(content ?? "");
            if (bytes.Length > MaxFileBytes) throw HttpApi.Invalid("file", "Files must not exceed 20 MiB.");
        }

        try
        {
            return await db.Transaction(async () =>
            {
                await LockEditableWorkspace(workspaceId);
                await ValidateParent(workspaceId, parent);
                var existing = await db.Context.Documents.SingleOrDefaultAsync(document =>
                    document.WorkspaceId == workspaceId && document.ParentFolderId == parent && document.Name == name);
                if (existing is not null && reuseExisting && kind == "FOLDER" && existing.EntryKind == "FOLDER") return existing;
                if (existing is not null) throw DuplicateName();

                var id = Guid.CreateVersion7();
                var now = DateTime.UtcNow;
                var document = new Document
                {
                    Id = id, WorkspaceId = workspaceId, Name = name, ParentFolderId = parent,
                    EntryKind = kind, CreatedAt = now, UpdatedAt = now
                };
                if (kind == "FILE")
                {
                    var hash = Hash(bytes);
                    var key = $"documents/{workspaceId}/{id}/{hash}";
                    await Persist(key, bytes);
                    document.ContentKey = key;
                    document.ContentHash = hash;
                    document.MimeType = mime ?? "text/plain";
                    document.SizeBytes = bytes.Length;
                }
                await db.Add(document);
                return (await Get(workspaceId, id))!;
            });
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw DuplicateName();
        }
    }

    public async Task<Document> Update(Guid workspaceId, Guid id, HttpRequest request)
    {
        var input = await RequestFields.Read(request);
        if (!input.Has("name") && !input.Has("parentFolderId")) throw HttpApi.Invalid("name", "Provide a name or parentFolderId.");
        var name = input.String("name", 255, required: input.Has("name"));
        if (name is not null) ValidateName(name);
        var parent = input.Id("parentFolderId");
        try
        {
            return await db.Transaction(async () =>
            {
                await LockEditableWorkspace(workspaceId);
                var row = await LockDocument(workspaceId, id);
                var nextParent = row.ParentFolderId;
                if (input.Has("parentFolderId"))
                {
                    await ValidateParent(workspaceId, parent);
                    for (var cursor = parent; cursor is not null;)
                    {
                        if (cursor == id) throw HttpApi.Invalid("parentFolderId", "A folder cannot be moved into itself or its descendants.");
                        var ancestor = cursor.Value;
                        cursor = await db.Context.Documents.Where(document => document.Id == ancestor)
                            .Select(document => document.ParentFolderId).SingleOrDefaultAsync();
                    }
                    nextParent = parent;
                }
                var nextName = name ?? row.Name;
                if (nextName == row.Name && nextParent == row.ParentFolderId) return row;
                await db.Context.Documents.Where(document => document.Id == id).ExecuteUpdateAsync(setters => setters
                    .SetProperty(document => document.Name, nextName)
                    .SetProperty(document => document.ParentFolderId, nextParent)
                    .SetProperty(document => document.UpdatedAt, DateTime.UtcNow));
                return (await Get(workspaceId, id))!;
            });
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw DuplicateName();
        }
    }

    public async Task<Document> Overwrite(Guid workspaceId, Guid id, HttpRequest request)
    {
        var bytes = await ReadBytes(request.Body, request.ContentLength);
        var mime = request.ContentType?.Split(';', 2)[0].Trim().ToLowerInvariant();
        if (mime is not null && (mime.Length > 150 || !MimePattern().IsMatch(mime)))
            throw HttpApi.Invalid("contentType", "Supply a valid media type of at most 150 bytes.");
        if (!request.Headers.TryGetValue("If-Match", out var ifMatch))
            throw new ToolApiException("PRECONDITION_REQUIRED", "Supply the current ETag in If-Match.", 428);
        return await db.Transaction(async () =>
        {
            await LockEditableWorkspace(workspaceId);
            var row = await LockDocument(workspaceId, id);
            EnsureFile(row);
            var existingHash = row.ContentHash;
            if (!string.Equals(existingHash ?? "", ifMatch.ToString().Trim('"'), StringComparison.Ordinal))
            {
                throw new ToolApiException("PRECONDITION_FAILED", "The document has changed. Reload before saving.", 412,
                    new { currentContentHash = existingHash });
            }
            var hash = Hash(bytes);
            var key = $"documents/{workspaceId}/{id}/{hash}";
            await Persist(key, bytes);
            mime ??= row.MimeType;
            if (existingHash == hash && mime == row.MimeType) return row;
            var size = bytes.Length;
            await db.Context.Documents.Where(document => document.Id == id).ExecuteUpdateAsync(setters => setters
                .SetProperty(document => document.ContentKey, key)
                .SetProperty(document => document.ContentHash, hash)
                .SetProperty(document => document.MimeType, mime)
                .SetProperty(document => document.SizeBytes, size)
                .SetProperty(document => document.UpdatedAt, DateTime.UtcNow));
            return (await Get(workspaceId, id))!;
        });
    }

    public async Task Delete(Guid workspaceId, Guid[] ids)
    {
        await db.Transaction(async () =>
        {
            await LockEditableWorkspace(workspaceId);
            var rows = db.Context.Documents.Where(document => document.WorkspaceId == workspaceId && ids.Contains(document.Id));
            if (await rows.CountAsync() != ids.Length) throw HttpApi.Missing();
            await rows.ExecuteDeleteAsync();
        });
    }

    public Task<Document?> Get(Guid workspaceId, Guid id) => db.Context.Documents.SingleOrDefaultAsync(document =>
        document.WorkspaceId == workspaceId && document.Id == id);

    public Task<bool> IsFolder(Guid workspaceId, Guid id) => db.Context.Documents.AnyAsync(document =>
        document.WorkspaceId == workspaceId && document.Id == id && document.EntryKind == "FOLDER");

    public string ContentPath(Document row)
    {
        EnsureFile(row);
        if (row.ContentKey is not { } key) throw HttpApi.Error(404, "Document content not found.");
        var path = storage.FilePath(key);
        if (!File.Exists(path)) throw HttpApi.Error(404, "Document content not found.");
        return path;
    }

    public static object Resource(Document row) => new
    {
        id = row.Id, name = row.Name, workspaceId = row.WorkspaceId,
        parentFolderId = row.ParentFolderId, entryKind = row.EntryKind,
        contentHash = row.ContentHash, mimeType = row.MimeType, sizeBytes = row.SizeBytes,
        createdAt = HttpApi.Iso(row.CreatedAt), updatedAt = HttpApi.Iso(row.UpdatedAt)
    };

    public static string ETag(Document row) => $"\"{row.ContentHash}\"";

    private async Task<Document> LockDocument(Guid workspaceId, Guid id) =>
        await db.Context.Documents.FromSql($"select * from documents where workspace_id = {workspaceId} and id = {id} for update")
            .SingleOrDefaultAsync() ?? throw HttpApi.Missing();

    private async Task LockEditableWorkspace(Guid workspaceId)
    {
        var attempt = await db.One("""
            select a.submit_at from assignment_workspaces aw join assessment_attempts a on a.id = aw.attempt_id
            where aw.workspace_id = @workspaceId for update of a
            """, new { workspaceId });
        if (attempt?["submit_at"] is not null)
            throw new ToolApiException("WORKSPACE_READ_ONLY", "Submitted assessment workspaces cannot be modified.", 403);
        if (await db.One("select id from workspaces where id = @workspaceId for update", new { workspaceId }) is null)
            throw HttpApi.Missing();
    }

    private async Task ValidateParent(Guid workspaceId, Guid? parent)
    {
        if (parent is { } id && !await IsFolder(workspaceId, id))
            throw HttpApi.Invalid("parentFolderId", "Choose a folder in this workspace.");
    }

    private async Task Persist(string key, byte[] bytes)
    {
        try { await storage.WriteAsync(key, bytes); }
        catch (IOException) { throw new ToolApiException("STORAGE_UNAVAILABLE", "Could not persist document content.", 503); }
        catch (UnauthorizedAccessException) { throw new ToolApiException("STORAGE_UNAVAILABLE", "Could not persist document content.", 503); }
    }

    private static void EnsureFile(Document row)
    {
        if (row.EntryKind != "FILE") throw HttpApi.Error(422, "Folders have no content.");
    }

    private static void ValidateName(string name)
    {
        if (name.Length == 0 || name is "." or ".." || name.Any(ch => ch < 32 || ch is '\u007f' or '/' or '\\'))
            throw HttpApi.Invalid("name", "Use a single filename without path separators or control characters.");
    }

    private static async Task<byte[]> ReadBytes(Stream source, long? length)
    {
        if (length > MaxFileBytes) throw HttpApi.Invalid("file", "Files must not exceed 20 MiB.");
        try { return await LocalStorage.ReadBoundedAsync(source, MaxFileBytes); }
        catch (InvalidDataException) { throw HttpApi.Invalid("file", "Files must not exceed 20 MiB."); }
    }

    private static string InferMediaType(string fileName, byte[] bytes)
    {
        if (bytes.Length == 0) return "application/x-empty";
        if (ContentTypes.TryGetContentType(fileName, out var mime)) return mime;
        if (bytes.All(value => value is 9 or 10 or 13 || value >= 32 && value < 127)) return "text/plain";
        return "application/octet-stream";
    }

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static ApiException DuplicateName() => HttpApi.Invalid("name", "An entry with this name already exists in this folder.");

    [GeneratedRegex(@"^[a-z0-9][a-z0-9!#$&^_.+-]*/[a-z0-9][a-z0-9!#$&^_.+-]*\z")]
    private static partial Regex MimePattern();
}
