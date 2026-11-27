using Lernumi.Api.Academic;
using Lernumi.Api.Access;
using Lernumi.Api.Infrastructure;
using Lernumi.Api.Learning;
using Lernumi.Api.Media;
using Lernumi.Api.Persistence;
using Lernumi.Api.Tools;
using Lernumi.Api.Workspaces;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using System.Net;
using System.Text.Json;

var builder = WebApplication.CreateBuilder(args);
Configuration.LoadLocalFile(builder);
if (string.IsNullOrEmpty(builder.Configuration["urls"]))
    builder.WebHost.UseUrls("http://localhost:8000");

builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 32 * 1024 * 1024);
builder.Services.Configure<FormOptions>(options => options.MultipartBodyLengthLimit = 32 * 1024 * 1024);
builder.Services.AddDbContext<LernumiDbContext>(options => options
    .UseNpgsql(Configuration.Database(builder.Configuration).ConnectionString)
    .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking));
builder.Logging.AddFilter("Microsoft.EntityFrameworkCore.Database.Command", LogLevel.Warning);
builder.Services.AddScoped<Db>();
builder.Services.AddScoped<DemoSeeder>();
builder.Services.AddPlatformAccess();
builder.Services.AddWorkspaceTools();
var origins = (builder.Configuration["CORS_ALLOWED_ORIGINS"] ?? builder.Configuration["FRONTEND_URL"] ?? "http://localhost:3001,http://localhost:3000")
    .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
builder.Services.AddCors(options => options.AddDefaultPolicy(policy => policy.WithOrigins(origins).AllowAnyMethod().AllowAnyHeader()
    .WithExposedHeaders("ETag", "Location", "Content-Disposition").AllowCredentials()));

var app = builder.Build();

var forwarded = new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto };
foreach (var proxy in (app.Configuration["TRUSTED_PROXIES"] ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
{
    if (proxy.Contains('/')) forwarded.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(proxy));
    else forwarded.KnownProxies.Add(IPAddress.Parse(proxy));
}
app.UseForwardedHeaders(forwarded);

app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/api"))
    {
        context.Response.OnStarting(() =>
        {
            context.Response.Headers.TryAdd("Cache-Control", "no-store, private");
            context.Response.Headers.TryAdd("X-Content-Type-Options", "nosniff");
            return Task.CompletedTask;
        });
    }
    try
    {
        await next(context);
        if (context.Request.Path.StartsWithSegments("/api") && context.Response.StatusCode is 404 or 405 && !context.Response.HasStarted)
            await WriteApiError(context, HttpApi.Error(context.Response.StatusCode, context.Response.StatusCode == 404 ? "Not Found" : "Method Not Allowed"));
    }
    catch (Exception error) when (!context.Response.HasStarted && !context.RequestAborted.IsCancellationRequested)
    {
        if (error is ToolApiException toolError)
        {
            await toolError.WriteAsync(context);
            return;
        }

        var cause = error is DbUpdateException { InnerException: PostgresException postgres } ? postgres : error;
        var failure = cause switch
        {
            ApiException apiError => apiError,
            BadHttpRequestException invalid => HttpApi.Error(invalid.StatusCode, invalid.Message),
            PostgresException { SqlState: PostgresErrorCodes.ForeignKeyViolation } => new ApiException(409, "This resource is still referenced by other records.", code: "RESOURCE_IN_USE"),
            PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } => new ApiException(409, "The operation conflicts with an existing resource or database rule.", code: "RESOURCE_CONFLICT"),
            PostgresException { SqlState: PostgresErrorCodes.CheckViolation } => new ApiException(422, "The operation conflicts with an existing resource or database rule.", code: "RESOURCE_CONFLICT"),
            _ => HttpApi.Error(500, "Server Error")
        };
        if (failure.Status >= 500)
            app.Logger.LogError(error, "Request failed for {Method} {Path}", context.Request.Method, context.Request.Path);
        await WriteApiError(context, failure);
    }
});

// Laravel exposes HEAD wherever a GET route is registered.
app.Use(async (context, next) =>
{
    if (!HttpMethods.IsHead(context.Request.Method))
    {
        await next(context);
        return;
    }
    var body = context.Response.Body;
    try
    {
        context.Request.Method = HttpMethods.Get;
        context.Response.Body = Stream.Null;
        await next(context);
    }
    finally
    {
        context.Request.Method = HttpMethods.Head;
        context.Response.Body = body;
    }
});

app.UseToolOriginBoundary();
app.UseRouting();
app.UseWhen(context => context.Request.Path.StartsWithSegments("/api") || context.Request.Path.StartsWithSegments("/sanctum/csrf-cookie")
    || context.Request.Path == "/up", branch => branch.UseCors());
app.UsePlatformAccess();

app.MapGet("/up", () => Results.Content("<!doctype html><html lang=\"en\"><title>Lernumi</title><body>Application up</body></html>", "text/html"));
app.MapGet("/api/v1/health", async (LernumiDbContext db) =>
{
    try
    {
        await db.SchemaMigrations.LongCountAsync();
        return HttpApi.Json(new { status = "ok", database = "ok" });
    }
    catch (Exception error)
    {
        app.Logger.LogWarning(error, "Database readiness check failed");
        return HttpApi.Json(new { status = "unavailable" }, 503);
    }
});

app.MapAccessApi();
app.MapAcademicApi();
app.MapLearningApi();
app.MapWorkspaceApi();
app.MapToolApi();
app.MapMediaApi();

if (args.FirstOrDefault() == "routes")
{
    var routes = ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints).OfType<RouteEndpoint>()
        .SelectMany(endpoint => endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Select(method => new { method, uri = endpoint.RoutePattern.RawText }) ?? [])
        .OrderBy(route => route.uri).ThenBy(route => route.method);
    Console.WriteLine(JsonSerializer.Serialize(routes));
    return 0;
}

if (args.FirstOrDefault() is "migrate" or "create-admin" or "smoke" or "e2e-fixture")
    return await CommandLine.Run(app, args);

await app.RunAsync();
return 0;

static async Task WriteApiError(HttpContext context, ApiException failure)
{
    context.Response.StatusCode = failure.Status;
    if (HttpMethods.IsHead(context.Request.Method)) return;
    if (context.Request.Path.StartsWithSegments("/api/tool/v1"))
    {
        var code = failure.Code ?? failure.Status switch
        {
            401 => "UNAUTHENTICATED", 403 => "FORBIDDEN", 404 => "NOT_FOUND", 422 => "VALIDATION_ERROR", _ => "INTERNAL_ERROR"
        };
        var payload = new Dictionary<string, object?> { ["code"] = code, ["message"] = failure.Status >= 500 ? "The tool request could not be completed." : failure.Message };
        if (failure.Errors is not null) payload["fields"] = failure.Errors;
        context.Response.Headers.CacheControl = "no-store";
        await context.Response.WriteAsJsonAsync(new { error = payload });
        return;
    }

    var body = new Dictionary<string, object?> { ["message"] = failure.Message };
    if (failure.Errors is not null) body["errors"] = failure.Errors;
    if (failure.Code is not null) body["error"] = new { code = failure.Code };
    await context.Response.WriteAsJsonAsync(body);
}
