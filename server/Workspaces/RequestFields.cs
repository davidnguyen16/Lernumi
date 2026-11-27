using System.Text;
using System.Text.Json;
using Lernumi.Api.Infrastructure;

namespace Lernumi.Api.Workspaces;

internal sealed class RequestFields(Input? json, IFormCollection? form)
{
    public static async Task<RequestFields> Read(HttpRequest request) => request.HasFormContentType
        ? new(null, await request.ReadFormAsync())
        : new(await HttpApi.Body(request), null);

    public IFormFile? File(string key)
    {
        if (Has(key)) throw HttpApi.Invalid(key, $"The {key} field must be a file.");
        return form?.Files.GetFile(key);
    }

    public bool Has(string key) => form?.ContainsKey(key) ?? json!.Has(key);

    public string? String(string key, int maxLength = int.MaxValue, bool required = false, bool trim = true)
    {
        string? value = null;
        if (Has(key))
        {
            if (form is not null) value = form[key].ToString();
            else
            {
                var field = json!.Raw(key);
                if (field.ValueKind is not JsonValueKind.String and not JsonValueKind.Null)
                    throw HttpApi.Invalid(key, $"The {key} field must be a string.");
                value = field.ValueKind == JsonValueKind.String ? field.GetString() : null;
            }
        }
        if (trim) value = value?.Trim();
        if (string.IsNullOrEmpty(value)) value = null;
        if (required && value is null) throw HttpApi.Invalid(key, $"The {key} field is required.");
        if (value is not null && value.EnumerateRunes().Count() > maxLength)
            throw HttpApi.Invalid(key, $"The {key} field must not be greater than {maxLength} characters.");
        return value;
    }

    public Guid? Id(string key, bool required = false)
    {
        var value = String(key, required: required);
        if (value is null) return null;
        if (!Guid.TryParseExact(value, "D", out var id)) throw HttpApi.Invalid(key, $"The {key} field must be a valid UUID.");
        return id;
    }

    public bool Boolean(string key, bool defaultValue = false)
    {
        if (!Has(key)) return defaultValue;
        var value = form is not null ? form[key].ToString() : json!.Raw(key).GetRawText();
        return value.Trim('"') switch
        {
            "1" => true,
            "0" => false,
            "true" when form is null && json!.Raw(key).ValueKind == JsonValueKind.True => true,
            "false" when form is null && json!.Raw(key).ValueKind == JsonValueKind.False => false,
            _ => throw HttpApi.Invalid(key, $"The {key} field must be true or false.")
        };
    }

    public static string? Text(HttpRequest request, string key, int maxLength)
    {
        var value = request.Query[key].ToString().Trim();
        if (value.EnumerateRunes().Count() > maxLength)
            throw HttpApi.Invalid(key, $"The {key} field must not be greater than {maxLength} characters.");
        return value.Length == 0 ? null : value;
    }

    public static int Int(HttpRequest request, string key, int defaultValue, int minimum, int maximum)
    {
        if (!request.Query.ContainsKey(key)) return defaultValue;
        if (!int.TryParse(request.Query[key], out var value) || value < minimum || value > maximum)
            throw HttpApi.Invalid(key, $"The {key} field must be an integer between {minimum} and {maximum}.");
        return value;
    }

    public static Guid? QueryId(HttpRequest request, string key, bool nullable = false)
    {
        if (!request.Query.ContainsKey(key)) return null;
        var value = request.Query[key].ToString().Trim();
        if (nullable && value.Length == 0) return null;
        if (!Guid.TryParseExact(value, "D", out var id)) throw HttpApi.Invalid(key, $"The {key} field must be a valid UUID.");
        return id;
    }
}
