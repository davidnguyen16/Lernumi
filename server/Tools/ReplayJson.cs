using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Lernumi.Api.Tools;

internal static class ReplayJson
{
    private static readonly JsonSerializerOptions SerializerOptions = new() { MaxDepth = 512 };

    public static string Hash<T>(T value)
    {
        var json = JsonSerializer.SerializeToElement(value, SerializerOptions);
        var canonical = new StringBuilder();
        Append(canonical, json);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString())));
    }

    public static bool IsStorable(JsonElement value)
    {
        try
        {
            return value.ValueKind switch
            {
                JsonValueKind.Array => value.EnumerateArray().All(IsStorable),
                JsonValueKind.Object => value.EnumerateObject().All(property => !property.Name.Contains('\0') && IsStorable(property.Value)),
                JsonValueKind.String => !value.GetString()!.Contains('\0'),
                JsonValueKind.Number => value.TryGetDouble(out var number) && double.IsFinite(number),
                _ => true
            };
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static void Append(StringBuilder destination, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                destination.Append('{');
                var properties = value.EnumerateObject().GroupBy(property => property.Name, StringComparer.Ordinal)
                    .Select(group => group.Last()).OrderBy(property => property.Name, StringComparer.Ordinal);
                var first = true;
                foreach (var property in properties)
                {
                    if (!first) destination.Append(',');
                    AppendString(destination, property.Name);
                    destination.Append(':');
                    Append(destination, property.Value);
                    first = false;
                }
                destination.Append('}');
                break;
            case JsonValueKind.Array:
                destination.Append('[');
                for (var index = 0; index < value.GetArrayLength(); index++)
                {
                    if (index > 0) destination.Append(',');
                    Append(destination, value[index]);
                }
                destination.Append(']');
                break;
            case JsonValueKind.String:
                AppendString(destination, value.GetString()!);
                break;
            case JsonValueKind.Number:
                AppendNumber(destination, value.GetDouble());
                break;
            default:
                destination.Append(value.GetRawText());
                break;
        }
    }

    private static void AppendString(StringBuilder destination, string value)
    {
        destination.Append('"');
        foreach (var character in value)
        {
            switch (character)
            {
                case '"': destination.Append("\\\""); break;
                case '\\': destination.Append("\\\\"); break;
                case '\b': destination.Append("\\b"); break;
                case '\f': destination.Append("\\f"); break;
                case '\n': destination.Append("\\n"); break;
                case '\r': destination.Append("\\r"); break;
                case '\t': destination.Append("\\t"); break;
                default:
                    if (character < 32) destination.Append("\\u").Append(((int)character).ToString("x4", CultureInfo.InvariantCulture));
                    else destination.Append(character);
                    break;
            }
        }
        destination.Append('"');
    }

    private static void AppendNumber(StringBuilder destination, double number)
    {
        if (number == 0)
        {
            destination.Append('0');
            return;
        }
        if (number < 0)
        {
            destination.Append('-');
            number = -number;
        }

        var parts = number.ToString("R", CultureInfo.InvariantCulture).Split('E');
        var exponent = parts.Length == 2 ? int.Parse(parts[1], CultureInfo.InvariantCulture) : 0;
        var point = parts[0].IndexOf('.');
        if (point < 0) point = parts[0].Length;
        point += exponent;
        var digits = parts[0].Replace(".", "", StringComparison.Ordinal);
        var trim = digits.Length - digits.TrimStart('0').Length;
        point -= trim;
        digits = digits.Trim('0');
        exponent = point - 1;
        if (exponent is >= 21 or < -6)
        {
            destination.Append(digits[0]);
            if (digits.Length > 1) destination.Append('.').Append(digits.AsSpan(1));
            destination.Append('e');
            if (exponent >= 0) destination.Append('+');
            destination.Append(exponent.ToString(CultureInfo.InvariantCulture));
        }
        else if (point <= 0)
        {
            destination.Append("0.").Append('0', -point).Append(digits);
        }
        else if (point >= digits.Length)
        {
            destination.Append(digits).Append('0', point - digits.Length);
        }
        else
        {
            destination.Append(digits.AsSpan(0, point)).Append('.').Append(digits.AsSpan(point));
        }
    }
}
