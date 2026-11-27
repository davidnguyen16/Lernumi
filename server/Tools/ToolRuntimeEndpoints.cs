using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.RateLimiting;
using Lernumi.Api.Access;
using Lernumi.Api.Infrastructure;
using Lernumi.Api.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Lernumi.Api.Tools;

internal static partial class ToolRuntimeEndpoints
{
    private const int MaximumBatchBytes = 1024 * 1024;

    public static void MapToolRuntimeApi(this WebApplication app)
    {
        var routes = app.MapGroup("/api/tool/v1");
        routes.MapPost("/sessions", Launch).WithMetadata(new PlatformAuth());
        routes.MapPost("/token", Refresh);
        routes.MapPost("/runtime-auth", RuntimeAuth);
        routes.MapPatch("/session", Close);
        routes.MapGet("/context", Context);
        routes.MapGet("/documents", ListDocuments);
        routes.MapPost("/documents", StoreDocument);
        routes.MapGet("/documents/{documentId:guid}", ShowDocument);
        routes.MapPatch("/documents/{documentId:guid}", UpdateDocument);
        routes.MapDelete("/documents/{documentId:guid}", DeleteDocument);
        routes.MapGet("/documents/{documentId:guid}/content", ReadContent);
        routes.MapPut("/documents/{documentId:guid}/content", Overwrite);
        routes.MapPost("/events", Append);
        routes.MapGet("/events/checkpoint", Checkpoint);
        routes.MapGet("/replay/sessions", ReplaySessions);
        routes.MapGet("/replay/sessions/{sessionId:guid}/events", ReplayEvents);
    }

    private static async Task<IResult> Launch(HttpContext context, ToolRuntimeService runtime, ToolLaunchLimiter rateLimiter)
    {
        var userId = HttpApi.Actor(context);
        using var lease = rateLimiter.Limiter.AttemptAcquire(userId);
        if (!lease.IsAcquired)
        {
            if (lease.TryGetMetadata(MetadataName.RetryAfter, out var retry))
                context.Response.Headers.RetryAfter = Math.Ceiling(retry.TotalSeconds).ToString(CultureInfo.InvariantCulture);
            throw HttpApi.Error(429, "Too Many Attempts.");
        }

        var input = await RequestFields.Read(context.Request);
        var mode = input.String("mode", required: true)!;
        if (mode is not ("WORK" or "PERSONAL" or "REPLAY")) throw HttpApi.Invalid("mode", "The selected mode is invalid.");
        var attemptId = LaunchId(input, "attemptId", mode == "WORK");
        var workspaceId = LaunchId(input, "workspaceId", mode == "PERSONAL");
        var toolId = LaunchId(input, "toolId", mode != "REPLAY");
        var workSessionId = LaunchId(input, "workSessionId", mode == "REPLAY");
        var assignment = input.Id("roleAssignmentId");
        NoCache(context);
        return HttpApi.Json(await runtime.Launch(context, new(mode, attemptId, workspaceId, toolId, workSessionId, assignment)), 201);
    }

    private static Guid? LaunchId(RequestFields input, string key, bool required)
    {
        var value = input.Id(key, required);
        if (!required && value.HasValue) throw HttpApi.Invalid(key, $"The {key} field is prohibited in this launch mode.");
        return value;
    }

    private static async Task<IResult> Refresh(HttpContext context, ToolRuntimeService runtime)
    {
        var session = await Resolve(context, runtime);
        var refreshed = await runtime.Refresh(session);
        if (runtime.IsRuntimeOrigin(context.Request)) RuntimeCookie(context, refreshed.Runtime, refreshed.Grant.Token);
        return HttpApi.Json(refreshed.Grant);
    }

    private static async Task<IResult> RuntimeAuth(HttpContext context, ToolRuntimeService runtime)
    {
        var session = await Resolve(context, runtime);
        if (!runtime.IsRuntimeOrigin(context.Request))
            throw new ToolApiException("AUTHORIZATION_FORBIDDEN", "Runtime authentication is only available on the tool origin.", 403);
        RuntimeCookie(context, session, ToolRuntimeService.Bearer(context.Request)!);
        return HttpApi.Json(new { runtimePath = session.RuntimePath });
    }

    private static async Task<IResult> Close(HttpContext context, ToolRuntimeService runtime)
    {
        var session = await Resolve(context, runtime, allowClosed: true);
        return HttpApi.Json(await runtime.Close(session));
    }

    private static async Task<IResult> Context(HttpContext context, ToolRuntimeService runtime, Db db)
    {
        var session = await Resolve(context, runtime);
        var workspace = session.Workspace;
        var user = Person(session.UserId, session.UserName);
        var assignmentId = session.Session.RoleAssignmentId;
        var role = assignmentId.HasValue ? await (from assignment in db.Context.RoleAssignments
            join accessRole in db.Context.Roles on assignment.RoleId equals accessRole.Id
            join institution in db.Context.Institutions on accessRole.InstitutionId equals institution.Id
            where assignment.Id == assignmentId.Value
            select new { accessRole.Id, accessRole.RoleCode, accessRole.RoleName, accessRole.ScopeType,
                accessRole.InstitutionId, InstitutionName = institution.Name }).SingleOrDefaultAsync() : null;

        object attempt;
        object assessment;
        object offering;
        var name = workspace.Workspace.Name;
        if (session.Kind == "PERSONAL")
        {
            attempt = new { id = session.WorkspaceId, startedAt = HttpApi.Iso(session.Session.CreatedAt), submittedAt = (string?)null, owner = user };
            assessment = new { id = session.WorkspaceId, name, description = "Personal workspace", weight = 0, hurdle = false, isGroup = false,
                publishAt = (string?)null, dueAt = (string?)null, expectedDue = (string?)null };
            offering = new
            {
                id = session.WorkspaceId,
                institution = role is null ? null : new { id = role.InstitutionId, name = role.InstitutionName },
                subject = new { code = "PERSONAL", name = "Personal workspace" },
                term = new { id = session.WorkspaceId, year = DateTime.UtcNow.Year, session = 0 }
            };
        }
        else
        {
            var attemptId = workspace.AttemptId.GetValueOrDefault();
            var details = await (from workAttempt in db.Context.AssessmentAttempts
                join owner in db.Context.Users on workAttempt.UserId equals owner.Id
                join workAssessment in db.Context.Assessments on workAttempt.AssessmentId equals workAssessment.Id
                join workOffering in db.Context.Offerings on workAssessment.OfferingId equals workOffering.Id
                join school in db.Context.Institutions on workOffering.InstitutionId equals school.Id
                join subject in db.Context.Subjects on workOffering.SubjectId equals subject.Id
                join term in db.Context.StudyTerms on workOffering.TermId equals term.Id
                where workAttempt.Id == attemptId
                select new { Attempt = workAttempt, Owner = owner.Name, Assessment = workAssessment, OfferingId = workOffering.Id,
                    InstitutionId = school.Id, InstitutionName = school.Name, subject.SubjectCode, subject.SubjectName, Term = term })
                .SingleOrDefaultAsync() ?? throw HttpApi.Missing();
            attempt = new { id = attemptId, startedAt = HttpApi.Iso(details.Attempt.StartAt), submittedAt = HttpApi.Iso(details.Attempt.SubmitAt),
                owner = Person(details.Attempt.UserId, details.Owner) };
            assessment = new
            {
                details.Assessment.Id, details.Assessment.Name, details.Assessment.Description,
                details.Assessment.Weight, details.Assessment.Hurdle, details.Assessment.IsGroup,
                publishAt = HttpApi.Iso(details.Assessment.PublishAt), dueAt = HttpApi.Iso(details.Assessment.DueAt), details.Assessment.ExpectedDue
            };
            offering = new
            {
                id = details.OfferingId, institution = new { id = details.InstitutionId, name = details.InstitutionName },
                subject = new { code = details.SubjectCode, name = details.SubjectName },
                term = new { details.Term.Id, details.Term.Year, details.Term.Session }
            };
        }
        return HttpApi.Json(new
        {
            apiVersion = "v1", platform = new { dashboardUrl = runtime.PlatformOrigin + "/navigation/dashboard" }, user,
            role = role is null ? null : new { role.Id, role.RoleCode, role.RoleName, role.ScopeType },
            tool = new
            {
                id = session.ToolId, session.Tool.Code, session.Tool.Name, session.Tool.Description,
                version = new { id = session.ToolVersionId, version = session.Version!.Version, entry = session.Version.EntryPath }
            },
            session = new
            {
                id = session.WorkSessionId ?? session.Id, runtimeSessionId = session.Id, mode = session.Mode, readOnly = session.ReadOnly,
                capabilities = session.Capabilities, startedAt = HttpApi.Iso(session.Work?.StartAt ?? session.Session.CreatedAt), endedAt = HttpApi.Iso(session.Work?.EndAt)
            },
            workspace = new { id = session.WorkspaceId, name, kind = session.Kind, createdAt = HttpApi.Iso(workspace.Workspace.CreatedAt), lastOpenedAt = HttpApi.Iso(workspace.Workspace.LastOpenedAt) },
            attempt, assessment, offering
        });
    }

    private static object Person(Guid id, string? name) => new { id, displayName = name, avatarUrl = (string?)null };

    private static async Task<IResult> ListDocuments(HttpContext context, ToolRuntimeService runtime, DocumentService documents, Db db)
    {
        var session = await Resolve(context, runtime, "files:read");
        var workspaceId = session.WorkspaceId;
        var request = context.Request;
        var cursor = RequestFields.QueryId(request, "cursor");
        var limit = RequestFields.Int(request, "limit", 100, 1, 200);
        var rawParent = request.Query["parentFolderId"].ToString().Trim();
        Guid? parent = null;
        if (rawParent is not "" and not "root")
        {
            if (!Guid.TryParseExact(rawParent, "D", out var id) || !await documents.IsFolder(workspaceId, id))
                throw new ToolApiException("NOT_FOUND", "Parent folder not found.", 404);
            parent = id;
        }
        var query = db.Context.Documents.Where(row => row.WorkspaceId == workspaceId && row.ParentFolderId == parent);
        if (cursor is { } documentId)
        {
            var after = await documents.Get(workspaceId, documentId);
            if (after is null || after.ParentFolderId != parent)
                throw new ToolApiException("NOT_FOUND", "Cursor document not found in this folder.", 404);
            var kind = after.EntryKind;
            var name = after.Name;
            query = query.Where(row => string.Compare(row.EntryKind, kind) < 0 ||
                (row.EntryKind == kind && (string.Compare(row.Name, name) > 0 || (row.Name == name && row.Id.CompareTo(documentId) > 0))));
        }
        var rows = await query.OrderByDescending(row => row.EntryKind).ThenBy(row => row.Name).ThenBy(row => row.Id)
            .Take(limit + 1).ToListAsync();
        return HttpApi.Json(new { documents = rows.Take(limit).Select(DocumentService.Resource), nextCursor = rows.Count > limit ? rows[limit - 1].Id : (Guid?)null });
    }

    private static async Task<IResult> StoreDocument(HttpContext context, ToolRuntimeService runtime, DocumentService documents)
    {
        var session = await Resolve(context, runtime, "files:write");
        var document = await documents.Create(session.WorkspaceId, context.Request);
        return HttpApi.Json(new { document = DocumentService.Resource(document) }, 201);
    }

    private static async Task<IResult> ShowDocument(Guid documentId, HttpContext context, ToolRuntimeService runtime, DocumentService documents)
    {
        var session = await Resolve(context, runtime, "files:read");
        return HttpApi.Json(new { document = DocumentService.Resource(await Document(documents, session, documentId)) });
    }

    private static async Task<IResult> UpdateDocument(Guid documentId, HttpContext context, ToolRuntimeService runtime, DocumentService documents)
    {
        var session = await Resolve(context, runtime, "files:write");
        await Document(documents, session, documentId);
        var row = await documents.Update(session.WorkspaceId, documentId, context.Request);
        return HttpApi.Json(new { document = DocumentService.Resource(row) });
    }

    private static async Task<IResult> DeleteDocument(Guid documentId, HttpContext context, ToolRuntimeService runtime, DocumentService documents)
    {
        var session = await Resolve(context, runtime, "files:write");
        await Document(documents, session, documentId);
        await documents.Delete(session.WorkspaceId, [documentId]);
        return Results.NoContent();
    }

    private static async Task<IResult> ReadContent(Guid documentId, HttpContext context, ToolRuntimeService runtime, DocumentService documents)
    {
        var session = await Resolve(context, runtime, "files:read");
        var row = await Document(documents, session, documentId);
        context.Response.Headers.ETag = DocumentService.ETag(row);
        context.Response.Headers.ContentDisposition = "attachment";
        return Results.File(documents.ContentPath(row), row.MimeType ?? "application/octet-stream");
    }

    private static async Task<IResult> Overwrite(Guid documentId, HttpContext context, ToolRuntimeService runtime, DocumentService documents)
    {
        var session = await Resolve(context, runtime, "files:write");
        await Document(documents, session, documentId);
        var row = await documents.Overwrite(session.WorkspaceId, documentId, context.Request);
        context.Response.Headers.ETag = DocumentService.ETag(row);
        return HttpApi.Json(new { document = DocumentService.Resource(row) });
    }

    private static async Task<Document> Document(DocumentService documents, RuntimeSession session, Guid documentId) =>
        await documents.Get(session.WorkspaceId, documentId) ?? throw new ToolApiException("NOT_FOUND", "Document not found in this workspace.", 404);

    private static async Task<IResult> Append(HttpContext context, ToolRuntimeService runtime)
    {
        var session = await Resolve(context, runtime, "events:append");
        var data = await ReadBatch(context.Request);
        var (receipt, created) = await runtime.Append(session, data);
        return HttpApi.Json(receipt, created ? 201 : 200);
    }

    private static async Task<RuntimeBatch> ReadBatch(HttpRequest request)
    {
        if (request.ContentLength > MaximumBatchBytes) throw BatchTooLarge();
        if (!request.HasJsonContentType()) throw new ToolApiException("UNSUPPORTED_MEDIA_TYPE", "Use application/json for event batches.", 415);
        byte[] bytes;
        try { bytes = await LocalStorage.ReadBoundedAsync(request.Body, MaximumBatchBytes); }
        catch (InvalidDataException) { throw BatchTooLarge(); }
        JsonDocument json;
        try { json = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 512 }); }
        catch (JsonException) { throw HttpApi.Invalid("events", "Supply a valid JSON event batch."); }
        using (json)
        {
            var body = json.RootElement;
            var keys = new HashSet<string>(["batchId", "seqStart", "seqEnd", "clientAt", "events"], StringComparer.Ordinal);
            if (body.ValueKind != JsonValueKind.Object || body.EnumerateObject().Any(field => !keys.Contains(field.Name)))
                throw HttpApi.Invalid("events", "Supply an event array and only the documented batch fields.");
            var input = new Input(body);
            if (!Guid.TryParseExact(input.String("batchId"), "D", out var id)) throw HttpApi.Invalid("batchId", "The batch id field must be a valid UUID.");
            if (input.Int("seqStart") is not { } seqStart || seqStart < 0) throw HttpApi.Invalid("seqStart", "Supply a nonnegative integer.");
            if (input.Int("seqEnd") is not { } seqEnd || seqEnd < seqStart) throw HttpApi.Invalid("seqEnd", "The end sequence must be at least the start sequence.");
            if (input.String("clientAt") is not { } date || !IsoDatePattern().IsMatch(date) ||
                !DateTimeOffset.TryParse(date, CultureInfo.InvariantCulture, DateTimeStyles.None, out var clientAt))
                throw HttpApi.Invalid("clientAt", "Supply an ISO 8601 date with a timezone.");
            var events = input.Raw("events");
            if (events.ValueKind != JsonValueKind.Array || events.GetArrayLength() is < 1 or > 2000)
                throw HttpApi.Invalid("events", "Supply an event array with between 1 and 2,000 events.");
            if (events.GetArrayLength() != (long)seqEnd - seqStart + 1)
                throw HttpApi.Invalid("events", "Event count must match the inclusive sequence range.");
            if (!ReplayJson.IsStorable(events))
                throw HttpApi.Invalid("events", "Events must contain finite JSON numbers and strings without null characters.");
            return new(id, seqStart, seqEnd, clientAt.UtcDateTime, events.Clone());
        }
    }

    private static async Task<IResult> Checkpoint(HttpContext context, ToolRuntimeService runtime) =>
        HttpApi.Json(await runtime.Checkpoint(await Resolve(context, runtime, "events:append")));

    private static async Task<IResult> ReplaySessions(HttpContext context, ToolRuntimeService runtime)
    {
        var session = await Resolve(context, runtime, "replay:read");
        var cursor = RequestFields.QueryId(context.Request, "cursor");
        var limit = RequestFields.Int(context.Request, "limit", 50, 1, 100);
        return HttpApi.Json(await runtime.ReplaySessions(session, cursor, limit));
    }

    private static async Task<IResult> ReplayEvents(Guid sessionId, HttpContext context, ToolRuntimeService runtime)
    {
        var session = await Resolve(context, runtime, "replay:read");
        var afterSeq = RequestFields.Int(context.Request, "afterSeq", -1, -1, int.MaxValue);
        var limit = RequestFields.Int(context.Request, "limit", 100, 1, 200);
        return HttpApi.Json(await runtime.ReplayEvents(session, sessionId, afterSeq, limit));
    }

    private static async Task<RuntimeSession> Resolve(HttpContext context, ToolRuntimeService runtime, string? capability = null, bool allowClosed = false)
    {
        NoCache(context);
        return await runtime.Resolve(context.Request, capability, allowClosed: allowClosed);
    }

    private static void NoCache(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.XContentTypeOptions = "nosniff";
    }

    private static void RuntimeCookie(HttpContext context, RuntimeSession session, string token)
    {
        context.Response.Cookies.Append(ToolRuntimeService.CookieName, token, new CookieOptions
        {
            HttpOnly = true, Path = session.AssetPrefix, Secure = context.Request.IsHttps, SameSite = SameSiteMode.Strict,
            Expires = new DateTimeOffset(session.ExpiresAt), IsEssential = true
        });
    }

    private static ToolApiException BatchTooLarge() => new("PAYLOAD_TOO_LARGE", "Event batches must not exceed 1 MiB.", 413);

    [GeneratedRegex(@"^[0-9]{4}-[0-9]{2}-[0-9]{2}T.*(?:Z|[+-][0-9]{2}:[0-9]{2})\z")]
    private static partial Regex IsoDatePattern();
}

internal sealed class ToolLaunchLimiter : IAsyncDisposable
{
    public PartitionedRateLimiter<Guid> Limiter { get; } = PartitionedRateLimiter.Create<Guid, Guid>(id =>
        RateLimitPartition.GetFixedWindowLimiter(id, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 60, Window = TimeSpan.FromMinutes(1), QueueLimit = 0
        }));

    public ValueTask DisposeAsync() => Limiter.DisposeAsync();
}
