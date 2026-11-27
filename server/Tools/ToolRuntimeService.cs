using System.Text;
using System.Text.Json;
using Lernumi.Api.Access;
using Lernumi.Api.Infrastructure;
using Lernumi.Api.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Lernumi.Api.Tools;

public sealed partial class ToolRuntimeService(Db db, AccessService access, WorkspaceService workspaces, IConfiguration configuration)
{
    public const string CookieName = "lernumi_tool_runtime";
    private int Ttl => int.TryParse(configuration["TOOL_TOKEN_TTL"], out var value) ? Math.Clamp(value, 30, 3600) : 300;
    internal string PlatformOrigin => (configuration["FRONTEND_URL"] ?? "http://localhost:3000").TrimEnd('/');
    private static DateTime UtcSeconds => DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()).UtcDateTime;

    public string Origin()
    {
        var runtime = (configuration["TOOL_RUNTIME_ORIGIN"] ?? "http://127.0.0.1:8000").TrimEnd('/');
        var cookieDomain = configuration["SESSION_DOMAIN"]?.Trim('.').ToLowerInvariant() ?? "";
        if (!Uri.TryCreate(runtime, UriKind.Absolute, out var runtimeUri) ||
            !Uri.TryCreate(PlatformOrigin, UriKind.Absolute, out var platformUri) ||
            runtimeUri.Scheme is not ("http" or "https") || platformUri.Scheme is not ("http" or "https") ||
            runtimeUri.Host.TrimEnd('.') == platformUri.Host.TrimEnd('.') || runtimeUri.AbsolutePath != "/" || runtimeUri.UserInfo.Length > 0 ||
            runtimeUri.Query.Length > 0 || runtimeUri.Fragment.Length > 0 ||
            cookieDomain.Length > 0 && (runtimeUri.Host.TrimEnd('.') == cookieDomain || runtimeUri.Host.TrimEnd('.').EndsWith("." + cookieDomain, StringComparison.Ordinal)))
        {
            throw new ToolApiException("RUNTIME_ORIGIN_MISCONFIGURED", "Configure a separate hostname for the tool runtime.", 503);
        }
        return runtime;
    }

    public bool IsRuntimeOrigin(HttpRequest request)
    {
        var origin = new Uri(Origin());
        return Uri.TryCreate($"{request.Scheme}://{request.Host}", UriKind.Absolute, out var requested) &&
            string.Equals(requested.GetLeftPart(UriPartial.Authority), origin.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase);
    }

    internal async Task<RuntimeGrant> Launch(HttpContext context, RuntimeLaunch launch)
    {
        Origin();
        var userId = HttpApi.Actor(context);
        var assignmentId = launch.RoleAssignmentId;
        await CheckAssignment(userId, assignmentId);
        return await db.Transaction(async () =>
        {
            Guid workspaceId;
            Guid toolId;
            Guid toolVersionId;
            Guid? workSessionId = null;
            var mode = "OWNER";
            switch (launch.Mode)
            {
                case "PERSONAL":
                    workspaceId = launch.WorkspaceId!.Value;
                    Require(await db.Context.PersonalWorkspaces.AnyAsync(row => row.WorkspaceId == workspaceId && row.UserId == userId),
                        "NOT_FOUND", "Personal workspace not found.", 404);
                    toolId = launch.ToolId!.Value;
                    toolVersionId = await ActiveVersion(toolId);
                    break;
                case "WORK":
                    var attemptId = launch.AttemptId!.Value;
                    var attempt = await db.One("""
                        select a.user_id as attempt_user_id, a.group_id, a.submit_at, a.assessment_id,
                            s.publish_at, s.offering_id, o.institution_id
                        from assessment_attempts a join assessments s on s.id = a.assessment_id
                        join offerings o on o.id = s.offering_id
                        where a.id = @attemptId for update of a
                        """, new { attemptId });
                    if (attempt is null || !await workspaces.IsAttemptOwner(userId, attempt.GuidOrNull("attempt_user_id"), attempt.GuidOrNull("group_id")))
                        throw new ToolApiException("NOT_FOUND", "Attempt not found.", 404);
                    Require(attempt["submit_at"] is null, "WORKSPACE_READ_ONLY", "This attempt has already been submitted.", 403);
                    Require(attempt["publish_at"] is DateTime published && published <= DateTime.UtcNow, "NOT_FOUND", "Assessment not found.", 404);
                    var institutionId = attempt.Id("institution_id");
                    var offeringId = attempt.Id("offering_id");
                    await Permission(userId, "tool.launch", institutionId, offeringId, assignmentId);
                    await Permission(userId, "attempt.view_own", institutionId, offeringId, assignmentId);
                    toolId = launch.ToolId!.Value;
                    Require(await ToolAllowed(attempt.Id("assessment_id"), toolId), "AUTHORIZATION_FORBIDDEN", "This tool is not allowed by the assessment.", 403);
                    workspaceId = await workspaces.ForAttemptAsync(attemptId);
                    toolVersionId = await ActiveVersion(toolId);
                    workSessionId = Guid.CreateVersion7();
                    await db.Execute("""
                        insert into assignment_work_sessions
                        (id, assignment_workspace_id, tool_id, tool_version_id, user_id, start_at, created_at, updated_at)
                        values (@workSessionId, @workspaceId, @toolId, @toolVersionId, @userId, date_trunc('milliseconds', clock_timestamp()), now(), now())
                        """, new { workSessionId, workspaceId, toolId, toolVersionId, userId });
                    break;
                default:
                    workSessionId = launch.WorkSessionId!.Value;
                    var work = await db.Context.AssignmentWorkSessions.SingleOrDefaultAsync(row => row.Id == workSessionId)
                        ?? throw new ToolApiException("NOT_FOUND", "Recorded session not found.", 404);
                    workspaceId = work.AssignmentWorkspaceId;
                    toolId = work.ToolId;
                    toolVersionId = await ActiveVersion(toolId);
                    mode = "REVIEWER";
                    break;
            }
            var id = Guid.CreateVersion7();
            var expiresAt = UtcSeconds.AddSeconds(Ttl);
            var loginId = PlatformSession.TokenId(context) is null ? PlatformSession.SessionId(context) : null;
            var now = DateTime.UtcNow;
            await db.Add(new ToolRuntimeSession
            {
                Id = id, UserId = userId, LoginSessionId = loginId, RoleAssignmentId = assignmentId,
                WorkspaceId = workspaceId, ToolId = toolId, ToolVersionId = toolVersionId, WorkSessionId = workSessionId,
                Mode = mode, ReadOnly = mode == "REVIEWER", Capabilities = "[]", ExpiresAt = expiresAt,
                CreatedAt = now, UpdatedAt = now
            });
            var runtime = await Load(id) ?? throw Unavailable();
            runtime = runtime with { Capabilities = await Authorize(runtime, checkLogin: false) };
            await PersistCapabilities(runtime, expiresAt);
            await workspaces.Touch(workspaceId);
            return Grant(runtime);
        });
    }

    internal async Task<RuntimeSession> Resolve(HttpRequest request, string? capability = null, bool allowCookie = false, bool allowClosed = false)
    {
        var token = Bearer(request);
        if (token is null && allowCookie) token = request.Cookies[CookieName];
        if (string.IsNullOrEmpty(token))
            throw new ToolApiException("AUTHENTICATION_REQUIRED", "A tool bearer token is required.", 401);
        var claims = ToolToken.Verify(token, Secret(), DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        if (ToolToken.String(claims, "iss") != "lernumi" || ToolToken.String(claims, "aud") != "lernumi-tool-api" ||
            ToolToken.Integer(claims, "exp") is null || ToolToken.Integer(claims, "iat") is null ||
            ToolToken.Id(claims, "jti") is null || ToolToken.Id(claims, "runtimeSessionId") is not { } id)
        {
            throw new ToolApiException("AUTHENTICATION_REQUIRED", "The tool token is invalid.", 401);
        }
        var runtime = await Load(id);
        if (runtime is null || runtime.UserId != ToolToken.Id(claims, "sub") ||
            runtime.WorkspaceId != ToolToken.Id(claims, "assignmentWorkspaceId") ||
            runtime.ToolId != ToolToken.Id(claims, "toolId") || runtime.ToolVersionId != ToolToken.Id(claims, "toolVersionId"))
            throw Unavailable();
        var granted = claims.TryGetProperty("capabilities", out var caps) && caps.ValueKind == JsonValueKind.Array
            ? caps.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.String).Select(value => value.GetString()).ToArray()
            : [];
        var allowed = await Authorize(runtime, allowClosed: allowClosed);
        runtime = runtime with { Capabilities = allowed.Where(value => granted.Contains(value, StringComparer.Ordinal)).ToArray() };
        if (capability is not null)
        {
            Require(runtime.Capabilities.Contains(capability, StringComparer.Ordinal), "AUTHORIZATION_FORBIDDEN",
                $"This runtime does not grant {capability}.", 403);
        }
        return runtime;
    }

    internal async Task<(RuntimeSession Runtime, RuntimeGrant Grant)> Refresh(RuntimeSession runtime)
    {
        var expiresAt = UtcSeconds.AddSeconds(Ttl);
        runtime = runtime with { Capabilities = await Authorize(runtime), ExpiresAt = expiresAt };
        await PersistCapabilities(runtime, expiresAt);
        return (runtime, Grant(runtime));
    }

    private async Task<RuntimeSession?> Load(Guid id)
    {
        var query = from session in db.Context.ToolRuntimeSessions
                    join user in db.Context.Users on session.UserId equals user.Id
                    join tool in db.Context.Tools on session.ToolId equals tool.Id
                    join version in db.Context.ToolVersions on session.ToolVersionId equals version.Id into versions
                    from version in versions.DefaultIfEmpty()
                    join work in db.Context.AssignmentWorkSessions on session.WorkSessionId equals (Guid?)work.Id into works
                    from work in works.DefaultIfEmpty()
                    where session.Id == id
                    select new { Session = session, user.IsActive, UserName = user.Name, Tool = tool, Version = version, Work = work };
        var result = await query.SingleOrDefaultAsync();
        if (result is null) return null;
        var workspace = await workspaces.Get(result.Session.WorkspaceId);
        return new(result.Session, workspace, result.Tool, result.Version, result.Work, result.UserName, result.IsActive, [], result.Session.ExpiresAt);
    }

    private async Task<string[]> Authorize(RuntimeSession runtime, bool checkLogin = true, bool allowClosed = false)
    {
        var workspace = runtime.Workspace;
        var userId = runtime.UserId;
        Require(runtime.IsUserActive && (allowClosed || runtime.Session.RevokedAt is null) && runtime.ExpiresAt > DateTime.UtcNow,
            "AUTHENTICATION_REQUIRED", "The runtime session has expired or been revoked.", 401);
        Require(runtime.Version?.ToolId == runtime.ToolId, "AUTHENTICATION_REQUIRED", "The pinned tool version is unavailable.", 401);
        if (checkLogin && runtime.Session.LoginSessionId is { } loginId)
        {
            var minutes = int.TryParse(configuration["SESSION_LIFETIME"], out var value) ? value : 120;
            var activeSince = DateTimeOffset.UtcNow.AddMinutes(-minutes).ToUnixTimeSeconds();
            Require(await db.Context.Sessions.AnyAsync(session => session.Id == loginId && session.UserId == userId && session.LastActivity >= activeSince),
                "AUTHENTICATION_REQUIRED", "The platform login session is no longer active.", 401);
        }

        var assignmentId = runtime.Session.RoleAssignmentId;
        await CheckAssignment(userId, assignmentId);
        if (workspace.PersonalOwner is { } personalOwner)
        {
            Require(personalOwner == userId && runtime.Mode == "OWNER" && runtime.WorkSessionId is null,
                "AUTHORIZATION_FORBIDDEN", "The personal workspace is unavailable.", 403);
            return ["files:read", "files:write"];
        }

        var work = runtime.Work;
        Require(workspace.AttemptId is not null && runtime.WorkSessionId is not null &&
            work?.AssignmentWorkspaceId == runtime.WorkspaceId && work.ToolId == runtime.ToolId,
            "NOT_FOUND", "The recorded workspace is unavailable.", 404);
        var owner = await workspaces.IsAttemptOwner(userId, workspace.AttemptUserId, workspace.GroupId);
        var institutionId = workspace.InstitutionId.GetValueOrDefault();
        var offeringId = workspace.OfferingId.GetValueOrDefault();
        if (runtime.Mode == "REVIEWER")
        {
            await Permission(userId, owner ? "attempt.view_own" : "attempt.view_all", institutionId, offeringId, assignmentId);
            await Permission(userId, owner ? "tool_session.replay_own" : "tool_session.replay_all", institutionId, offeringId, assignmentId);
            return ["files:read", "replay:read"];
        }

        Require(owner && work!.UserId == userId && work.ToolVersionId == runtime.ToolVersionId,
            "AUTHORIZATION_FORBIDDEN", "This work session belongs to another member.", 403);
        await Permission(userId, "tool.launch", institutionId, offeringId, assignmentId);
        await Permission(userId, "attempt.view_own", institutionId, offeringId, assignmentId);
        Require(await ToolAllowed(workspace.AssessmentId.GetValueOrDefault(), runtime.ToolId), "AUTHORIZATION_FORBIDDEN", "This tool is no longer allowed by the assessment.", 403);
        var capabilities = new List<string> { "files:read" };
        if (workspace.SubmitAt is null && work!.EndAt is null) capabilities.AddRange(["files:write", "events:append"]);
        if (await access.Can(userId, "tool_session.replay_own", institutionId, offeringId, assignmentId)) capabilities.Add("replay:read");
        return capabilities.ToArray();
    }

    private async Task PersistCapabilities(RuntimeSession runtime, DateTime expiresAt)
    {
        var capabilities = JsonSerializer.Serialize(runtime.Capabilities);
        await db.Context.ToolRuntimeSessions.Where(session => session.Id == runtime.Id).ExecuteUpdateAsync(setters => setters
            .SetProperty(session => session.Capabilities, capabilities).SetProperty(session => session.ReadOnly, runtime.ReadOnly)
            .SetProperty(session => session.ExpiresAt, expiresAt).SetProperty(session => session.UpdatedAt, DateTime.UtcNow));
    }

    private async Task CheckAssignment(Guid userId, Guid? assignmentId)
    {
        if (assignmentId is null) return;
        Require(await db.Context.RoleAssignments.AnyAsync(assignment =>
            assignment.Id == assignmentId && assignment.UserId == userId && assignment.RevokedAt == null),
            "AUTHORIZATION_FORBIDDEN", "The selected role assignment is not active for this user.", 403);
    }

    private async Task Permission(Guid userId, string permission, Guid institutionId, Guid offeringId, Guid? assignmentId) =>
        Require(await access.Can(userId, permission, institutionId, offeringId, assignmentId),
            "AUTHORIZATION_FORBIDDEN", $"The selected role does not grant {permission}.", 403);

    private Task<bool> ToolAllowed(Guid assessmentId, Guid toolId) => db.Context.AssessmentAllowedTools.AnyAsync(allow =>
        allow.AssessmentId == assessmentId && allow.ToolId == toolId);

    private async Task<Guid> ActiveVersion(Guid toolId)
    {
        var query = from tool in db.Context.Tools
                    join version in db.Context.ToolVersions on tool.ActiveVersionId equals (Guid?)version.Id
                    where tool.Id == toolId && version.ToolId == tool.Id
                    select (Guid?)version.Id;
        return await query.SingleOrDefaultAsync() ?? throw new ToolApiException("RESOURCE_IN_USE", "This tool has no active version.", 409);
    }

    private RuntimeGrant Grant(RuntimeSession runtime)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var token = ToolToken.Sign(new
        {
            iss = "lernumi", aud = "lernumi-tool-api", iat = now, exp = now + Ttl, sub = runtime.UserId,
            jti = Guid.CreateVersion7(), runtimeSessionId = runtime.Id, toolId = runtime.ToolId, toolVersionId = runtime.ToolVersionId,
            workSessionId = runtime.WorkSessionId ?? runtime.Id, assignmentWorkspaceId = runtime.WorkspaceId,
            roleAssignmentId = runtime.Session.RoleAssignmentId, workspaceKind = runtime.Kind,
            mode = runtime.Mode, readOnly = runtime.ReadOnly, capabilities = runtime.Capabilities
        }, Secret());
        return new(token, "Bearer", Ttl, $"{Origin()}/tool-runtime/bootstrap#lernumi_token={Uri.EscapeDataString(token)}&lernumi_api=v1",
            new(runtime.WorkSessionId ?? runtime.Id, runtime.Id, runtime.Mode, runtime.ReadOnly, runtime.Capabilities));
    }

    internal static string? Bearer(HttpRequest request)
    {
        var value = request.Headers.Authorization.ToString();
        return value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? value[7..] : null;
    }

    private byte[] Secret()
    {
        var value = configuration["TOOL_TOKEN_SECRET"];
        if (string.IsNullOrEmpty(value)) value = configuration["APP_KEY"] ?? "";
        byte[] secret;
        try { secret = value.StartsWith("base64:", StringComparison.Ordinal) ? Convert.FromBase64String(value[7..]) : Encoding.UTF8.GetBytes(value); }
        catch (FormatException) { secret = []; }
        Require(secret.Length >= 32, "RUNTIME_SECRET_MISCONFIGURED", "The tool signing secret must contain at least 32 bytes.", 503);
        return secret;
    }

    private static void Require(bool condition, string code, string message, int status)
    {
        if (!condition) throw new ToolApiException(code, message, status);
    }

    private static ToolApiException Unavailable() => new("AUTHENTICATION_REQUIRED", "The runtime session is unavailable.", 401);
}

internal sealed record RuntimeLaunch(string Mode, Guid? AttemptId, Guid? WorkspaceId, Guid? ToolId, Guid? WorkSessionId, Guid? RoleAssignmentId);
internal sealed record RuntimeGrant(string Token, string TokenType, int ExpiresIn, string RuntimeUrl, RuntimeGrantSession Session);
internal sealed record RuntimeGrantSession(Guid Id, Guid RuntimeSessionId, string Mode, bool ReadOnly, string[] Capabilities);

internal sealed record RuntimeSession(ToolRuntimeSession Session, WorkspaceView Workspace, Tool Tool, ToolVersion? Version,
    AssignmentWorkSession? Work, string UserName, bool IsUserActive, string[] Capabilities, DateTime ExpiresAt)
{
    public Guid Id => Session.Id;
    public Guid UserId => Session.UserId;
    public Guid WorkspaceId => Session.WorkspaceId;
    public Guid ToolId => Session.ToolId;
    public Guid ToolVersionId => Session.ToolVersionId;
    public Guid? WorkSessionId => Session.WorkSessionId;
    public string Mode => Session.Mode;
    public string Kind => Workspace.Kind;
    public bool ReadOnly => !Capabilities.Contains("files:write", StringComparer.Ordinal);
    public string AssetPrefix => $"/tools/{Uri.EscapeDataString(Tool.Code)}/{ToolVersionId}";
    public string RuntimePath => AssetPrefix + "/" + string.Join('/', Version!.EntryPath.Split('/').Select(Uri.EscapeDataString));
}
