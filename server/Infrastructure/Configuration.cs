using Npgsql;

namespace Lernumi.Api.Infrastructure;

internal static class Configuration
{
    public static void LoadLocalFile(WebApplicationBuilder builder)
    {
        var path = Path.Combine(builder.Environment.ContentRootPath, ".env");
        if (!File.Exists(path)) return;

        var variables = new Dictionary<string, string?>();
        foreach (var line in File.ReadLines(path))
        {
            var pair = line.Trim().Split('=', 2);
            if (pair.Length != 2 || pair[0].StartsWith('#')) continue;
            var key = pair[0].Trim();
            var value = pair[1].Trim();
            if (value.Length >= 2 && value[0] is '"' or '\'' && value[^1] == value[0])
                value = value[1..^1];
            else if (value.IndexOf(" #", StringComparison.Ordinal) is var comment && comment >= 0)
                value = value[..comment].TrimEnd();
            foreach (var (variable, replacement) in variables)
                value = value.Replace("${" + variable + "}", replacement, StringComparison.Ordinal);
            variables[key] = value;
        }
        builder.Configuration.Sources.Insert(0, new Microsoft.Extensions.Configuration.Memory.MemoryConfigurationSource { InitialData = variables });
    }

    public static NpgsqlConnectionStringBuilder Database(IConfiguration config)
    {
        if (config.GetConnectionString("Default") is { Length: > 0 } connectionString)
            return new NpgsqlConnectionStringBuilder(connectionString);

        return new NpgsqlConnectionStringBuilder
        {
            Host = config["DB_HOST"] ?? "127.0.0.1",
            Port = config.GetValue("DB_PORT", 5433),
            Database = config["DB_DATABASE"] ?? "lernumi",
            Username = config["DB_USERNAME"] ?? "lernumi",
            Password = config["DB_PASSWORD"] ?? "lernumi_dev",
            MaxPoolSize = config.GetValue("DB_MAX_POOL_SIZE", 10),
            Timezone = "UTC"
        };
    }

    public static bool IsDemo(IConfiguration config) => config["APP_ENV"] is "local" or "testing";
}
