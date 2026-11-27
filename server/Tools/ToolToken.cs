using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;

namespace Lernumi.Api.Tools;

internal static class ToolToken
{
    private static readonly string Header = WebEncoders.Base64UrlEncode("""{"typ":"JWT","alg":"HS256"}"""u8.ToArray());

    public static string Sign<T>(T claims, byte[] secret)
    {
        var body = $"{Header}.{WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(claims))}";
        var signature = WebEncoders.Base64UrlEncode(HMACSHA256.HashData(secret, Encoding.ASCII.GetBytes(body)));
        return $"{body}.{signature}";
    }

    public static JsonElement Verify(string token, byte[] secret, long now)
    {
        var segments = token.Split('.');
        if (segments.Length != 3) throw Invalid();
        try
        {
            var signature = WebEncoders.Base64UrlDecode(segments[2]);
            var body = $"{segments[0]}.{segments[1]}";
            if (!CryptographicOperations.FixedTimeEquals(signature, HMACSHA256.HashData(secret, Encoding.ASCII.GetBytes(body))))
                throw Invalid();
            using var header = JsonDocument.Parse(WebEncoders.Base64UrlDecode(segments[0]));
            if (String(header.RootElement, "alg") != "HS256") throw Invalid();
            using var parsed = JsonDocument.Parse(WebEncoders.Base64UrlDecode(segments[1]));
            var claims = parsed.RootElement;
            var issued = Integer(claims, "iat");
            var expires = Integer(claims, "exp");
            var notBefore = Integer(claims, "nbf");
            if (expires <= now || notBefore > now || (notBefore is null && issued > now)) throw Invalid();
            return claims.Clone();
        }
        catch (Exception error) when (error is FormatException or JsonException or ArgumentException)
        {
            throw Invalid();
        }
    }

    public static string? String(JsonElement claims, string key) =>
        claims.ValueKind == JsonValueKind.Object && claims.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.String
            ? field.GetString() : null;

    public static long? Integer(JsonElement claims, string key) =>
        claims.ValueKind == JsonValueKind.Object && claims.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.Number &&
        field.TryGetInt64(out var value) ? value : null;

    public static Guid? Id(JsonElement claims, string key) =>
        Guid.TryParseExact(String(claims, key), "D", out var id) ? id : null;

    private static ToolApiException Invalid() => new("AUTHENTICATION_REQUIRED", "The tool token is invalid or expired.", 401);
}
