namespace Lernumi.Api.Tools;

public sealed class ToolApiException(string code, string message, int status = 409, object? details = null) : Exception(message)
{
    public int Status { get; } = status;

    public Task WriteAsync(HttpContext context)
    {
        context.Response.StatusCode = Status;
        context.Response.Headers.CacheControl = "no-store";
        if (HttpMethods.IsHead(context.Request.Method)) return Task.CompletedTask;
        object error = details is null ? new { code, message = Message } : new { code, message = Message, details };
        return context.Response.WriteAsJsonAsync(new { error });
    }
}
