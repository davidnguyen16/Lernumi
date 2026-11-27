namespace Lernumi.Api.Access;

public static class AccessEndpoints
{
    public static WebApplication MapAccessApi(this WebApplication app)
    {
        app.MapGet("/sanctum/csrf-cookie", async (HttpContext http, PlatformSession sessions) =>
        {
            http.Response.Headers.CacheControl = "no-store, private";
            await sessions.Bootstrap(http);
            return Results.NoContent();
        });

        var api = app.MapGroup("/api/v1");
        var browser = api.MapGroup("/auth").WithMetadata(new AuthBrowser());
        browser.MapPost("/register", (HttpContext http, PlatformAccounts accounts) => accounts.Register(http)).WithMetadata(new AuthLimit(10));
        browser.MapPost("/login", (HttpContext http, PlatformAccounts accounts) => accounts.Login(http)).WithMetadata(new AuthLimit(5));
        browser.MapPost("/forgot-password", (HttpContext http, PlatformAccounts accounts) => accounts.ForgotPassword(http)).WithMetadata(new AuthLimit(5));
        browser.MapPost("/reset-password", (HttpContext http, PlatformAccounts accounts) => accounts.ResetPassword(http)).WithMetadata(new AuthLimit(5));

        var auth = browser.MapGroup("").WithMetadata(new PlatformAuth());
        auth.MapGet("/session", (HttpContext http, PlatformAccounts accounts) => accounts.Session(http));
        auth.MapPost("/logout", async (HttpContext http, PlatformSession sessions) =>
        {
            await sessions.SignOut(http);
            return Results.NoContent();
        });
        auth.MapPost("/logout-all", async (HttpContext http, PlatformSession sessions) =>
        {
            await sessions.SignOut(http, all: true);
            return Results.NoContent();
        });
        auth.MapGet("/sessions", (HttpContext http, PlatformAccounts accounts) => accounts.Sessions(http));
        auth.MapDelete("/sessions/{session}", async (HttpContext http, PlatformSession sessions, string session) =>
        {
            await sessions.RevokeSession(http, session);
            return Results.NoContent();
        });
        auth.MapPut("/password", (HttpContext http, PlatformAccounts accounts) => accounts.ChangePassword(http)).WithMetadata(new AuthLimit(5));
        auth.MapPost("/email/verification-notification", (HttpContext http, PlatformAccounts accounts) => accounts.ResendVerification(http)).WithMetadata(new AuthLimit(5));
        auth.MapGet("/verify-email/{id}/{hash}", (HttpContext http, PlatformAccounts accounts, string id, string hash) => accounts.VerifyEmail(http, id, hash))
            .WithMetadata(new AuthLimit(10)).WithName("verification.verify");

        var authenticated = api.MapGroup("").WithMetadata(new PlatformAuth());
        MapProfile(authenticated);
        MapAdmin(authenticated);
        MapInstitutionAccess(authenticated.MapGroup("/institutions/{institution:guid}"));
        return app;
    }

    private static void MapProfile(RouteGroupBuilder api)
    {
        api.MapGet("/me", (HttpContext http, PlatformAccounts accounts) => accounts.Profile(http));
        api.MapPatch("/me", (HttpContext http, PlatformAccounts accounts) => accounts.UpdateProfile(http)).WithMetadata(new AuthLimit(10));
        api.MapPost("/me/avatar", (HttpContext http, PlatformAccounts accounts) => accounts.Avatar(http));
        api.MapDelete("/me/avatar", (HttpContext http, PlatformAccounts accounts) => accounts.DeleteAvatar(http));
        api.MapGet("/users/{user:guid}/avatar", (HttpContext http, PlatformAccounts accounts, Guid user) => accounts.ShowAvatar(http, user));
        api.MapGet("/me/role-assignments", (HttpContext http, AccessManagement management) => management.Assignments(http));
        api.MapGet("/me/role-requests", (HttpContext http, AccessManagement management) => management.RoleRequests(http));
        api.MapGet("/me/scope-requests", (HttpContext http, AccessManagement management) => management.ScopeRequests(http));
        api.MapGet("/auth/tokens", (HttpContext http, PlatformAccounts accounts) => accounts.Tokens(http));
        api.MapPost("/auth/tokens", (HttpContext http, PlatformAccounts accounts) => accounts.CreateToken(http)).WithMetadata(new AuthLimit(5));
        api.MapDelete("/auth/tokens/{token:long}", async (HttpContext http, PlatformSession sessions, long token) =>
        {
            await sessions.RevokeToken(Infrastructure.HttpApi.Actor(http), token);
            return Results.NoContent();
        });
        api.MapPost("/scope-codes/redeem", (HttpContext http, AccessManagement management) => management.RedeemScopeCode(http)).WithMetadata(new AuthLimit(10));
    }

    private static void MapAdmin(RouteGroupBuilder api)
    {
        api.MapGet("/permissions", (HttpContext http, AccessManagement management) => management.Permissions(http));
        api.MapGet("/admin/audit", (HttpContext http, AccessManagement management) => management.Audit(http));
        api.MapGet("/admin/users", (HttpContext http, AccessManagement management) => management.Users(http));
        api.MapPost("/admin/users", (HttpContext http, AccessManagement management) => management.CreateUser(http));
        api.MapGet("/admin/users/{user:guid}", (HttpContext http, AccessManagement management, Guid user) => management.ShowUser(http, user));
        api.MapMethods("/admin/users/{user:guid}", [HttpMethods.Put, HttpMethods.Patch], (HttpContext http, AccessManagement management, Guid user) => management.UpdateUser(http, user));
    }

    private static void MapInstitutionAccess(RouteGroupBuilder institutionApi)
    {
        institutionApi.MapGet("/requestable-offerings", (HttpContext http, AccessManagement manager, Guid institution) => manager.RequestableOfferings(http, institution));
        institutionApi.MapGet("/requestable-roles", (HttpContext http, AccessManagement manager, Guid institution) => manager.RequestableRoles(http, institution));
        institutionApi.MapPost("/join", (HttpContext http, AccessManagement manager, Guid institution) => manager.Join(http, institution)).WithMetadata(new AuthLimit(10));

        institutionApi.MapGet("/roles", (HttpContext http, AccessManagement manager, Guid institution) => manager.Roles(http, institution));
        institutionApi.MapPost("/roles", (HttpContext http, AccessManagement manager, Guid institution) => manager.SaveRole(http, institution, null));
        institutionApi.MapGet("/roles/{role:guid}", (HttpContext http, AccessManagement manager, Guid institution, Guid role) => manager.ShowRole(http, institution, role));
        institutionApi.MapMethods("/roles/{role:guid}", [HttpMethods.Put, HttpMethods.Patch], (HttpContext http, AccessManagement manager, Guid institution, Guid role) => manager.SaveRole(http, institution, role));
        institutionApi.MapDelete("/roles/{role:guid}", (HttpContext http, AccessManagement manager, Guid institution, Guid role) => manager.DeleteRole(http, institution, role));

        institutionApi.MapGet("/members", (HttpContext http, AccessManagement manager, Guid institution) => manager.Members(http, institution));
        institutionApi.MapGet("/role-assignments", (HttpContext http, AccessManagement manager, Guid institution) => manager.Assignments(http, institution));
        institutionApi.MapPost("/role-assignments", (HttpContext http, AccessManagement manager, Guid institution) => manager.CreateAssignment(http, institution));
        institutionApi.MapDelete("/role-assignments/{assignment:guid}", (HttpContext http, AccessManagement manager, Guid institution, Guid assignment) => manager.RevokeAssignment(http, institution, assignment));
        institutionApi.MapPost("/role-assignments/{assignment:guid}/scopes", (HttpContext http, AccessManagement manager, Guid institution, Guid assignment) => manager.CreateScope(http, institution, assignment));
        institutionApi.MapDelete("/role-assignments/{assignment:guid}/scopes/{scope:guid}", (HttpContext http, AccessManagement manager, Guid institution, Guid assignment, Guid scope) => manager.RevokeScope(http, institution, assignment, scope));

        institutionApi.MapGet("/role-requests", (HttpContext http, AccessManagement manager, Guid institution) => manager.RoleRequests(http, institution));
        institutionApi.MapPost("/role-requests", (HttpContext http, AccessManagement manager, Guid institution) => manager.CreateRoleRequest(http, institution));
        institutionApi.MapPatch("/role-requests/{application:guid}", (HttpContext http, AccessManagement manager, Guid institution, Guid application) => manager.ReviewRoleRequest(http, institution, application));
        institutionApi.MapGet("/scope-requests", (HttpContext http, AccessManagement manager, Guid institution) => manager.ScopeRequests(http, institution));
        institutionApi.MapPost("/scope-requests", (HttpContext http, AccessManagement manager, Guid institution) => manager.CreateScopeRequest(http, institution));
        institutionApi.MapPatch("/scope-requests/{application:guid}", (HttpContext http, AccessManagement manager, Guid institution, Guid application) => manager.ReviewScopeRequest(http, institution, application));
        institutionApi.MapGet("/scope-codes", (HttpContext http, AccessManagement manager, Guid institution) => manager.ScopeCodes(http, institution));
        institutionApi.MapPost("/scope-codes", (HttpContext http, AccessManagement manager, Guid institution) => manager.CreateScopeCode(http, institution));
        institutionApi.MapDelete("/scope-codes/{code:guid}", (HttpContext http, AccessManagement manager, Guid institution, Guid code) => manager.RevokeScopeCode(http, institution, code));
        institutionApi.MapGet("/audit", (HttpContext http, AccessManagement manager, Guid institution) => manager.Audit(http, institution));
    }
}
