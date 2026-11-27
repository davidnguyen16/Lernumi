using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.AspNetCore.WebUtilities;

namespace Lernumi.Api.Infrastructure;

public sealed class ApiException(int status, string message, object? errors = null, string? code = null) : Exception(message)
{
    public int Status { get; } = status;
    public object? Errors { get; } = errors;
    public string? Code { get; } = code;
}

public static class HttpApi
{
    public static IResult Data(object? value, int status = 200) => Json(new { data = value }, status);
    public static IResult Json(object? value, int status = 200) => Results.Json(value, statusCode: status);
    public static ApiException Error(int status, string message) => new(status, message);
    public static ApiException Missing() => Error(404, "Not Found");
    public static ApiException Invalid(string field, string message) => new(422, message, new Dictionary<string, string[]> { [field] = [message] });
    public static Guid Actor(HttpContext context) => Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out var id)
        ? id : throw Error(401, "Unauthenticated.");
    public static Guid Id(string value) => Guid.TryParse(value, out var id) ? id : throw Missing();

    public static string? Iso(object? value) => value switch
    {
        null => null,
        DateOnly day => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        DateTime date => date.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture),
        DateTimeOffset date => Iso(date.UtcDateTime),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture)
    };

    public static async Task<Input> Body(HttpRequest request)
    {
        if (request.HasFormContentType)
        {
            var form = await request.ReadFormAsync(request.HttpContext.RequestAborted);
            var values = form.ToDictionary(pair => pair.Key, pair => pair.Value.Count > 1
                ? (object?)pair.Value.ToArray() : pair.Value.ToString());
            return new Input(JsonSerializer.SerializeToElement(values));
        }
        if (request.ContentLength == 0 || !request.HasJsonContentType())
            return new Input(default);

        try
        {
            using var json = await JsonDocument.ParseAsync(request.Body, cancellationToken: request.HttpContext.RequestAborted);
            return new Input(json.RootElement.Clone());
        }
        catch (JsonException)
        {
            throw Error(400, "Invalid JSON body.");
        }
    }

    public static IResult Page<T>(IEnumerable<T> items, int page, int perPage, int? total = null)
    {
        var rows = items as T[] ?? items.ToArray();
        return new PageResult<T>(total is null ? rows.Skip((int)Math.Min(int.MaxValue, ((long)page - 1) * perPage)).Take(perPage).ToArray() : rows,
            page, perPage, total ?? rows.Length);
    }

    private sealed class PageResult<T>(T[] data, int page, int perPage, int total) : IResult
    {
        public Task ExecuteAsync(HttpContext context)
        {
            var request = context.Request;
            var path = request.GetEncodedUrl().Split('?', 2)[0];
            var last = Math.Max(1, (int)Math.Ceiling(total / (double)perPage));
            string PageUrl(int index)
            {
                var query = request.Query.Where(pair => !pair.Key.Equals("page", StringComparison.OrdinalIgnoreCase))
                    .Select(pair => new KeyValuePair<string, string?>(pair.Key, pair.Value.ToString())).ToList();
                query.Add(new("page", index.ToString(CultureInfo.InvariantCulture)));
                return QueryHelpers.AddQueryString(path, query);
            }

            var prior = page > 1 ? PageUrl(page - 1) : null;
            var next = page < last ? PageUrl(page + 1) : null;
            var links = new List<object> { new { url = prior, label = "&laquo; Previous", page = page > 1 ? page - 1 : (int?)null, active = false } };
            var previous = 0;
            foreach (var index in Enumerable.Range(1, last).Where(index => last <= 14 || index <= 2 || index >= last - 1 || Math.Abs((long)index - page) <= 3))
            {
                if (index > previous + 1)
                    links.Add(new { url = (string?)null, label = "...", active = false });
                links.Add(new { url = PageUrl(index), label = index.ToString(CultureInfo.InvariantCulture), page = index, active = index == page });
                previous = index;
            }
            links.Add(new { url = next, label = "Next &raquo;", page = page < last ? page + 1 : (int?)null, active = false });
            var offset = (long)(page - 1) * perPage;
            return Json(new
            {
                data,
                links = new { first = PageUrl(1), last = PageUrl(last), prev = prior, next },
                meta = new { current_page = page, from = data.Length == 0 ? null : (long?)(offset + 1), last_page = last, links,
                    path, per_page = perPage, to = data.Length == 0 ? null : (long?)(offset + data.Length), total }
            }).ExecuteAsync(context);
        }
    }
}

public sealed class Input(JsonElement value)
{
    public bool Has(string key) => Raw(key).ValueKind != JsonValueKind.Undefined;
    public JsonElement Raw(string key) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var item) ? item : default;
    public string? String(string key)
    {
        var item = Raw(key);
        if (item.ValueKind != JsonValueKind.String)
            return null;
        var text = item.GetString()!;
        if (key is not ("content" or "currentPassword" or "passwordConfirmation" or "password" or "password_confirmation" or "current_password"))
            text = text.Trim();
        return text.Length == 0 ? null : text;
    }
    public Guid? Id(string key) => Guid.TryParse(String(key), out var id) ? id : null;
    public int? Int(string key) => int.TryParse(Text(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) ? result : null;
    public decimal? Decimal(string key) => decimal.TryParse(Text(key), NumberStyles.Float, CultureInfo.InvariantCulture, out var result) ? result : null;
    public bool? Bool(string key) => Raw(key).ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => Text(key) switch { "1" => true, "0" => false, _ => null }
    };
    public string[] Strings(string key) => Raw(key) is { ValueKind: JsonValueKind.Array } array
        ? array.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!.Trim()).ToArray() : [];
    public Guid[] Ids(string key) => Strings(key).Select(value => Guid.TryParse(value, out var id) ? id : Guid.Empty).ToArray();
    public string RequireString(string key, int max)
    {
        var text = String(key);
        if (text is null) throw HttpApi.Invalid(key, $"The {key} field is required.");
        if (text.EnumerateRunes().Count() > max) throw HttpApi.Invalid(key, $"The {key} field must not be greater than {max} characters.");
        return text;
    }
    public Guid RequireId(string key) => Id(key) ?? throw HttpApi.Invalid(key, $"The {key} field must be a valid UUID.");

    private string? Text(string key) => Raw(key) is { ValueKind: JsonValueKind.Number } number ? number.GetRawText() : String(key);
}
