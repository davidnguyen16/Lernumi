using Lernumi.Api.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Lernumi.Api.Persistence;

internal static class Schema
{
    private const string MigrationPrefix = "Lernumi.Api.Persistence.Migrations.";

    public static Task Migrate(Db db) => db.Transaction(async () =>
    {
        await db.Execute("SELECT pg_advisory_xact_lock(2672814605194510)");
        await db.Execute("""
            CREATE TABLE IF NOT EXISTS migrations (
                id serial PRIMARY KEY,
                migration varchar(255) NOT NULL,
                batch integer NOT NULL
            )
            """);
        var history = db.Context.SchemaMigrations;
        var applied = (await history.Select(row => row.Name).ToListAsync()).ToHashSet();
        var batch = (await history.MaxAsync(row => (int?)row.Batch) ?? 0) + 1;
        var assembly = typeof(Schema).Assembly;
        foreach (var script in assembly.GetManifestResourceNames().Where(name => name.StartsWith(MigrationPrefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        {
            var name = script[MigrationPrefix.Length..^4];
            if (applied.Contains(name)) continue;
            using var reader = new StreamReader(assembly.GetManifestResourceStream(script)!);
            await db.Execute(await reader.ReadToEndAsync());
            await db.Add(new SchemaMigration { Name = name, Batch = batch });
            Console.WriteLine($"Applied {name}");
        }
    });
}
