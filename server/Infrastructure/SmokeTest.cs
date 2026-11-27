using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lernumi.Api.Persistence;
using Lernumi.Api.Workspaces;
using Lernumi.Api.Academic;
using Microsoft.EntityFrameworkCore;

namespace Lernumi.Api.Infrastructure;

internal sealed class SmokeTest(IConfiguration configuration, Db db, LocalStorage storage)
{
    public async Task Run()
    {
        var platform = CommandLine.LocalOrigin(configuration["SMOKE_BASE_URL"] ?? configuration["APP_URL"] ?? "http://localhost:8000");
        var origin = CommandLine.LocalOrigin(configuration["FRONTEND_URL"] ?? "http://localhost:3001");
        var runtimeOrigin = CommandLine.LocalOrigin(configuration["TOOL_RUNTIME_ORIGIN"] ?? "http://127.0.0.1:8000");
        using var anonymous = new Browser(platform, origin);
        using var admin = new Browser(platform, origin);
        using var teacher = new Browser(platform, origin);
        using var student = new Browser(platform, origin);
        using var runtime = new Browser(runtimeOrigin, runtimeOrigin);

        await anonymous.Send("GET", "/up", 200);
        await anonymous.Send("GET", "/api/v1/health", 200);
        await anonymous.Send("HEAD", "/api/v1/health", 200);
        await anonymous.Send("GET", "/api/v1/auth/session", 401);
        await anonymous.Send("GET", "/sanctum/csrf-cookie", 204);
        await anonymous.Send("POST", "/api/v1/auth/login", 419,
            JsonContent.Create(new { email = "csrf-check@example.test", password = "CsrfProbe123!" }), csrf: false);
        Console.WriteLine("OK readiness, authentication and CSRF");

        var workspaceName = $"HTTP smoke {Guid.CreateVersion7()}";
        Guid? workspaceId = null;
        try
        {
            var password = configuration["DEMO_PASSWORD"] ?? "LernumiDemo123!";
            await admin.Login("admin", password);
            await teacher.Login("teacher", password);
            await student.Login("student", password);
            var institution = DemoSeeder.InstitutionId;
            await admin.Send("GET", "/api/v1/admin/institutions", 200);
            await student.Send("GET", "/api/v1/admin/institutions", 403);
            await admin.Send("GET", $"/api/v1/institutions/{institution}", 200);
            var marking = await teacher.Send("GET", $"/api/v1/institutions/{institution}/marking", 200);
            Check(marking.Json.GetProperty("terms").GetArrayLength() > 0, "The teacher has no demo marking offering.");
            var offerings = await student.Send("GET", "/api/v1/me/offerings", 200);
            var offering = offerings.Json.GetProperty("offerings").EnumerateArray().First(item => item.GetProperty("institution").GetProperty("id").GetGuid() == institution);
            var offeringId = offering.GetProperty("id").GetGuid();
            var details = await student.Send("GET", $"/api/v1/me/offerings/{offeringId}", 200);
            var assessment = details.Json.GetProperty("offering").GetProperty("assessments")[0].GetProperty("id").GetGuid();
            await student.Send("GET", $"/api/v1/me/assessments/{assessment}", 200);
            Console.WriteLine("OK administrative access, teacher marking and published student assessments");
            await AcademicSmoke.Run(admin, teacher, student, institution, offeringId);

            var workspace = (await student.Send("POST", "/api/v1/workspaces", 201, JsonContent.Create(new { name = workspaceName }))).Json.GetProperty("data");
            workspaceId = workspace.GetProperty("id").GetGuid();
            Check(workspace.GetProperty("kind").GetString() == "PERSONAL", "The workspace should be personal.");
            var workspacePath = $"/api/v1/workspaces/{workspaceId}";
            var documentPath = workspacePath + "/documents";
            var bytes = new byte[3 * 1024 * 1024];
            Array.Fill(bytes, (byte)'x');
            var hash = Hash(bytes);
            var upload = new MultipartFormDataContent();
            upload.Add(new StringContent("FILE"), "entryKind");
            var file = new ByteArrayContent(bytes);
            file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            upload.Add(file, "file", "smoke-upload.bin");
            var uploaded = (await student.Send("POST", documentPath, 201, upload)).Json.GetProperty("data");
            Check(uploaded.GetProperty("contentHash").GetString() == hash && uploaded.GetProperty("sizeBytes").GetInt32() == bytes.Length, "Uploaded file metadata did not match the sample.");
            var contentPath = $"{documentPath}/{uploaded.GetProperty("id").GetGuid()}/content";
            var download = await student.Send("GET", contentPath, 200);
            var etag = '"' + hash + '"';
            Check(Hash(download.Body) == hash && download.ETag == etag, "Downloaded bytes or ETag did not match the sample.");
            var replacement = "Smoke overwrite preserves whitespace.\n  last line  \n";
            var overwrite = await student.Send("PUT", contentPath, 200, new StringContent(replacement), ifMatch: etag);
            Check(overwrite.ETag == '"' + Hash(Encoding.UTF8.GetBytes(replacement)) + '"', "Overwrite returned an unexpected ETag.");
            await student.Send("PUT", contentPath, 412, new StringContent("stale overwrite"), ifMatch: etag);
            Check(Encoding.UTF8.GetString((await student.Send("GET", contentPath, 200)).Body) == replacement, "Raw overwrite changed the supplied bytes.");
            await teacher.Send("GET", workspacePath, 404);
            await teacher.Send("GET", contentPath, 404);
            Console.WriteLine("OK 3 MiB upload, ETag writes and private workspace isolation");

            var tools = (await student.Send("GET", "/api/v1/tools?per_page=100", 200)).Json.GetProperty("data");
            var tool = tools.EnumerateArray().First(item => item.GetProperty("code").GetString() == "demo-api-probe");
            var toolId = tool.GetProperty("id").GetGuid();
            var activeVersion = tool.GetProperty("activeVersionId").GetGuid();
            var launch = await student.Send("POST", "/api/tool/v1/sessions", 201, JsonContent.Create(new { mode = "PERSONAL", workspaceId, toolId }));
            var token = launch.Json.GetProperty("token").GetString();
            Check(!string.IsNullOrEmpty(token), "Runtime launch did not return a capability token.");
            var context = (await runtime.Send("GET", "/api/tool/v1/context", 200, token: token)).Json.GetProperty("workspace");
            Check(context.GetProperty("id").GetGuid() == workspaceId && context.GetProperty("kind").GetString() == "PERSONAL", "Runtime context was not bound to the personal workspace.");
            var auth = await runtime.Send("POST", "/api/tool/v1/runtime-auth", 200, token: token);
            var assetPath = auth.Json.GetProperty("runtimePath").GetString();
            Check(assetPath?.StartsWith($"/tools/demo-api-probe/{activeVersion}/", StringComparison.Ordinal) == true, "Runtime authentication returned an unexpected asset path.");
            var asset = await runtime.Send("GET", assetPath!, 200);
            Check(asset.MediaType == "text/html", "Runtime asset was not served as HTML.");
            var refreshed = await runtime.Send("POST", "/api/tool/v1/token", 200, token: token);
            Check(!string.IsNullOrEmpty(refreshed.Json.GetProperty("token").GetString()), "Runtime token refresh failed.");
            await runtime.Send("GET", "/api/v1/health", 404);
            await student.Send("DELETE", workspacePath, 204);
            await student.Send("GET", workspacePath, 404);
            await runtime.Send("GET", "/api/tool/v1/context", 401, token: token);
            Console.WriteLine("OK runtime origin, capabilities, asset authorization and session revocation");
        }
        finally
        {
            if (student.User is { } user)
            {
                var deleted = (await db.One("""
                    DELETE FROM workspaces w USING personal_workspaces p
                    WHERE w.id = p.workspace_id AND p.user_id = @user AND w.name = @workspaceName
                        AND NOT EXISTS (SELECT 1 FROM assignment_workspaces aw WHERE aw.workspace_id = w.id)
                    RETURNING w.id
                    """, new { user, workspaceName }))?.Id();
                if ((workspaceId ?? deleted) is { } id && !await db.Context.Workspaces.AnyAsync(row => row.Id == id))
                    foreach (var blob in E2eFixture.FindBlobs(storage, id)) storage.Delete(blob);
            }
            foreach (var browser in new[] { student, teacher, admin }) await browser.Logout();
        }
        Console.WriteLine("OK cleanup and logout. HTTP smoke passed.");
    }

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static void Check(bool valid, string message)
    {
        if (!valid) throw new InvalidOperationException(message);
    }

    internal sealed record Response(byte[] Body, string? ETag, string? MediaType)
    {
        public JsonElement Json => JsonSerializer.Deserialize<JsonElement>(Body);
    }

    internal sealed class Browser : IDisposable
    {
        private readonly HttpClient client;
        private readonly CookieContainer cookies = new();
        private readonly Uri origin;
        public Guid? User { get; private set; }

        public Browser(Uri platform, Uri origin)
        {
            this.origin = origin;
            client = new HttpClient(new HttpClientHandler { CookieContainer = cookies, AllowAutoRedirect = false }) { BaseAddress = platform, Timeout = TimeSpan.FromSeconds(30) };
        }

        public async Task<Response> Send(string method, string path, int status, HttpContent? content = null, bool csrf = true, string? token = null, string? ifMatch = null)
        {
            Check(path.StartsWith('/') && !path.StartsWith("//", StringComparison.Ordinal) && !path.Contains('\\'), "Invalid test request path.");
            using var request = new HttpRequestMessage(new HttpMethod(method), path) { Content = content };
            request.Headers.Accept.ParseAdd("application/json");
            request.Headers.TryAddWithoutValidation("Origin", origin.GetLeftPart(UriPartial.Authority));
            request.Headers.Referrer = origin;
            if (csrf && method is not ("GET" or "HEAD" or "OPTIONS") && cookies.GetCookies(client.BaseAddress!)["XSRF-TOKEN"] is { } xsrf)
                request.Headers.TryAddWithoutValidation("X-XSRF-TOKEN", Uri.UnescapeDataString(xsrf.Value));
            if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (ifMatch is not null) request.Headers.IfMatch.ParseAdd(ifMatch);
            using var response = await client.SendAsync(request);
            Check((int)response.StatusCode == status, $"{method} {path} expected HTTP {status}, received {(int)response.StatusCode}.");
            return new Response(await response.Content.ReadAsByteArrayAsync(), response.Headers.ETag?.ToString(), response.Content.Headers.ContentType?.MediaType);
        }

        public async Task Login(string account, string password)
        {
            await Send("GET", "/sanctum/csrf-cookie", 204);
            var session = await Send("POST", "/api/v1/auth/login", 200, JsonContent.Create(new { email = account + "@lernumi.test", password }));
            User = session.Json.GetProperty("data").GetProperty("user").GetProperty("id").GetGuid();
        }

        public async Task Logout()
        {
            if (User is null) return;
            await Send("POST", "/api/v1/auth/logout", 204);
            await Send("GET", "/api/v1/auth/session", 401);
        }

        public void Dispose() => client.Dispose();
    }
}
