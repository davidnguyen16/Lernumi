using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lernumi.Api.Infrastructure;

namespace Lernumi.Api.Academic;

internal sealed class DomainInput(Func<string, JsonElement> field, string prefix = "")
{
    private readonly Dictionary<string, string[]> errors = [];

    public DomainInput(Input body, string prefix = "") : this(body.Raw, prefix) {}
    public DomainInput(JsonElement body, string prefix = "") : this(key =>
        body.ValueKind == JsonValueKind.Object && body.TryGetProperty(key, out var value) ? value : default, prefix) {}

    public Dictionary<string, string[]> Errors => errors;
    public bool Has(string key) => Raw(key).ValueKind != JsonValueKind.Undefined;
    public JsonElement Raw(string key) => field(key);

    public void Reject(string key, string message) => errors.TryAdd(prefix + key, [message]);

    public void Complete()
    {
        if (errors.Count == 0) return;
        var suffix = errors.Count == 1 ? "" : $" (and {errors.Count - 1} more error{(errors.Count == 2 ? "" : "s")})";
        throw new ApiException(422, errors.First().Value[0] + suffix, errors);
    }

    public string? Text(string key, int max, bool required = false, bool nullable = false)
    {
        var element = Raw(key);
        var value = element.ValueKind == JsonValueKind.String ? element.GetString()?.Trim() : null;
        if (value == "") value = null;
        if (!Present(key, required, nullable, value is null && element.ValueKind == JsonValueKind.String)) return null;
        if (element.ValueKind != JsonValueKind.String) Reject(key, $"The {Label(key)} field must be a string.");
        else if (value != null && value.EnumerateRunes().Count() > max)
            Reject(key, $"The {Label(key)} field must not be greater than {max} characters.");
        return value;
    }

    public Guid? Id(string key, bool required = false, bool nullable = false)
    {
        if (!Present(key, required, nullable)) return null;
        var element = Raw(key);
        if (element.ValueKind == JsonValueKind.String && Guid.TryParseExact(element.GetString()?.Trim(), "D", out var value)) return value;
        Reject(key, $"The {Label(key)} field must be a valid UUID.");
        return null;
    }

    public int? Integer(string key, int min, int max, bool required = false)
    {
        if (!Present(key, required, false)) return null;
        var element = Raw(key);
        var value = ValidationNumber(element);
        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
            Reject(key, $"The {Label(key)} field must be an integer.");
        else if (number < min || number > max)
            Reject(key, $"The {Label(key)} field must be between {min} and {max}.");
        else return number;
        return null;
    }

    public decimal? Decimal(string key, decimal min, decimal max, bool required = false, bool nullable = false, bool exclusiveMin = false)
    {
        if (!Present(key, required, nullable)) return null;
        var value = ValidationNumber(Raw(key));
        if (value is null || !Regex.IsMatch(value, @"^[+-]?(?:[0-9]+(?:\.[0-9]{0,2})?|\.[0-9]{1,2})$") ||
            !decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var number))
            Reject(key, $"The {Label(key)} field must have 0-2 decimal places.");
        else if (number < min || number > max || (exclusiveMin && number == min))
            Reject(key, $"The {Label(key)} field must be between {min} and {max}.");
        else return number;
        return null;
    }

    public bool? Boolean(string key)
    {
        if (!Present(key, false, false)) return null;
        var element = Raw(key);
        if (element.ValueKind == JsonValueKind.True || NumberText(element) == "1") return true;
        if (element.ValueKind == JsonValueKind.False || NumberText(element) == "0") return false;
        Reject(key, $"The {Label(key)} field must be true or false.");
        return null;
    }

    public DateTime? Date(string key, bool required = false, bool nullable = false, bool explicitOffset = false)
    {
        if (!Present(key, required, nullable)) return null;
        var element = Raw(key);
        var value = element.ValueKind == JsonValueKind.String ? element.GetString()?.Trim() : null;
        if (value != null && TryDate(value, out var date) && (!explicitOffset || Regex.IsMatch(value,
            @"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d+)?(?:Z|[+-]\d{2}:\d{2})$")))
            return date;
        Reject(key, $"The {Label(key)} field must be a valid date.");
        return null;
    }

    public JsonElement[] Array(string key, int min, int max)
    {
        if (!Present(key, false, false)) return [];
        var element = Raw(key);
        if (element.ValueKind != JsonValueKind.Array)
        {
            Reject(key, $"The {Label(key)} field must be an array.");
            return [];
        }
        if (element.GetArrayLength() < min || element.GetArrayLength() > max)
        {
            Reject(key, $"The {Label(key)} field must have between {min} and {max} items.");
            return [];
        }
        return element.EnumerateArray().ToArray();
    }

    public Guid[] IdArray(string key, int min, int max)
    {
        List<Guid> values = [];
        var array = Array(key, min, max);
        for (var i = 0; i < array.Length; i++)
        {
            var entry = array[i];
            if (entry.ValueKind != JsonValueKind.String || !Guid.TryParseExact(entry.GetString()?.Trim(), "D", out var value))
                Reject($"{key}.{i}", $"The {key}.{i} field must be a valid UUID.");
            else if (values.Contains(value)) Reject($"{key}.{i}", $"The {key}.{i} field has a duplicate value.");
            else values.Add(value);
        }
        return values.ToArray();
    }

    private bool Present(string key, bool required, bool nullable, bool emptyString = false)
    {
        var element = Raw(key);
        if (element.ValueKind == JsonValueKind.Undefined && !required) return false;
        if (element.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(element.GetString())) emptyString = true;
        if (element.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) && !emptyString) return true;
        if (required || !nullable) Reject(key, required ? $"The {Label(key)} field is required." : $"The {Label(key)} field is invalid.");
        return false;
    }

    public static bool TryDate(string value, out DateTime date)
    {
        var success = DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
            DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeUniversal, out var parsed);
        date = parsed.UtcDateTime;
        return success;
    }

    public static string Label(string key) => Regex.Replace(key.Replace('_', ' '), "(?<!^)[A-Z]", " $0").ToLowerInvariant();

    private static string? ValidationNumber(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number)
            ? number.ToString("G29", CultureInfo.InvariantCulture)
            : NumberText(value);

    private static string? NumberText(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Number => value.GetRawText(),
        JsonValueKind.String => value.GetString()?.Trim(),
        _ => null
    };
}
