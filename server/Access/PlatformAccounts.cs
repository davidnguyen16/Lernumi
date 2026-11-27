using System.Globalization;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lernumi.Api.Infrastructure;
using Lernumi.Api.Workspaces;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using MimeKit;
using Npgsql;

namespace Lernumi.Api.Access;

public sealed class PlatformAccounts(Db db, AccessService access, PlatformSession sessions, IConfiguration config,
    LocalStorage storage, ILogger<PlatformAccounts> logger)
{
    private const string UserType = @"App\Models\User";
    private static readonly byte[] TemporarySigningKey = RandomNumberGenerator.GetBytes(32);
    private byte[] SigningKey => config["APP_KEY"] is { Length: > 0 } key ? Encoding.UTF8.GetBytes(key) : TemporarySigningKey;

    public async Task<IResult> Register(HttpContext http)
    {
        var input = await HttpApi.Body(http.Request);
        var firstName = OptionalString(input, "firstName", 100);
        var lastName = OptionalString(input, "lastName", 100);
        var name = input.String("name") ?? $"{firstName} {lastName}".Trim();
        ValidateName(name);
        var email = Email(input.String("email"));
        var password = Password(input.String("password"));
        ConfirmPassword(input, password);
        await EmailAvailable(email);
        var user = await CreateUser(name, firstName, lastName, email, password);
        await sessions.SignIn(http, user);
        await SendVerification(http.Request, user);
        return HttpApi.Data(await SessionData(http.Request, user), 201);
    }

    public async Task<IResult> Login(HttpContext http)
    {
        var input = await HttpApi.Body(http.Request);
        var email = Email(input.String("email"));
        var password = input.RequireString("password", 128);
        var remember = OptionalBool(input, "remember") ?? false;
        var user = await db.Transaction(async () =>
        {
            var found = await db.Context.Users.FromSql($"select * from users where email={email} for update").SingleOrDefaultAsync();
            if (found is null || !Matches(password, found.Password) || !found.IsActive)
                throw HttpApi.Invalid("email", "The provided credentials are incorrect.");
            await sessions.SignIn(http, found, remember);
            return found;
        });
        return HttpApi.Data(await SessionData(http.Request, user));
    }

    public async Task<IResult> Session(HttpContext http) => HttpApi.Data(await SessionData(http.Request, await User(HttpApi.Actor(http))));
    public async Task<IResult> Profile(HttpContext http) => HttpApi.Data(UserData(http.Request, await User(HttpApi.Actor(http))));

    public async Task<IResult> UpdateProfile(HttpContext http)
    {
        var input = await HttpApi.Body(http.Request);
        var id = HttpApi.Actor(http);
        var user = await db.Transaction(async () =>
        {
            var current = await UserForUpdate(id) ?? throw HttpApi.Missing();
            var values = new Dictionary<string, object?>();
            AddNames(input, values);
            var password = OptionalString(input, "currentPassword", 128, false);
            if (input.Has("email"))
            {
                var email = Email(input.String("email"));
                await EmailAvailable(email, id);
                values["email"] = email;
                if (email != current.Email)
                {
                    if (!Matches(password ?? "", current.Password))
                        throw HttpApi.Invalid("currentPassword", "Your current password is required to change email.");
                    values["email_verified_at"] = null;
                }
            }
            if (!values.ContainsKey("name") && (values.ContainsKey("first_name") || values.ContainsKey("last_name")))
            {
                var first = values.GetValueOrDefault("first_name") ?? current.FirstName;
                var last = values.GetValueOrDefault("last_name") ?? current.LastName;
                var name = $"{first} {last}".Trim();
                if (name.Length > 0) values["name"] = name;
            }
            return await UpdateUser(current, values);
        });
        return HttpApi.Data(UserData(http.Request, user));
    }

    public async Task<IResult> ChangePassword(HttpContext http)
    {
        var input = await HttpApi.Body(http.Request);
        var currentPassword = input.RequireString("currentPassword", 128);
        var password = Password(input.String("password"));
        ConfirmPassword(input, password);
        var id = HttpApi.Actor(http);
        await db.Transaction(async () =>
        {
            var user = await UserForUpdate(id) ?? throw HttpApi.Missing();
            if (!Matches(currentPassword, user.Password)) throw HttpApi.Invalid("currentPassword", "The current password is incorrect.");
            user.Password = HashPassword(password);
            user.UpdatedAt = DateTime.UtcNow;
            await db.SaveChanges();
            await sessions.SignOut(http, all: true);
        });
        return Results.NoContent();
    }

    public async Task<IResult> ForgotPassword(HttpContext http)
    {
        var input = await HttpApi.Body(http.Request);
        var email = Email(input.String("email"));
        var token = await db.Transaction(async () =>
        {
            if (await db.One("select id from users where email=@email for update", new { email }) is null) return null;
            if (await db.Context.PasswordResetTokens.AnyAsync(row => row.Email == email && row.CreatedAt > DateTime.UtcNow.AddSeconds(-60))) return null;
            var clear = PlatformSession.RandomToken(32);
            await db.Execute("""
                insert into password_reset_tokens(email,token,created_at) values(@email,@hash,now())
                on conflict (email) do update set token=excluded.token,created_at=excluded.created_at
                """, new { email, hash = HashPassword(clear) });
            return clear;
        });
        if (token is not null)
        {
            var url = QueryHelpers.AddQueryString((config["FRONTEND_URL"] ?? sessions.PublicBase(http.Request)).TrimEnd('/') + "/reset-password",
                new Dictionary<string, string?> { ["token"] = token, ["email"] = email });
            await SendMail(email, "Reset Password Notification", $"Reset your Lernumi password using this link. It expires in 60 minutes.\n\n{url}");
        }
        return HttpApi.Json(new { message = "If the account exists, a password reset link has been sent." });
    }

    public async Task<IResult> ResetPassword(HttpContext http)
    {
        var input = await HttpApi.Body(http.Request);
        var email = Email(input.String("email"));
        var token = input.RequireString("token", 512);
        var password = Password(input.String("password"));
        ConfirmPassword(input, password);
        await db.Transaction(async () =>
        {
            var user = await db.Context.Users.FromSql($"select * from users where email={email} for update").AsTracking().SingleOrDefaultAsync();
            if (user is null) throw HttpApi.Invalid("email", "We can't find a user with that email address.");
            var record = await db.Context.PasswordResetTokens.FromSql($"""
                select * from password_reset_tokens where email={email} and created_at>=now()-interval '60 minutes' for update
                """).SingleOrDefaultAsync();
            if (record is null || !Matches(token, record.Token)) throw HttpApi.Invalid("email", "This password reset token is invalid.");
            user.Password = HashPassword(password);
            user.UpdatedAt = DateTime.UtcNow;
            await db.SaveChanges();
            await db.Context.PasswordResetTokens.Where(row => row.Email == email).ExecuteDeleteAsync();
            await sessions.RevokeAll(user.Id);
        });
        return HttpApi.Json(new { message = "Password reset. You may sign in." });
    }

    public async Task<IResult> VerifyEmail(HttpContext http, string id, string hash)
    {
        var signature = http.Request.Query["signature"].ToString();
        if (!long.TryParse(http.Request.Query["expires"], out var expires) || expires < DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            throw HttpApi.Error(403, "Invalid signature.");
        var query = string.Join('&', (http.Request.QueryString.Value ?? "").TrimStart('?').Split('&').Where(part => !part.StartsWith("signature=", StringComparison.Ordinal)));
        var url = http.Request.GetEncodedUrl().Split('?', 2)[0] + "?" + query;
        var configuredUrl = sessions.PublicBase(http.Request) + http.Request.Path + "?" + query;
        if (!PlatformSession.FixedEquals(signature, Signature(url)) && !PlatformSession.FixedEquals(signature, Signature(configuredUrl)))
            throw HttpApi.Error(403, "Invalid signature.");
        var actor = HttpApi.Actor(http);
        if (!Guid.TryParse(id, out var parsed) || parsed != actor) throw HttpApi.Error(403, "This action is unauthorized.");
        await db.Transaction(async () =>
        {
            var user = await UserForUpdate(actor) ?? throw HttpApi.Missing();
            if (!PlatformSession.FixedEquals(hash, EmailHash(user.Email))) throw HttpApi.Error(403, "This action is unauthorized.");
            if (user.EmailVerifiedAt is null)
            {
                user.EmailVerifiedAt = user.UpdatedAt = DateTime.UtcNow;
                await db.SaveChanges();
            }
        });
        return HttpApi.Json(new { message = "Email verified." });
    }

    public async Task<IResult> ResendVerification(HttpContext http)
    {
        var user = await User(HttpApi.Actor(http));
        if (user.EmailVerifiedAt is null) await SendVerification(http.Request, user);
        return HttpApi.Json(new { message = "If verification is needed, a verification link has been sent." });
    }

    public async Task<IResult> Avatar(HttpContext http)
    {
        if (!http.Request.HasFormContentType) throw HttpApi.Invalid("avatar", "The avatar field is required.");
        var form = await http.Request.ReadFormAsync(http.RequestAborted);
        var file = form.Files.GetFile("avatar") ?? throw HttpApi.Invalid("avatar", "The avatar field is required.");
        if (file.Length > 5 * 1024 * 1024) throw HttpApi.Invalid("avatar", "The avatar field must not be greater than 5120 kilobytes.");
        await using var source = file.OpenReadStream();
        var extension = await ImageExtension(source) ?? throw HttpApi.Invalid("avatar", "The avatar field must be a file of type: jpg, jpeg, png, webp.");
        var key = $"avatars/{PlatformSession.RandomToken(20)}.{extension}";
        var id = HttpApi.Actor(http);
        (UserAccount User, string? OldKey) saved;
        try
        {
            await storage.WriteAsync(key, source, 5 * 1024 * 1024);
            saved = await db.Transaction(async () =>
            {
                var user = await UserForUpdate(id) ?? throw HttpApi.Missing();
                var oldKey = user.AvatarKey;
                user.AvatarKey = key;
                user.UpdatedAt = DateTime.UtcNow;
                await db.SaveChanges();
                return (user, oldKey);
            });
        }
        catch { DeleteAvatarFile(key); throw; }
        DeleteAvatarFile(saved.OldKey);
        return HttpApi.Data(UserData(http.Request, saved.User));
    }

    public async Task<IResult> DeleteAvatar(HttpContext http)
    {
        var id = HttpApi.Actor(http);
        var previous = await db.Transaction(async () =>
        {
            var user = await UserForUpdate(id) ?? throw HttpApi.Missing();
            var oldKey = user.AvatarKey;
            user.AvatarKey = null;
            user.UpdatedAt = DateTime.UtcNow;
            await db.SaveChanges();
            return oldKey;
        });
        DeleteAvatarFile(previous);
        return Results.NoContent();
    }

    public async Task<IResult> ShowAvatar(HttpContext http, Guid user)
    {
        var path = AvatarPath((await User(user)).AvatarKey);
        if (path is null || !File.Exists(path)) throw HttpApi.Missing();
        var contentType = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".jpeg" or ".jpg" => "image/jpeg", ".png" => "image/png", ".webp" => "image/webp", _ => "application/octet-stream"
        };
        http.Response.Headers.CacheControl = "private, max-age=3600";
        http.Response.Headers.XContentTypeOptions = "nosniff";
        return Results.File(path, contentType);
    }

    public async Task<IResult> Sessions(HttpContext http)
    {
        var userId = HttpApi.Actor(http);
        var current = PlatformSession.SessionId(http);
        var rows = await db.Context.Sessions.Where(row => row.UserId == userId).OrderByDescending(row => row.LastActivity)
            .Select(row => new { id = row.Id, ipAddress = row.IpAddress, userAgent = row.UserAgent, lastActivity = row.LastActivity, current = current == row.Id })
            .ToListAsync();
        return HttpApi.Data(rows);
    }

    public async Task<IResult> Tokens(HttpContext http)
    {
        var userId = HttpApi.Actor(http);
        var rows = await db.Context.PersonalAccessTokens.Where(row => row.TokenableId == userId && row.TokenableType == UserType)
            .OrderByDescending(row => row.CreatedAt).Select(row => new { row.Id, row.Name, row.LastUsedAt, row.ExpiresAt, row.CreatedAt }).ToListAsync();
        return HttpApi.Data(rows.Select(row => new
        {
            id = row.Id, name = row.Name, lastUsedAt = HttpApi.Iso(row.LastUsedAt),
            expiresAt = HttpApi.Iso(row.ExpiresAt), createdAt = HttpApi.Iso(row.CreatedAt)
        }));
    }

    public async Task<IResult> CreateToken(HttpContext http)
    {
        var input = await HttpApi.Body(http.Request);
        var name = input.RequireString("name", 100);
        var password = input.RequireString("currentPassword", 128);
        var expires = Expiry(input, DateTime.UtcNow.AddDays(30), false);
        var userId = HttpApi.Actor(http);
        var response = await db.Transaction(async () =>
        {
            var user = await UserForUpdate(userId) ?? throw HttpApi.Missing();
            if (!Matches(password, user.Password)) throw HttpApi.Invalid("currentPassword", "The current password is incorrect.");
            if (!user.IsActive) throw HttpApi.Error(403, "This account is disabled.");
            var prefix = config["SANCTUM_TOKEN_PREFIX"];
            var secret = (prefix == "null" ? null : prefix) + PlatformSession.RandomToken(24);
            var now = DateTime.UtcNow;
            var row = new PersonalAccessToken
            {
                TokenableType = UserType, TokenableId = userId, Name = name, Token = PlatformSession.HashToken(secret), Abilities = "[\"*\"]",
                ExpiresAt = expires, CreatedAt = now, UpdatedAt = now
            };
            await db.Add(row);
            var storedExpiry = await db.Context.PersonalAccessTokens.Where(token => token.Id == row.Id).Select(token => token.ExpiresAt).SingleAsync();
            return new { id = row.Id, token = $"{row.Id}|{secret}", expiresAt = HttpApi.Iso(storedExpiry) };
        });
        return HttpApi.Data(response, 201);
    }

    public Task CreateAdmin(string email, string name, string password)
    {
        email = Email(email);
        ValidateName(name);
        var hash = HashPassword(Password(password, 12));
        return db.Transaction(async () =>
        {
            var id = await db.Scalar<Guid>("""
                insert into users(id,email,name,password,is_admin,is_active,email_verified_at,created_at,updated_at)
                values(@id,@email,@name,@hash,true,true,now(),now(),now())
                on conflict(email) do update set name=excluded.name,password=excluded.password,is_admin=true,is_active=true,
                    email_verified_at=now(),updated_at=now() returning id
                """, new { id = Guid.NewGuid(), email, name, hash });
            await sessions.RevokeAll(id);
        });
    }

    public string HashPassword(string value)
    {
        var cost = int.TryParse(config["BCRYPT_ROUNDS"], out var rounds) && rounds is >= 4 and <= 31 ? rounds : 12;
        return BCrypt.Net.BCrypt.HashPassword(value, BCrypt.Net.BCrypt.GenerateSalt(cost, 'y'));
    }

    internal async Task<UserAccount> User(Guid id) =>
        await db.Context.Users.SingleOrDefaultAsync(row => row.Id == id) ?? throw HttpApi.Missing();

    internal Task<UserAccount?> UserForUpdate(Guid id) =>
        db.Context.Users.FromSql($"select * from users where id={id} for update").AsTracking().SingleOrDefaultAsync();

    internal async Task<UserAccount> CreateUser(string name, string? firstName, string? lastName, string email, string password, bool admin = false, bool active = true)
    {
        try
        {
            var now = DateTime.UtcNow;
            var user = new UserAccount
            {
                Id = Guid.NewGuid(), Name = name, FirstName = firstName, LastName = lastName, Email = email, Password = HashPassword(password),
                IsAdmin = admin, IsActive = active, CreatedAt = now, UpdatedAt = now
            };
            await db.Add(user);
            return await User(user.Id);
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.UniqueViolation && error.ConstraintName == "users_email_unique")
        {
            throw HttpApi.Invalid("email", "The email has already been taken.");
        }
    }

    internal async Task<UserAccount> UpdateUser(UserAccount user, Dictionary<string, object?> values)
    {
        if (values.Count == 0) return user;
        if (values.TryGetValue("name", out var name)) user.Name = (string)name!;
        if (values.TryGetValue("first_name", out var firstName)) user.FirstName = (string?)firstName;
        if (values.TryGetValue("last_name", out var lastName)) user.LastName = (string?)lastName;
        if (values.TryGetValue("email", out var email)) user.Email = (string)email!;
        if (values.ContainsKey("email_verified_at")) user.EmailVerifiedAt = null;
        if (values.TryGetValue("password", out var password)) user.Password = (string)password!;
        if (values.TryGetValue("is_admin", out var admin)) user.IsAdmin = (bool)admin!;
        if (values.TryGetValue("is_active", out var active)) user.IsActive = (bool)active!;
        user.UpdatedAt = DateTime.UtcNow;
        try { await db.SaveChanges(); return user; }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.UniqueViolation && error.ConstraintName == "users_email_unique")
        { throw HttpApi.Invalid("email", "The email has already been taken."); }
    }

    internal async Task EmailAvailable(string email, Guid? id = null)
    {
        if (await db.Context.Users.AnyAsync(row => row.Email == email && (!id.HasValue || row.Id != id)))
            throw HttpApi.Invalid("email", "The email has already been taken.");
    }

    internal object UserData(HttpRequest request, UserAccount user, int? roleCount = null, int? attemptCount = null)
    {
        var data = new Dictionary<string, object?>
        {
            ["id"] = user.Id, ["name"] = user.Name, ["firstName"] = user.FirstName, ["lastName"] = user.LastName,
            ["email"] = user.Email, ["emailVerified"] = user.EmailVerifiedAt is not null, ["isAdmin"] = user.IsAdmin, ["isSystemAdmin"] = user.IsAdmin,
            ["isActive"] = user.IsActive, ["avatarUrl"] = user.AvatarKey is not null ? $"{sessions.PublicBase(request)}/api/v1/users/{user.Id}/avatar" : null,
            ["createdAt"] = HttpApi.Iso(user.CreatedAt)
        };
        if (roleCount is not null) data["counts"] = new { roles = roleCount, attempts = attemptCount };
        return data;
    }

    internal static void AddNames(Input input, Dictionary<string, object?> values)
    {
        if (input.Has("name")) values["name"] = ValidateName(input.String("name"));
        if (input.Has("firstName")) values["first_name"] = OptionalString(input, "firstName", 100);
        if (input.Has("lastName")) values["last_name"] = OptionalString(input, "lastName", 100);
    }

    internal static string? OptionalString(Input input, string key, int length, bool nullable = true)
    {
        if (!input.Has(key)) return null;
        var text = input.String(key);
        var raw = input.Raw(key).ValueKind;
        if (text is null && (!nullable || raw is not (JsonValueKind.Null or JsonValueKind.String)))
            throw HttpApi.Invalid(key, $"The {key} field must be a string.");
        if (text is not null && text.EnumerateRunes().Count() > length) throw HttpApi.Invalid(key, $"The {key} field must not be greater than {length} characters.");
        return text;
    }

    internal static bool? OptionalBool(Input input, string key) => input.Has(key)
        ? input.Bool(key) ?? throw HttpApi.Invalid(key, $"The {key} field must be true or false.") : null;

    internal static DateTime Expiry(Input input, DateTime fallback, bool nullable)
    {
        if (!input.Has("expiresAt") || (nullable && input.Raw("expiresAt").ValueKind == JsonValueKind.Null)) return fallback;
        if (!DateTimeOffset.TryParse(input.String("expiresAt"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var expires)
            || expires <= DateTimeOffset.UtcNow || expires >= DateTimeOffset.UtcNow.AddYears(1))
            throw HttpApi.Invalid("expiresAt", "The expiresAt field must be a valid date within the next year.");
        return expires.UtcDateTime;
    }

    internal static string Email(string? value)
    {
        var email = value?.Trim().ToLowerInvariant();
        if (email is null || email.Length > 254 || !MailAddress.TryCreate(email, out var address) || address.Address != email || !email.Contains('@'))
            throw HttpApi.Invalid("email", "The email field must be a valid email address.");
        return email;
    }

    internal static string Password(string? value, int minimum = 10)
    {
        if (value is null || value.EnumerateRunes().Count() < minimum || !value.EnumerateRunes().Any(Rune.IsLetter) || !value.EnumerateRunes().Any(Rune.IsDigit))
            throw HttpApi.Invalid("password", $"The password field must be at least {minimum} characters and contain letters and numbers.");
        if (Encoding.UTF8.GetByteCount(value) > 72 || value.Contains('\0')) throw HttpApi.Invalid("password", "The password must not exceed 72 bytes or contain a null character.");
        return value;
    }

    private static string ValidateName(string? name) => !string.IsNullOrWhiteSpace(name) && name.EnumerateRunes().Count() <= 200
        ? name : throw HttpApi.Invalid("name", "The name field is required and must not be greater than 200 characters.");

    private static bool Matches(string password, string? hash)
    {
        if (string.IsNullOrEmpty(hash) || hash.Length != 60 || Encoding.UTF8.GetByteCount(password) > 72 || password.Contains('\0')) return false;
        try { return BCrypt.Net.BCrypt.Verify(password, hash); }
        catch (BCrypt.Net.SaltParseException) { return false; }
    }

    private static void ConfirmPassword(Input input, string password)
    {
        var confirmation = input.Has("passwordConfirmation") ? input.String("passwordConfirmation") : input.String("password_confirmation");
        if (password != confirmation) throw HttpApi.Invalid("password", "The password field confirmation does not match.");
    }

    private async Task<object> SessionData(HttpRequest request, UserAccount user) => new
    {
        user = UserData(request, user), contexts = await access.Contexts(user.Id), isAdmin = await access.IsAdmin(user.Id)
    };

    private async Task SendVerification(HttpRequest request, UserAccount user)
    {
        var email = user.Email;
        var expires = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();
        var link = $"{sessions.PublicBase(request)}/api/v1/auth/verify-email/{user.Id}/{EmailHash(email)}?expires={expires}";
        var url = $"{link}&signature={Signature(link)}";
        await SendMail(email, "Verify Email Address", $"Verify your email address for Lernumi using this link.\n\n{url}");
    }

    private string Signature(string value) => PlatformSession.Hex(HMACSHA256.HashData(SigningKey, Encoding.UTF8.GetBytes(value)));
    private static string EmailHash(string email) => PlatformSession.Hex(SHA1.HashData(Encoding.UTF8.GetBytes(email)));

    private async Task SendMail(string email, string subject, string body)
    {
        var transport = config["MAIL_MAILER"] ?? "log";
        if (transport == "array") return;
        if (transport == "smtp")
        {
            await SendSmtp(email, subject, body);
            return;
        }
        if (transport == "failover")
        {
            try { await SendSmtp(email, subject, body); return; }
            catch (Exception error) when (error is IOException or MailKit.CommandException or MailKit.Security.AuthenticationException or SslHandshakeException or System.Net.Sockets.SocketException)
            { logger.LogWarning(error, "SMTP mail delivery failed. Using the configured log fallback."); }
        }
        else if (transport != "log") throw new InvalidOperationException("MAIL_MAILER must be smtp, log, array, or failover.");
        logger.LogInformation("Mail to {Email} / {Subject}\n{Body}", email, subject, body);
    }

    private async Task SendSmtp(string email, string subject, string body)
    {
        Uri? url = null;
        if (MailSetting("MAIL_URL") is { } urlValue && (!Uri.TryCreate(urlValue, UriKind.Absolute, out url) || url.Scheme is not ("smtp" or "smtps")))
            throw new InvalidOperationException("MAIL_URL must be an SMTP URL.");
        var credentials = url?.UserInfo.Split(':', 2).Select(Uri.UnescapeDataString).ToArray();
        var username = credentials is { Length: > 0 } && credentials[0].Length > 0 ? credentials[0] : MailSetting("MAIL_USERNAME");
        var password = credentials is { Length: > 1 } ? credentials[1] : MailSetting("MAIL_PASSWORD");
        var scheme = url?.Scheme ?? MailSetting("MAIL_SCHEME") ?? MailSetting("MAIL_ENCRYPTION");
        var secure = scheme switch { "smtps" or "ssl" => SecureSocketOptions.SslOnConnect, "tls" => SecureSocketOptions.StartTls, _ => SecureSocketOptions.Auto };
        var port = url is { Port: > 0 } ? url.Port : config.GetValue("MAIL_PORT", secure == SecureSocketOptions.SslOnConnect ? 465 : 2525);
        using var client = new MailKit.Net.Smtp.SmtpClient();
        if ((MailSetting("MAIL_EHLO_DOMAIN") ?? PublicHost()) is { } domain) client.LocalDomain = domain;
        await client.ConnectAsync(url?.Host ?? MailSetting("MAIL_HOST") ?? "127.0.0.1", port, secure);
        if (username is not null) await client.AuthenticateAsync(username, password ?? "");
        var message = new MimeMessage
        {
            Subject = subject, Body = new TextPart("plain") { Text = body }
        };
        message.From.Add(new MailboxAddress(MailSetting("MAIL_FROM_NAME") ?? "Lernumi", MailSetting("MAIL_FROM_ADDRESS") ?? "hello@example.com"));
        message.To.Add(MailboxAddress.Parse(email));
        await client.SendAsync(new SmtpSendRequest(message));
        await client.DisconnectAsync(true);
    }

    private string? MailSetting(string key) => config[key] is { Length: > 0 } value && value != "null" ? value : null;
    private string? PublicHost() => Uri.TryCreate(config["APP_URL"], UriKind.Absolute, out var app) ? app.Host : null;

    private string? AvatarPath(string? key)
    {
        if (string.IsNullOrEmpty(key) || !key.StartsWith("avatars/", StringComparison.Ordinal) || key.Contains('\\')) return null;
        var name = key[8..];
        if (name.Length == 0 || name.Contains('/') || name is "." or ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
        return storage.FilePath(key);
    }

    private void DeleteAvatarFile(string? key)
    {
        var path = AvatarPath(key);
        if (path is null) return;
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { logger.LogWarning(error, "Could not delete replaced avatar {AvatarKey}.", key); }
    }

    private static async Task<string?> ImageExtension(Stream source)
    {
        var header = new byte[12];
        var seen = await source.ReadAtLeastAsync(header, header.Length, false);
        source.Position = 0;
        if (seen >= 3 && header[0] == 0xff && header[1] == 0xd8 && header[2] == 0xff) return "jpg";
        if (seen >= 8 && header.AsSpan(0, 8).SequenceEqual(new byte[] { 0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a })) return "png";
        if (seen == 12 && header.AsSpan(0, 4).SequenceEqual("RIFF"u8) && header.AsSpan(8, 4).SequenceEqual("WEBP"u8)) return "webp";
        return null;
    }
}
