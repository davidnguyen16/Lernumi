using System.Text.Json;
using Lernumi.Api.Access;
using Lernumi.Api.Infrastructure;
using Lernumi.Api.Tools;
using Microsoft.EntityFrameworkCore;

namespace Lernumi.Api.Workspaces;

public static class WorkspaceEndpoints
{
    public static IServiceCollection AddWorkspaceTools(this IServiceCollection services)
    {
        services.AddSingleton<LocalStorage>();
        services.AddScoped<WorkspaceService>();
        services.AddScoped<DocumentService>();
        services.AddScoped<ToolPackageService>();
        services.AddScoped<ToolRuntimeService>();
        services.AddSingleton<ToolLaunchLimiter>();
        return services;
    }

    public static WebApplication MapWorkspaceApi(this WebApplication app)
    {
        var routes = app.MapGroup("/api/v1/workspaces").WithMetadata(new PlatformAuth());
        routes.MapGet("", Index);
        routes.MapPost("", Store);
        routes.MapGet("/{workspace:guid}", Show);
        routes.MapMethods("/{workspace:guid}", ["PATCH", "PUT"], Update);
        routes.MapDelete("/{workspace:guid}", Destroy);

        var documents = routes.MapGroup("/{workspace:guid}/documents");
        documents.MapGet("", IndexDocuments);
        documents.MapPost("", StoreDocument);
        documents.MapDelete("", DestroyDocuments);
        documents.MapGet("/{document:guid}", ShowDocument);
        documents.MapPatch("/{document:guid}", UpdateDocument);
        documents.MapDelete("/{document:guid}", DestroyDocument);
        documents.MapGet("/{document:guid}/content", ShowDocument);
        documents.MapPut("/{document:guid}/content", UpdateContent);
        return app;
    }

    private static async Task<IResult> Index(HttpContext context, WorkspaceService workspaces)
    {
        var userId = HttpApi.Actor(context);
        var request = context.Request;
        var page = RequestFields.Int(request, "page", 1, 1, int.MaxValue);
        var perPage = RequestFields.Int(request, "per_page", 15, 1, 100);
        var search = RequestFields.Text(request, "search", 120);
        var (rows, total) = await workspaces.List(userId, search, page, perPage);
        var results = new List<object>(rows.Count);
        foreach (var row in rows) results.Add(await workspaces.Resource(userId, row));
        return HttpApi.Page(results, page, perPage, total);
    }

    private static async Task<IResult> Store(HttpContext context, WorkspaceService workspaces)
    {
        var userId = HttpApi.Actor(context);
        var input = await RequestFields.Read(context.Request);
        var id = await workspaces.CreatePersonal(userId, input.String("name", 120, required: true)!);
        return HttpApi.Data(await workspaces.Resource(userId, await workspaces.Get(id)), 201);
    }

    private static async Task<IResult> Show(Guid workspace, HttpContext context, Db db, WorkspaceService workspaces, DocumentService documents)
    {
        var userId = HttpApi.Actor(context);
        var row = await workspaces.Get(workspace);
        await workspaces.Authorize(userId, row);
        var currentFolderId = RequestFields.QueryId(context.Request, "folder", nullable: true);
        var breadcrumbs = new List<object>();
        for (var cursor = currentFolderId; cursor is { } id;)
        {
            var folder = await documents.Get(workspace, id);
            if (folder?.EntryKind != "FOLDER") throw HttpApi.Missing();
            breadcrumbs.Add(new { id, name = folder.Name });
            cursor = folder.ParentFolderId;
        }
        breadcrumbs.Reverse();
        await workspaces.Touch(workspace);
        var data = await workspaces.Resource(userId, await workspaces.Get(workspace));
        var entries = await db.Context.Documents.Where(document => document.WorkspaceId == workspace && document.ParentFolderId == currentFolderId)
            .OrderBy(document => document.EntryKind).ThenBy(document => document.Name).ToListAsync();
        var assessmentId = row.AssessmentId;
        var tools = await db.Context.Tools.Where(tool => tool.ActiveVersionId != null && (!assessmentId.HasValue ||
                db.Context.AssessmentAllowedTools.Any(allow => allow.ToolId == tool.Id && allow.AssessmentId == assessmentId.Value)))
            .Select(tool => new { tool.Id, tool.Code, tool.Name, tool.Description, tool.ActiveVersionId }).ToListAsync();
        return HttpApi.Json(new
        {
            data, currentFolderId, breadcrumbs, documents = entries.Select(DocumentService.Resource), tools
        });
    }

    private static async Task<IResult> Update(Guid workspace, HttpContext context, Db db, WorkspaceService workspaces)
    {
        var userId = HttpApi.Actor(context);
        var input = await RequestFields.Read(context.Request);
        var name = input.String("name", 120, required: true)!;
        var row = await workspaces.Get(workspace);
        await workspaces.Authorize(userId, row, write: true);
        if (row.PersonalOwner is null) throw HttpApi.Error(403, "Only personal workspaces can be renamed.");
        if (name != row.Workspace.Name)
            await db.Context.Workspaces.Where(row => row.Id == workspace).ExecuteUpdateAsync(setters => setters
                .SetProperty(row => row.Name, name).SetProperty(row => row.UpdatedAt, DateTime.UtcNow));
        return HttpApi.Data(await workspaces.Resource(userId, await workspaces.Get(workspace)));
    }

    private static async Task<IResult> Destroy(Guid workspace, HttpContext context, Db db, WorkspaceService workspaces)
    {
        var row = await workspaces.Get(workspace);
        await workspaces.Authorize(HttpApi.Actor(context), row, write: true);
        if (row.PersonalOwner is null) throw HttpApi.Error(403, "Assessment workspaces are retained with their attempts.");
        await db.Context.Workspaces.Where(row => row.Id == workspace).ExecuteDeleteAsync();
        return Results.NoContent();
    }

    private static async Task<IResult> IndexDocuments(Guid workspace, HttpContext context, Db db, WorkspaceService workspaces, DocumentService documents)
    {
        await Authorize(context, workspaces, workspace);
        var request = context.Request;
        var cursor = RequestFields.QueryId(request, "cursor");
        var limit = RequestFields.Int(request, "limit", 200, 1, 200);
        var restrictFolder = request.Query.ContainsKey("parentFolderId");
        var raw = request.Query["parentFolderId"].ToString().Trim();
        Guid? parent = null;
        if (raw is not "" and not "root")
        {
            if (!Guid.TryParseExact(raw, "D", out var id)) throw HttpApi.Invalid("parentFolderId", "Choose root or a folder UUID.");
            if (!await documents.IsFolder(workspace, id)) throw HttpApi.Invalid("parentFolderId", "Choose a folder in this workspace.");
            parent = id;
        }
        var query = db.Context.Documents.Where(row => row.WorkspaceId == workspace);
        if (restrictFolder) query = query.Where(row => row.ParentFolderId == parent);
        if (cursor is { } after) query = query.Where(row => row.Id.CompareTo(after) > 0);
        var rows = await query.OrderBy(row => row.Id).Take(limit + 1).ToListAsync();
        return HttpApi.Json(new
        {
            documents = rows.Take(limit).Select(DocumentService.Resource),
            nextCursor = rows.Count > limit ? rows[limit - 1].Id : (Guid?)null
        });
    }

    private static async Task<IResult> StoreDocument(Guid workspace, HttpContext context, WorkspaceService workspaces, DocumentService documents)
    {
        await Authorize(context, workspaces, workspace, write: true);
        return HttpApi.Data(DocumentService.Resource(await documents.Create(workspace, context.Request)), 201);
    }

    private static async Task<IResult> ShowDocument(Guid workspace, Guid document, HttpContext context, WorkspaceService workspaces, DocumentService documents)
    {
        var row = await documents.Get(workspace, document) ?? throw HttpApi.Missing();
        await Authorize(context, workspaces, workspace);
        context.Response.Headers.ETag = DocumentService.ETag(row);
        return Results.File(documents.ContentPath(row), "application/octet-stream", row.Name);
    }

    private static async Task<IResult> UpdateDocument(Guid workspace, Guid document, HttpContext context, WorkspaceService workspaces, DocumentService documents)
    {
        if (await documents.Get(workspace, document) is null) throw HttpApi.Missing();
        await Authorize(context, workspaces, workspace, write: true);
        return HttpApi.Data(DocumentService.Resource(await documents.Update(workspace, document, context.Request)));
    }

    private static async Task<IResult> UpdateContent(Guid workspace, Guid document, HttpContext context, WorkspaceService workspaces, DocumentService documents)
    {
        if (await documents.Get(workspace, document) is null) throw HttpApi.Missing();
        await Authorize(context, workspaces, workspace, write: true);
        var row = await documents.Overwrite(workspace, document, context.Request);
        context.Response.Headers.ETag = DocumentService.ETag(row);
        return HttpApi.Data(DocumentService.Resource(row));
    }

    private static async Task<IResult> DestroyDocument(Guid workspace, Guid document, HttpContext context, WorkspaceService workspaces, DocumentService documents)
    {
        if (await documents.Get(workspace, document) is null) throw HttpApi.Missing();
        await Authorize(context, workspaces, workspace, write: true);
        await documents.Delete(workspace, [document]);
        return Results.NoContent();
    }

    private static async Task<IResult> DestroyDocuments(Guid workspace, HttpContext context, WorkspaceService workspaces, DocumentService documents)
    {
        await Authorize(context, workspaces, workspace, write: true);
        var input = await HttpApi.Body(context.Request);
        var values = input.Raw("documentIds");
        if (values.ValueKind != JsonValueKind.Array || values.GetArrayLength() is < 1 or > 500)
            throw HttpApi.Invalid("documentIds", "Supply between 1 and 500 document UUIDs.");
        var ids = new HashSet<Guid>();
        var index = 0;
        foreach (var value in values.EnumerateArray())
        {
            if (value.ValueKind != JsonValueKind.String || !Guid.TryParseExact(value.GetString(), "D", out var id) || !ids.Add(id))
                throw HttpApi.Invalid($"documentIds.{index}", "Each document ID must be a distinct UUID.");
            index++;
        }
        await documents.Delete(workspace, ids.ToArray());
        return Results.NoContent();
    }

    private static async Task Authorize(HttpContext context, WorkspaceService workspaces, Guid workspace, bool write = false) =>
        await workspaces.Authorize(HttpApi.Actor(context), await workspaces.Get(workspace), write);
}
