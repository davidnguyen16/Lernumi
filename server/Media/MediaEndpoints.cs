using Lernumi.Api.Access;
using Lernumi.Api.Academic;
using Lernumi.Api.Infrastructure;
using Lernumi.Api.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Lernumi.Api.Media;

public static class MediaEndpoints
{
    private const int MaximumLogoBytes = 5 * 1024 * 1024;

    public static WebApplication MapMediaApi(this WebApplication app)
    {
        var logos = app.MapGroup("/api/v1/institutions/{institution:guid}/logo").WithMetadata(new PlatformAuth());
        logos.MapGet("", ShowLogo);
        logos.MapPost("", StoreLogo);
        logos.MapDelete("", DeleteLogo);
        return app;
    }

    private static async Task<IResult> ShowLogo(Guid institution, Db db, LocalStorage storage)
    {
        var row = await GetInstitution(db, institution);
        if (row.LogoKey is not { } key) throw HttpApi.Missing();
        var path = storage.FilePath(key);
        if (!File.Exists(path)) throw HttpApi.Missing();
        var contentType = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            _ => "application/octet-stream"
        };
        return Results.File(path, contentType);
    }

    private static async Task<IResult> StoreLogo(Guid institution, HttpContext context, Db db, AccessService access, LocalStorage storage)
    {
        await GetInstitution(db, institution);
        await access.Authorize(HttpApi.Actor(context), "institution.settings.update", institution);
        if (!context.Request.HasFormContentType) throw HttpApi.Invalid("logo", "The logo field is required.");
        var form = await context.Request.ReadFormAsync();
        var file = form.Files.GetFile("logo") ?? throw HttpApi.Invalid("logo", "The logo field is required.");
        if (file.Length > MaximumLogoBytes) throw InvalidSize();
        byte[] bytes;
        await using (var stream = file.OpenReadStream())
        {
            try { bytes = await LocalStorage.ReadBoundedAsync(stream, MaximumLogoBytes); }
            catch (InvalidDataException) { throw InvalidSize(); }
        }
        var extension = LogoExtension(bytes) ?? throw HttpApi.Invalid("logo", "The logo field must be a JPG, PNG, or WebP image.");
        var key = $"institution-logos/{institution}/{Guid.CreateVersion7():N}.{extension}";
        try { await storage.WriteAsync(key, bytes); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw HttpApi.Error(503, "Could not store the logo.");
        }

        Institution row;
        string? oldKey = null;
        try
        {
            row = await db.Transaction(async () =>
            {
                oldKey = (await LockInstitution(db, institution)).LogoKey;
                await db.Context.Institutions.Where(row => row.Id == institution).ExecuteUpdateAsync(setters => setters
                    .SetProperty(row => row.LogoKey, key).SetProperty(row => row.UpdatedAt, DateTime.UtcNow));
                return await GetInstitution(db, institution);
            });
        }
        catch
        {
            storage.Delete(key);
            throw;
        }
        if (oldKey is not null) storage.Delete(oldKey);
        return HttpApi.Data(Resource(context.Request, row));
    }

    private static async Task<IResult> DeleteLogo(Guid institution, HttpContext context, Db db, AccessService access, LocalStorage storage)
    {
        await GetInstitution(db, institution);
        await access.Authorize(HttpApi.Actor(context), "institution.settings.update", institution);
        var oldKey = await db.Transaction(async () =>
        {
            var row = await LockInstitution(db, institution);
            var key = row.LogoKey;
            if (key is not null)
                await db.Context.Institutions.Where(row => row.Id == institution).ExecuteUpdateAsync(setters => setters
                    .SetProperty(row => row.LogoKey, (string?)null).SetProperty(row => row.UpdatedAt, DateTime.UtcNow));
            return key;
        });
        if (oldKey is not null) storage.Delete(oldKey);
        return Results.NoContent();
    }

    private static async Task<Institution> GetInstitution(Db db, Guid id) =>
        await db.Context.Institutions.SingleOrDefaultAsync(row => row.Id == id) ?? throw HttpApi.Missing();

    private static async Task<Institution> LockInstitution(Db db, Guid id) =>
        await db.Context.Institutions.FromSql($"select * from institutions where id = {id} for update")
            .SingleOrDefaultAsync() ?? throw HttpApi.Missing();

    private static object Resource(HttpRequest request, Institution row) => new
    {
        id = row.Id, name = row.Name, website = row.Website,
        logoUrl = row.LogoKey is null ? null : $"{request.Scheme}://{request.Host}{request.PathBase}/api/v1/institutions/{row.Id}/logo",
        createdAt = HttpApi.Iso(row.CreatedAt), updatedAt = HttpApi.Iso(row.UpdatedAt)
    };

    private static ApiException InvalidSize() => HttpApi.Invalid("logo", "The logo field must not be greater than 5120 kilobytes.");

    private static string? LogoExtension(ReadOnlySpan<byte> bytes)
    {
        ReadOnlySpan<byte> png = [137, 80, 78, 71, 13, 10, 26, 10];
        if (bytes.Length >= 24 && bytes.StartsWith(png) && bytes[12..16].SequenceEqual("IHDR"u8)) return "png";
        if (bytes.Length >= 4 && bytes[0] == 255 && bytes[1] == 216 && bytes[2] == 255) return "jpg";
        if (bytes.Length >= 16 && bytes.StartsWith("RIFF"u8) && bytes[8..12].SequenceEqual("WEBP"u8) &&
            (bytes[12..16].SequenceEqual("VP8 "u8) || bytes[12..16].SequenceEqual("VP8L"u8) || bytes[12..16].SequenceEqual("VP8X"u8))) return "webp";
        return null;
    }
}
