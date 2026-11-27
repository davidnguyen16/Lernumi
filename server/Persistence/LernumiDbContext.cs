using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Lernumi.Api.Persistence;

public sealed partial class LernumiDbContext(DbContextOptions<LernumiDbContext> options) : DbContext(options)
{
    internal DbSet<SchemaMigration> SchemaMigrations => Set<SchemaMigration>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        ConfigureAccess(model);
        ConfigureAcademic(model);
        ConfigureLearning(model);
        ConfigureWorkspaces(model);
        ConfigureTools(model);

        model.Entity<SchemaMigration>(migration =>
        {
            migration.ToTable("migrations");
            migration.HasKey(row => row.Id);
            migration.Property(row => row.Id).UseSerialColumn();
            migration.Property(row => row.Name).HasColumnName("migration").HasMaxLength(255);
        });

        foreach (var property in model.Model.GetEntityTypes().SelectMany(entity => entity.GetProperties()))
        {
            if (property.FindAnnotation(RelationalAnnotationNames.ColumnName) is null)
                property.SetColumnName(JsonNamingPolicy.SnakeCaseLower.ConvertName(property.Name));
        }
    }

    static partial void ConfigureAccess(ModelBuilder model);
    static partial void ConfigureAcademic(ModelBuilder model);
    static partial void ConfigureLearning(ModelBuilder model);
    static partial void ConfigureWorkspaces(ModelBuilder model);
    static partial void ConfigureTools(ModelBuilder model);
}

internal sealed class SchemaMigration
{
    public int Id { get; set; }
    public required string Name { get; init; }
    public int Batch { get; init; }
}
