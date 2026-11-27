using System.Text.Json;
using System.Text.RegularExpressions;
using Lernumi.Api.Access;
using Lernumi.Api.Infrastructure;
using Lernumi.Api.Workspaces;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Lernumi.Api.Tools;

public static partial class ToolEndpoints
{
    public static WebApplication MapToolApi(this WebApplication app)
    {
        var catalog = app.MapGroup("/api/v1/tools").WithMetadata(new PlatformAuth());
        catalog.MapGet("", Index);
        catalog.MapGet("/{tool:guid}", Show);

        var admin = app.MapGroup("/api/v1/admin/tools").WithMetadata(new PlatformAuth());
        admin.MapGet("", Index);
        admin.MapPost("", Store);
        admin.MapGet("/{tool:guid}", Show);
        admin.MapMethods("/{tool:guid}", ["PATCH", "PUT"], Update);
        admin.MapDelete("/{tool:guid}", Destroy);
        admin.MapGet("/{tool:guid}/versions", Versions);
        admin.MapPost("/{tool:guid}/versions", Upload);
        admin.MapPost("/{tool:guid}/versions/{version:guid}/activate", Activate);
        admin.MapGet("/{tool:guid}/versions/{version:guid}/download", Download);

        app.MapToolRuntimeApi();
        app.MapToolAssets();
        return app;
    }

    private static async Task<IResult> Index(HttpContext context, Db db, AccessService access)
    {
        var admin = await CanReadCatalog(context, access);
        var request = context.Request;
        var search = RequestFields.Text(request, "search", 200);
        var page = RequestFields.Int(request, "page", 1, 1, int.MaxValue);
        var perPage = RequestFields.Int(request, "per_page", 15, 1, 100);
        var query = db.Context.Tools.Where(tool => admin || tool.ActiveVersionId != null);
        if (search is not null)
        {
            var pattern = Db.ContainsPattern(search);
            query = query.Where(tool => EF.Functions.ILike(tool.Name, pattern, "\\"));
        }
        var total = await query.CountAsync();
        var offset = ((long)page - 1) * perPage;
        if (offset >= total) return HttpApi.Page(Array.Empty<object>(), page, perPage, total);
        var rows = await CatalogRows(db, query.OrderBy(tool => tool.Name).ThenBy(tool => tool.Id)
            .Skip((int)offset).Take(perPage), admin).ToListAsync();
        var activeIds = rows.Select(row => row.Tool.ActiveVersionId).OfType<Guid>().Distinct().ToArray();
        var activeVersions = activeIds.Length == 0 ? new Dictionary<Guid, ToolVersion>() :
            await db.Context.ToolVersions.Where(version => activeIds.Contains(version.Id)).ToDictionaryAsync(version => version.Id);
        var result = rows.Select(row => Resource(row.Tool, activeVersions.GetValueOrDefault(row.Tool.ActiveVersionId ?? Guid.Empty), counts: row.Counts));
        return HttpApi.Page(result, page, perPage, total);
    }

    private static async Task<IResult> Show(Guid tool, HttpContext context, Db db, AccessService access)
    {
        var admin = await CanReadCatalog(context, access);
        var row = await CatalogRows(db, db.Context.Tools.Where(row => row.Id == tool), admin).SingleOrDefaultAsync() ?? throw HttpApi.Missing();
        if (!admin && row.Tool.ActiveVersionId is null) throw HttpApi.Missing();
        var versions = admin ? await db.Context.ToolVersions.Where(row => row.ToolId == tool).ToListAsync() : null;
        return HttpApi.Data(Resource(row.Tool, await ActiveVersion(db, row.Tool), versions, row.Counts));
    }

    private static async Task<IResult> Store(HttpContext context, Db db, AccessService access, ToolPackageService packages)
    {
        var userId = await RequireAdmin(context, access);
        var input = await RequestFields.Read(context.Request);
        var code = input.String("code", 40, required: true)!;
        if (code.Length < 2 || !ToolCode().IsMatch(code)) throw HttpApi.Invalid("code", "The code field format is invalid.");
        var name = input.String("name", 200, required: true)!;
        var description = input.String("description", 2000);
        var codeBaseLocation = CodeLocation(input);
        var (file, notes, activate) = PackageInput(input);
        var id = Guid.CreateVersion7();
        if (await db.Context.Tools.AnyAsync(tool => tool.Code == code))
            throw HttpApi.Invalid("code", "The code has already been taken.");
        ToolVersion? savedVersion = null;
        try
        {
            await db.Transaction(async () =>
            {
                var now = DateTime.UtcNow;
                await db.Add(new Tool
                {
                    Id = id, Code = code, Name = name, Description = description,
                    CodeBaseLocation = codeBaseLocation, CreatedAt = now, UpdatedAt = now
                });
                if (file is not null) savedVersion = await packages.Upload(userId, id, file, notes, activate);
            });
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.UniqueViolation && error.ConstraintName == "tools_code_unique")
        {
            if (savedVersion is not null) packages.RemoveStoredPackage(savedVersion);
            throw HttpApi.Invalid("code", "The code has already been taken.");
        }
        catch
        {
            if (savedVersion is not null) packages.RemoveStoredPackage(savedVersion);
            throw;
        }
        var row = await GetTool(db, id);
        return HttpApi.Data(Resource(row, await ActiveVersion(db, row)), 201);
    }

    private static async Task<IResult> Update(Guid tool, HttpContext context, Db db, AccessService access)
    {
        await RequireAdmin(context, access);
        var row = await GetTool(db, tool);
        var input = await RequestFields.Read(context.Request);
        if (input.String("code") is not null) throw HttpApi.Invalid("code", "The code field is prohibited.");
        _ = PackageInput(input);
        var name = input.Has("name") ? input.String("name", 200, required: true)! : row.Name;
        var description = input.Has("description") ? input.String("description", 2000) : row.Description;
        var codeBaseLocation = input.Has("codeBaseLocation") ? CodeLocation(input) : row.CodeBaseLocation;
        if (name != row.Name || description != row.Description || codeBaseLocation != row.CodeBaseLocation)
        {
            var updated = await db.Context.Tools.Where(item => item.Id == tool).ExecuteUpdateAsync(setters =>
            {
                if (name != row.Name) setters.SetProperty(item => item.Name, name);
                if (description != row.Description) setters.SetProperty(item => item.Description, description);
                if (codeBaseLocation != row.CodeBaseLocation) setters.SetProperty(item => item.CodeBaseLocation, codeBaseLocation);
                setters.SetProperty(item => item.UpdatedAt, DateTime.UtcNow);
            });
            if (updated == 0) throw HttpApi.Missing();
            row = await GetTool(db, tool);
        }
        return HttpApi.Data(Resource(row, await ActiveVersion(db, row)));
    }

    private static async Task<IResult> Destroy(Guid tool, HttpContext context, Db db, AccessService access)
    {
        await RequireAdmin(context, access);
        await db.Transaction(async () =>
        {
            if (await db.One("select id from tools where id = @tool for update", new { tool }) is null) throw HttpApi.Missing();
            if (await db.Context.ToolVersions.AnyAsync(version => version.ToolId == tool) ||
                await db.Context.AssessmentAllowedTools.AnyAsync(allow => allow.ToolId == tool))
            {
                throw HttpApi.Error(409, "Versioned or assessment-linked tools are retained.");
            }
            await db.Context.Tools.Where(item => item.Id == tool).ExecuteDeleteAsync();
        });
        return Results.NoContent();
    }

    private static async Task<IResult> Versions(Guid tool, HttpContext context, Db db, AccessService access)
    {
        await RequireAdmin(context, access);
        await GetTool(db, tool);
        var page = int.TryParse(context.Request.Query["page"], out var requestedPage) && requestedPage > 0 ? requestedPage : 1;
        const int perPage = 20;
        var query = db.Context.ToolVersions.Where(version => version.ToolId == tool);
        var total = await query.CountAsync();
        var offset = ((long)page - 1) * perPage;
        if (offset >= total) return HttpApi.Page(Array.Empty<object>(), page, perPage, total);
        var rows = await query.OrderByDescending(version => version.CreatedAt).ThenBy(version => version.Id)
            .Skip((int)offset).Take(perPage).ToListAsync();
        return HttpApi.Page(rows.Select(VersionResource), page, perPage, total);
    }

    private static async Task<IResult> Upload(Guid tool, HttpContext context, Db db, AccessService access, ToolPackageService packages)
    {
        var userId = await RequireAdmin(context, access);
        await GetTool(db, tool);
        var (file, notes, activate) = PackageInput(await RequestFields.Read(context.Request));
        if (file is null) throw HttpApi.Invalid("package", "The package field is required.");
        return HttpApi.Data(VersionResource(await packages.Upload(userId, tool, file, notes, activate)), 201);
    }

    private static async Task<IResult> Activate(Guid tool, Guid version, HttpContext context, Db db, AccessService access)
    {
        await RequireAdmin(context, access);
        var active = await GetVersion(db, tool, version);
        var updated = await db.Context.Tools.Where(item => item.Id == tool).ExecuteUpdateAsync(setters => setters
            .SetProperty(item => item.ActiveVersionId, version)
            .SetProperty(item => item.UpdatedAt, item => item.ActiveVersionId == version ? item.UpdatedAt : DateTime.UtcNow));
        if (updated == 0) throw HttpApi.Missing();
        var row = await GetTool(db, tool);
        return HttpApi.Data(Resource(row, active));
    }

    private static async Task<IResult> Download(Guid tool, Guid version, HttpContext context, Db db, AccessService access, LocalStorage storage)
    {
        await RequireAdmin(context, access);
        var toolRow = await GetTool(db, tool);
        var archive = await GetVersion(db, tool, version);
        var path = storage.FilePath(archive.ArchiveKey);
        if (!File.Exists(path)) throw HttpApi.Missing();
        return Results.File(path, "application/zip", $"{toolRow.Code}-{archive.Version}.zip");
    }

    private static async Task<bool> CanReadCatalog(HttpContext context, AccessService access)
    {
        var admin = await access.IsAdmin(HttpApi.Actor(context));
        if (!admin && context.Request.Path.StartsWithSegments("/api/v1/admin")) throw HttpApi.Error(403, "Forbidden");
        return admin;
    }

    private static async Task<Guid> RequireAdmin(HttpContext context, AccessService access)
    {
        var userId = HttpApi.Actor(context);
        if (!await access.IsAdmin(userId)) throw HttpApi.Error(403, "Forbidden");
        return userId;
    }

    private static async Task<Tool> GetTool(Db db, Guid id) =>
        await db.Context.Tools.SingleOrDefaultAsync(tool => tool.Id == id) ?? throw HttpApi.Missing();

    private static async Task<ToolVersion> GetVersion(Db db, Guid tool, Guid version) =>
        await db.Context.ToolVersions.SingleOrDefaultAsync(row => row.Id == version && row.ToolId == tool) ?? throw HttpApi.Missing();

    private static Task<ToolVersion?> ActiveVersion(Db db, Tool tool) => tool.ActiveVersionId is { } id
        ? db.Context.ToolVersions.SingleOrDefaultAsync(row => row.Id == id)
        : Task.FromResult<ToolVersion?>(null);

    private static IQueryable<CatalogItem> CatalogRows(Db db, IQueryable<Tool> query, bool admin) =>
        query.Select(tool => new CatalogItem(tool, admin ? new ToolCounts(
            db.Context.ToolVersions.LongCount(version => version.ToolId == tool.Id),
            db.Context.AssessmentAllowedTools.LongCount(allow => allow.ToolId == tool.Id),
            db.Context.AssignmentWorkSessions.LongCount(session => session.ToolId == tool.Id)) : null));

    private sealed record CatalogItem(Tool Tool, ToolCounts? Counts);
    private sealed record ToolCounts(long Versions, long Assessments, long Sessions);

    private static (IFormFile? File, string? Notes, bool Activate) PackageInput(RequestFields input)
    {
        var file = input.File("package");
        if (file?.Length > ToolPackageService.MaxArchiveBytes) throw HttpApi.Invalid("package", "Packages must not exceed 25 MiB.");
        return (file, input.String("releaseNotes", 2000), input.Boolean("activate", defaultValue: true));
    }

    private static string? CodeLocation(RequestFields input)
    {
        var value = input.String("codeBaseLocation", 2048);
        if (value is not null && (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.Host.Length == 0))
            throw HttpApi.Invalid("codeBaseLocation", "The code base location field must be a valid URL.");
        return value;
    }

    private static object Resource(Tool row, ToolVersion? active, List<ToolVersion>? versions = null, ToolCounts? counts = null)
    {
        var value = new Dictionary<string, object?>
        {
            ["id"] = row.Id, ["code"] = row.Code, ["name"] = row.Name,
            ["description"] = row.Description, ["codeBaseLocation"] = row.CodeBaseLocation,
            ["activeVersionId"] = row.ActiveVersionId, ["activeVersion"] = active is null ? null : VersionResource(active),
            ["createdAt"] = HttpApi.Iso(row.CreatedAt), ["updatedAt"] = HttpApi.Iso(row.UpdatedAt)
        };
        if (versions is not null) value["versions"] = versions.Select(VersionResource);
        if (counts is not null) value["counts"] = counts;
        return value;
    }

    private static object VersionResource(ToolVersion row) => new
    {
        id = row.Id, toolId = row.ToolId, version = row.Version, entryPath = row.EntryPath,
        manifest = ReadJson(row.Manifest), sha256 = row.Sha256,
        compressedSize = row.CompressedSize, unpackedSize = row.UnpackedSize, fileCount = row.FileCount,
        releaseNotes = row.ReleaseNotes, createdById = row.CreatedById, createdAt = HttpApi.Iso(row.CreatedAt)
    };

    internal static JsonElement ReadJson(object? input)
    {
        if (input is JsonElement element) return element;
        using var result = JsonDocument.Parse((string)input!);
        return result.RootElement.Clone();
    }

    [GeneratedRegex(@"^[a-z0-9]+(?:-[a-z0-9]+)*\z")]
    private static partial Regex ToolCode();
}
