using System.Net;
using System.Text;
using Lernumi.Api.Access;
using Lernumi.Api.Persistence;
using Lernumi.Api.Workspaces;

namespace Lernumi.Api.Infrastructure;

internal static class CommandLine
{
    public static async Task<int> Run(WebApplication app, string[] args)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        try
        {
            switch (args[0])
            {
                case "migrate":
                    await Schema.Migrate(services.GetRequiredService<Db>());
                    if (args.Contains("--seed")) await services.GetRequiredService<DemoSeeder>().Seed();
                    break;
                case "create-admin":
                    var email = args.Skip(1).FirstOrDefault(argument => !argument.StartsWith("--", StringComparison.Ordinal));
                    var name = args.FirstOrDefault(argument => argument.StartsWith("--name=", StringComparison.Ordinal))?[7..] ?? "Administrator";
                    if (string.IsNullOrWhiteSpace(email))
                    {
                        Console.Error.Write("Administrator email: ");
                        email = Console.ReadLine() ?? "";
                    }
                    await services.GetRequiredService<PlatformAccounts>().CreateAdmin(email, name, ReadPassword());
                    Console.WriteLine("Administrator created or updated.");
                    break;
                case "e2e-fixture":
                    if (args.Length != 3 || args[1] is not ("create" or "cleanup") || !Guid.TryParseExact(args[2], "D", out var runId))
                        throw new InvalidOperationException("Usage: e2e-fixture create|cleanup <run-uuid>");
                    RequireLocalDatabase(app.Configuration);
                    var fixture = new E2eFixture(services.GetRequiredService<Db>(), services.GetRequiredService<AccessService>(), services.GetRequiredService<LocalStorage>());
                    var result = args[1] == "create" ? await fixture.Create(runId) : await fixture.Cleanup(runId);
                    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(result));
                    break;
                case "smoke":
                    RequireLocalDatabase(app.Configuration);
                    await new SmokeTest(app.Configuration, services.GetRequiredService<Db>(), services.GetRequiredService<LocalStorage>()).Run();
                    break;
            }
            return 0;
        }
        catch (ApiException error)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
        catch (Exception error)
        {
            app.Logger.LogError(error, "Command {Command} failed", args[0]);
            return 1;
        }
    }

    private static string ReadPassword()
    {
        Console.Error.Write("New password (at least 12 characters, letters and numbers): ");
        if (Console.IsInputRedirected)
            return Console.ReadLine() ?? "";

        var password = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter) break;
            if (key.Key == ConsoleKey.Backspace && password.Length > 0) password.Length--;
            else if (!char.IsControl(key.KeyChar)) password.Append(key.KeyChar);
        }
        Console.Error.WriteLine();
        return password.ToString();
    }

    private static void RequireLocalDatabase(IConfiguration config)
    {
        var database = Configuration.Database(config);
        if (!Configuration.IsDemo(config) || database.Database is not ("lernumi" or "lernumi_testing") || database.Host is not ("postgres" or "localhost" or "127.0.0.1" or "::1"))
            throw new InvalidOperationException("This command requires a local or testing Lernumi PostgreSQL database.");
        LocalOrigin(config["APP_URL"] ?? "http://localhost:8000");
    }

    public static Uri LocalOrigin(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var origin) || !origin.IsLoopback || origin.Scheme is not ("http" or "https")
            || origin.UserInfo.Length != 0 || origin.PathAndQuery != "/" || origin.Fragment.Length != 0
            || !Dns.GetHostAddresses(origin.DnsSafeHost).All(IPAddress.IsLoopback))
            throw new InvalidOperationException("The test origin must be a loopback HTTP origin.");
        return origin;
    }
}
