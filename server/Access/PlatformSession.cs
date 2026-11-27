using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lernumi.Api.Infrastructure;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Lernumi.Api.Access;

public sealed record PlatformAuth;
internal sealed record AuthBrowser;
internal sealed record AuthLimit(int Requests);

internal sealed class AuthRateLimits(IMemoryCache cache)
{
    private readonly object gate = new();

    public bool TryAcquire(string key, int limit)
    {
        var now = DateTimeOffset.UtcNow;
        lock (gate)
        {
            var bucket = cache.Get<(DateTimeOffset Until, int Count)>(key);
            if (bucket.Until <= now) bucket = (now.AddMinutes(1), 0);
            if (bucket.Count >= limit) return false;
            cache.Set(key, (bucket.Until, bucket.Count + 1), bucket.Until);
            return true;
        }
    }
}

public static class PlatformAccess
{
    public static IServiceCollection AddPlatformAccess(this IServiceCollection services)
    {
        services.AddMemoryCache();
        services.AddSingleton<AuthRateLimits>();
        services.AddScoped<AccessService>();
        services.AddScoped<PlatformSession>();
        services.AddScoped<PlatformAccounts>();
        services.AddScoped<AccessManagement>();
        return services;
    }

    public static IApplicationBuilder UsePlatformAccess(this IApplicationBuilder app) => app.Use(async (HttpContext http, RequestDelegate next) =>
    {
        var endpoint = http.GetEndpoint();
        var requiresAuth = endpoint?.Metadata.GetMetadata<PlatformAuth>() is not null;
        var browser = endpoint?.Metadata.GetMetadata<AuthBrowser>() is not null;
        var bootstrap = http.Request.Path == "/sanctum/csrf-cookie";
        if (endpoint is null || !(requiresAuth || browser || bootstrap))
        {
            await next(http);
            return;
        }

        var sessions = http.RequestServices.GetRequiredService<PlatformSession>();
        var stateful = browser || bootstrap || sessions.FromFrontend(http.Request);
        await sessions.Authenticate(http, stateful);
        var method = http.Request.Method;
        var writes = !HttpMethods.IsGet(method) && !HttpMethods.IsHead(method) && !HttpMethods.IsOptions(method);
        if (writes && stateful) await sessions.VerifyCsrf(http);

        var authenticated = http.User.Identity?.IsAuthenticated == true;
        if (requiresAuth && !authenticated) throw new ApiException(401, "Unauthenticated.");
        if (authenticated && !bootstrap && http.User.HasClaim("lernumi:disabled", "true")) throw new ApiException(403, "This account is disabled.");

        if (endpoint.Metadata.GetMetadata<AuthLimit>() is { } limit)
        {
            var identity = http.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? http.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var key = $"auth:{endpoint.DisplayName}:{identity}";
            if (!http.RequestServices.GetRequiredService<AuthRateLimits>().TryAcquire(key, limit.Requests))
            {
                http.Response.Headers.RetryAfter = "60";
                throw new ApiException(429, "Too Many Attempts.");
            }
        }
        await next(http);
    });
}

public sealed class PlatformSession(Db db, IConfiguration config)
{
    private const string SessionClaim = "lernumi:session";
    private const string TokenClaim = "lernumi:token";
    private const string UserType = @"App\Models\User";
    private const string CsrfCookie = "XSRF-TOKEN";
    private const string AuthenticatedSession = "lernumi:browser";
    private const string ScheduledCookies = "lernumi:browser-cookies";
    private const string LaravelGuard = @"Illuminate\Auth\SessionGuard";
    private static readonly string LaravelGuardHash = Hex(SHA1.HashData(Encoding.UTF8.GetBytes(LaravelGuard)));
    private readonly string cookieName = config["SESSION_COOKIE"] is { Length: > 0 } sessionCookie && sessionCookie != "null"
        ? sessionCookie : DefaultCookieName(config["APP_NAME"] ?? "Lernumi");
    private readonly int lifetime = int.TryParse(config["SESSION_LIFETIME"], out var minutes) && minutes > 0 ? minutes : 120;

    private string RememberCookie => "remember_web_" + LaravelGuardHash;
    private string LaravelLoginKey => "login_web_" + LaravelGuardHash;

    private sealed record BrowserSession(string Id, string Token, Guid? UserId);

    public static string? SessionId(HttpContext http) => http.User.FindFirstValue(SessionClaim);
    public static long? TokenId(HttpContext http) => long.TryParse(http.User.FindFirstValue(TokenClaim), out var id) ? id : null;

    public bool FromFrontend(HttpRequest request)
    {
        var source = request.Headers.Referer.ToString();
        if (source.Length == 0) source = request.Headers.Origin.ToString();
        if (!Uri.TryCreate(source, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return false;
        var configured = config["SANCTUM_STATEFUL_DOMAINS"];
        if (configured is null)
        {
            configured = "localhost,localhost:3000,localhost:3001,127.0.0.1,127.0.0.1:8000,[::1]";
            if (Uri.TryCreate(config["APP_URL"], UriKind.Absolute, out var app)) configured += "," + app.Authority;
        }
        foreach (var domain in configured.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var permitted = domain == "__SANCTUM_CURRENT_REQUEST_HOST__" ? request.Host.ToString() : domain;
            if (Regex.IsMatch(uri.Authority, @"\A" + Regex.Escape(permitted).Replace(@"\*", ".*", StringComparison.Ordinal) + @"\z",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking))
                return true;
        }
        return false;
    }

    public async Task Authenticate(HttpContext http, bool stateful)
    {
        var browser = stateful ? await ReadBrowser(http) : null;
        if (browser is not null)
        {
            http.Items[AuthenticatedSession] = browser;
            if (browser.UserId is Guid userId)
            {
                var user = await db.Context.Users.Where(row => row.Id == userId).Select(row => new { row.Id, row.IsActive }).SingleOrDefaultAsync();
                if (user is not null)
                {
                    SetPrincipal(http, user.Id, user.IsActive, browser.Id, null);
                    await TouchSession(browser.Id);
                    ScheduleSessionCookies(http);
                    return;
                }
            }
        }

        var authorization = http.Request.Headers.Authorization.ToString();
        if (authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            var token = authorization[7..].Trim();
            var separator = token.IndexOf('|');
            long? tokenId = null;
            if (separator >= 0)
            {
                if (!long.TryParse(token[..separator], out var id) || id < 1) return;
                tokenId = id;
                token = token[(separator + 1)..];
            }
            if (token.Length is < 1 or > 512) return;
            var user = await db.One("""
                update personal_access_tokens t set last_used_at=now(),updated_at=now() from users u
                where u.id=t.tokenable_id and t.tokenable_type=@type and (@tokenId::bigint is null or t.id=@tokenId)
                  and t.token=@hash and (t.expires_at is null or t.expires_at>now())
                returning u.id,u.is_active,t.id as token_id
                """, new { tokenId, type = UserType, hash = HashToken(token) });
            if (user is not null) SetPrincipal(http, user.Id(), user.Get<bool>("is_active"), null, user.Get<long>("token_id"));
            return;
        }

        // Restore the browser session from a valid remember-me cookie after idle expiry.
        if (!stateful || !http.Request.Cookies.TryGetValue(RememberCookie, out var cookie)) return;
        var parts = (UnwrapCookie(RememberCookie, cookie) ?? "").Split('|');
        if (parts.Length < 2 || !Guid.TryParse(parts[0], out var rememberId)) return;
        var recalled = await db.Transaction(async () =>
        {
            var user = await db.Context.Users.FromSql($"select * from users where id={rememberId} for update").SingleOrDefaultAsync();
            if (user is null || !user.IsActive || !FixedEquals(parts[1], user.RememberToken)) return false;
            var restored = await CreateBrowser(http, rememberId, browser?.Token);
            SetPrincipal(http, user.Id, user.IsActive, restored.Id, null);
            return true;
        });
        if (!recalled) http.Response.Cookies.Delete(RememberCookie, CookieSettings(http, true));
    }

    public async Task Bootstrap(HttpContext http)
    {
        if (http.Items[AuthenticatedSession] is BrowserSession browser)
        {
            await TouchSession(browser.Id);
            ScheduleSessionCookies(http);
        }
        else await CreateBrowser(http, null);
    }

    public async Task VerifyCsrf(HttpContext http)
    {
        if (http.Request.Headers["Sec-Fetch-Site"].ToString() == "same-origin") return;
        if (http.Items[AuthenticatedSession] is not BrowserSession browser)
            throw new ApiException(419, "CSRF token mismatch.");
        var header = http.Request.Headers["X-CSRF-TOKEN"].ToString();
        if (header.Length == 0)
        {
            var xsrf = http.Request.Headers["X-XSRF-TOKEN"].ToString();
            header = UnwrapCookie(CsrfCookie, xsrf) ?? "";
        }
        if (header.Length == 0) header = await BodyCsrfToken(http.Request) ?? "";
        if (!FixedEquals(header, browser.Token)) throw new ApiException(419, "CSRF token mismatch.");
    }

    private static async Task<string?> BodyCsrfToken(HttpRequest request)
    {
        if (request.HasFormContentType)
            return (await request.ReadFormAsync(request.HttpContext.RequestAborted))["_token"].ToString();
        if (!request.HasJsonContentType() || request.ContentLength == 0) return request.Query["_token"].ToString();
        request.EnableBuffering();
        try
        {
            using var json = await JsonDocument.ParseAsync(request.Body, cancellationToken: request.HttpContext.RequestAborted);
            return json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("_token", out var token) && token.ValueKind == JsonValueKind.String
                ? token.GetString() : request.Query["_token"].ToString();
        }
        catch (JsonException) { return null; }
        finally { request.Body.Position = 0; }
    }

    public async Task SignIn(HttpContext http, UserAccount user, bool remember = false)
    {
        var userId = user.Id;
        if (http.Items[AuthenticatedSession] is BrowserSession current)
        {
            await db.Context.Sessions.Where(row => row.Id == current.Id).ExecuteDeleteAsync();
            if (current.UserId is Guid previousId) await RevokeRuntime(previousId, current.Id);
        }
        var browser = await CreateBrowser(http, userId);
        SetPrincipal(http, user.Id, user.IsActive, browser.Id, null);
        if (!remember) return;

        var token = user.RememberToken;
        if (string.IsNullOrEmpty(token))
        {
            token = RandomToken(30);
            await db.Context.Users.Where(row => row.Id == userId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.RememberToken, token));
        }
        // The database owns the random remember token. A password update clears that token along with all sessions.
        var options = CookieSettings(http, true);
        options.Expires = DateTimeOffset.UtcNow.AddDays(400);
        http.Response.Cookies.Append(RememberCookie, WrapCookie($"{userId}|{token}"), options);
    }

    public async Task SignOut(HttpContext http, bool all = false)
    {
        var userId = HttpApi.Actor(http);
        var session = SessionId(http);
        var token = TokenId(http);
        await db.Transaction(async () =>
        {
            if (all) await RevokeAll(userId);
            else
            {
                if (session is not null)
                {
                    await db.Context.Sessions.Where(row => row.Id == session && row.UserId == userId).ExecuteDeleteAsync();
                    await RevokeRuntime(userId, session);
                    await ForgetRememberToken(userId);
                }
                if (token is not null) await RevokeToken(userId, token.Value);
            }
        });
        http.Response.Cookies.Delete(RememberCookie, CookieSettings(http, true));
        await CreateBrowser(http, null);
    }

    public Task RevokeRuntime(Guid userId, string? session = null) =>
        db.Context.ToolRuntimeSessions.Where(row => row.UserId == userId && row.RevokedAt == null && (session == null || row.LoginSessionId == session))
            .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.RevokedAt, _ => DateTime.UtcNow));

    public async Task RevokeAll(Guid userId)
    {
        await db.Context.Sessions.Where(row => row.UserId == userId).ExecuteDeleteAsync();
        await db.Context.PersonalAccessTokens.Where(row => row.TokenableId == userId && row.TokenableType == UserType).ExecuteDeleteAsync();
        await RevokeRuntime(userId);
        await ForgetRememberToken(userId);
    }

    public async Task RevokeSession(HttpContext http, string session)
    {
        var userId = HttpApi.Actor(http);
        if (session == SessionId(http)) { await SignOut(http); return; }
        await db.Transaction(async () =>
        {
            if (await db.Context.Sessions.Where(row => row.Id == session && row.UserId == userId).ExecuteDeleteAsync() == 0)
                throw new ApiException(404, "Not Found.");
            await RevokeRuntime(userId, session);
        });
    }

    public async Task RevokeToken(Guid userId, long token)
    {
        await db.Transaction(async () =>
        {
            if (await db.Context.PersonalAccessTokens.Where(row => row.Id == token && row.TokenableId == userId && row.TokenableType == UserType)
                .ExecuteDeleteAsync() == 0)
                throw new ApiException(404, "Not Found.");
            await db.Context.ToolRuntimeSessions.Where(row => row.UserId == userId && row.LoginSessionId == null && row.RevokedAt == null)
                .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.RevokedAt, _ => DateTime.UtcNow));
        });
    }

    private Task ForgetRememberToken(Guid userId) => db.Context.Users.Where(row => row.Id == userId)
        .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.RememberToken, (string?)null));

    private Task TouchSession(string id)
    {
        var lastActivity = Now();
        return db.Context.Sessions.Where(row => row.Id == id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.LastActivity, lastActivity));
    }

    public string PublicBase(HttpRequest request) => (config["APP_URL"] ?? $"{request.Scheme}://{request.Host}{request.PathBase}").TrimEnd('/');

    private async Task<BrowserSession?> ReadBrowser(HttpContext http)
    {
        if (!http.Request.Cookies.TryGetValue(cookieName, out var cookie)) return null;
        var id = UnwrapCookie(cookieName, cookie);
        if (id is null || !Regex.IsMatch(id, "^[a-zA-Z0-9]{40}$", RegexOptions.CultureInvariant)) return null;
        var cutoff = Now() - lifetime * 60;
        var row = await db.Context.Sessions.Where(row => row.Id == id && row.LastActivity >= cutoff)
            .Select(row => new { row.UserId, row.Payload }).SingleOrDefaultAsync();
        if (row is null) return null;
        try
        {
            var raw = Encoding.UTF8.GetString(Convert.FromBase64String(row.Payload));
            if (config.GetValue<bool>("SESSION_ENCRYPT") && !raw.StartsWith('{'))
            {
                raw = DecryptLaravel(raw) ?? "";
                var framing = Regex.Match(raw, "^s:[0-9]+:\"(.*)\";$", RegexOptions.Singleline | RegexOptions.CultureInvariant);
                if (framing.Success) raw = framing.Groups[1].Value;
            }
            using var payload = JsonDocument.Parse(raw);
            if (!payload.RootElement.TryGetProperty("_token", out var token) || token.ValueKind != JsonValueKind.String) return null;
            var user = row.UserId;
            if (user is not null && (!payload.RootElement.TryGetProperty(LaravelLoginKey, out var login) || login.ValueKind != JsonValueKind.String || !Guid.TryParse(login.GetString(), out var signedIn) || signedIn != user))
                user = null;
            return new BrowserSession(id, token.GetString()!, user);
        }
        catch (Exception error) when (error is FormatException or JsonException or InvalidOperationException) { return null; }
    }

    private async Task<BrowserSession> CreateBrowser(HttpContext http, Guid? userId, string? existingToken = null)
    {
        var browser = new BrowserSession(RandomToken(20), existingToken ?? RandomToken(20), userId);
        var attributes = new Dictionary<string, object?> { ["_token"] = browser.Token };
        if (userId is not null) attributes[LaravelLoginKey] = userId;
        var lastActivity = Now();
        await db.Add(new UserSession
        {
            Id = browser.Id, UserId = userId, IpAddress = http.Connection.RemoteIpAddress?.ToString(),
            UserAgent = http.Request.Headers.UserAgent.ToString(), Payload = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(attributes)),
            LastActivity = lastActivity
        });
        // Expired database sessions can be removed opportunistically using Laravel's default cleanup lottery.
        if (RandomNumberGenerator.GetInt32(100) < 2)
            await db.Context.Sessions.Where(row => row.LastActivity < lastActivity - lifetime * 60).ExecuteDeleteAsync();
        http.Items[AuthenticatedSession] = browser;
        ScheduleSessionCookies(http);
        return browser;
    }

    private void ScheduleSessionCookies(HttpContext http)
    {
        if (http.Items.ContainsKey(ScheduledCookies)) return;
        http.Items[ScheduledCookies] = true;
        http.Response.OnStarting(() =>
        {
            if (http.Items[AuthenticatedSession] is BrowserSession browser) AppendSessionCookies(http, browser);
            return Task.CompletedTask;
        });
    }

    private void AppendSessionCookies(HttpContext http, BrowserSession browser)
    {
        var session = CookieSettings(http, true);
        if (!config.GetValue<bool>("SESSION_EXPIRE_ON_CLOSE")) session.MaxAge = TimeSpan.FromMinutes(lifetime);
        var csrf = CookieSettings(http, false);
        csrf.MaxAge = TimeSpan.FromMinutes(lifetime);
        http.Response.Cookies.Append(cookieName, WrapCookie(browser.Id), session);
        http.Response.Cookies.Append(CsrfCookie, WrapCookie(browser.Token), csrf);
    }

    private CookieOptions CookieSettings(HttpContext http, bool httpOnly)
    {
        var domain = config["SESSION_DOMAIN"];
        return new CookieOptions
        {
            HttpOnly = httpOnly, IsEssential = true,
            Secure = bool.TryParse(config["SESSION_SECURE_COOKIE"], out var secure) ? secure : http.Request.IsHttps,
            SameSite = config["SESSION_SAME_SITE"]?.ToLowerInvariant() switch { "strict" => SameSiteMode.Strict, "none" => SameSiteMode.None, "null" => SameSiteMode.Unspecified, _ => SameSiteMode.Lax },
            Path = config["SESSION_PATH"] ?? "/", Domain = string.IsNullOrWhiteSpace(domain) || domain == "null" ? null : domain
        };
    }

    private static string WrapCookie(string value) => "v1." + WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(value));

    private string? UnwrapCookie(string name, string input)
    {
        if (input.Length == 0 || input.Length > 4096) return null;
        input = Uri.UnescapeDataString(input);
        if (input.StartsWith("v1.", StringComparison.Ordinal))
        {
            try { return Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(input[3..])); }
            catch (FormatException) { return null; }
        }
        var value = DecryptLaravel(input);
        var key = LaravelKey();
        if (value is null || key is null) return null;
        var prefix = Hex(HMACSHA1.HashData(key, Encoding.UTF8.GetBytes(name + "v2"))) + "|";
        return value.Length >= prefix.Length && FixedEquals(value[..prefix.Length], prefix) ? value[prefix.Length..] : null;
    }

    private string? DecryptLaravel(string value)
    {
        var key = LaravelKey();
        if (key is null) return null;
        try
        {
            using var payload = JsonDocument.Parse(Convert.FromBase64String(value));
            var root = payload.RootElement;
            var iv = root.GetProperty("iv").GetString()!;
            var body = root.GetProperty("value").GetString()!;
            var mac = root.GetProperty("mac").GetString()!;
            if (!FixedEquals(mac, Hex(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(iv + body))))) return null;
            using var aes = Aes.Create();
            aes.Key = key;
            return Encoding.UTF8.GetString(aes.DecryptCbc(Convert.FromBase64String(body), Convert.FromBase64String(iv)));
        }
        catch (Exception error) when (error is FormatException or JsonException or CryptographicException or ArgumentException or KeyNotFoundException or InvalidOperationException) { return null; }
    }

    private byte[]? LaravelKey()
    {
        var value = config["APP_KEY"];
        if (string.IsNullOrWhiteSpace(value)) return null;
        try
        {
            var key = value.StartsWith("base64:", StringComparison.Ordinal) ? Convert.FromBase64String(value[7..]) : Encoding.UTF8.GetBytes(value);
            return key.Length is 16 or 24 or 32 ? key : null;
        }
        catch (FormatException) { return null; }
    }

    private static void SetPrincipal(HttpContext http, Guid userId, bool active, string? browser, long? token)
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, userId.ToString()) };
        if (!active) claims.Add(new("lernumi:disabled", "true"));
        if (browser is not null) claims.Add(new(SessionClaim, browser));
        if (token is not null) claims.Add(new(TokenClaim, token.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        http.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Lernumi"));
    }

    private static int Now() => checked((int)DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    private static string DefaultCookieName(string appName)
    {
        var name = appName.Normalize(NormalizationForm.FormKD).ToLowerInvariant().Replace("@", "-at-", StringComparison.Ordinal);
        name = Regex.Replace(name, @"[^a-z0-9\s_\-]", "", RegexOptions.CultureInvariant);
        return Regex.Replace(name, @"[\s_\-]+", "-", RegexOptions.CultureInvariant).Trim('-') + "-session";
    }
    internal static string RandomToken(int bytes) => Hex(RandomNumberGenerator.GetBytes(bytes));
    internal static string HashToken(string value) => Hex(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    internal static string Hex(byte[] bytes) => Convert.ToHexStringLower(bytes);
    internal static bool FixedEquals(string? first, string? second) => first is not null && second is not null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(first), Encoding.UTF8.GetBytes(second));
}
