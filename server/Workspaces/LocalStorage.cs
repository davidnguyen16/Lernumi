namespace Lernumi.Api.Workspaces;

public sealed class LocalStorage(IConfiguration configuration, IWebHostEnvironment environment)
{
    private readonly string root = Path.GetFullPath(
        Path.Combine(configuration["STORAGE_PATH"] ?? Path.Combine(environment.ContentRootPath, "storage"), "app", "private"));

    public string FilePath(string key)
    {
        if (key.Length == 0 || Path.IsPathRooted(key) || key.Contains('\\') ||
            key.Split('/').Any(part => part.Length == 0 || part is "." or ".."))
        {
            throw new ArgumentException("Invalid storage key.", nameof(key));
        }

        var path = Path.GetFullPath(Path.Combine(root, key));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!path.StartsWith(root + Path.DirectorySeparatorChar, comparison))
        {
            throw new ArgumentException("Invalid storage key.", nameof(key));
        }

        return path;
    }

    public Task WriteAsync(string key, ReadOnlyMemory<byte> bytes) =>
        WriteAtomicAsync(key, destination => destination.WriteAsync(bytes).AsTask());

    public Task WriteAsync(string key, Stream source, long maxSize) =>
        WriteAtomicAsync(key, destination => CopyBoundedAsync(source, destination, maxSize));

    private async Task WriteAtomicAsync(string key, Func<Stream, Task> write)
    {
        var path = FilePath(key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.CreateVersion7() + ".tmp";
        try
        {
            await using (var destination = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await write(destination);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public static async Task<byte[]> ReadBoundedAsync(Stream source, long maxSize)
    {
        using var destination = new MemoryStream();
        await CopyBoundedAsync(source, destination, maxSize);
        return destination.ToArray();
    }

    private static async Task CopyBoundedAsync(Stream source, Stream destination, long maxSize)
    {
        var buffer = new byte[81920];
        long size = 0;
        int read;
        while ((read = await source.ReadAsync(buffer)) > 0)
        {
            size += read;
            if (size > maxSize) throw new InvalidDataException("The file exceeds its permitted size.");
            await destination.WriteAsync(buffer.AsMemory(0, read));
        }
    }

    public void Delete(string key) => File.Delete(FilePath(key));

    public void DeleteDirectory(string key)
    {
        var path = FilePath(key);
        if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
    }
}
