using Lernumi.Api.Tools;
using Microsoft.EntityFrameworkCore;

namespace Lernumi.Api.Persistence;

public sealed partial class LernumiDbContext
{
    public DbSet<Tool> Tools => Set<Tool>();
    public DbSet<ToolVersion> ToolVersions => Set<ToolVersion>();
    public DbSet<AssignmentWorkSession> AssignmentWorkSessions => Set<AssignmentWorkSession>();
    public DbSet<ToolRuntimeSession> ToolRuntimeSessions => Set<ToolRuntimeSession>();
    public DbSet<EventBatch> EventBatches => Set<EventBatch>();

    static partial void ConfigureTools(ModelBuilder model)
    {
        model.Entity<Tool>(entity =>
        {
            entity.ToTable("tools");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).ValueGeneratedNever();
            entity.Property(row => row.Code).HasMaxLength(64);
            entity.Property(row => row.Name).HasMaxLength(200);
            entity.Property(row => row.CodeBaseLocation).HasMaxLength(2048);
            entity.Property(row => row.CreatedAt).HasPrecision(0);
            entity.Property(row => row.UpdatedAt).HasPrecision(0);
        });
        model.Entity<ToolVersion>(entity =>
        {
            entity.ToTable("tool_versions");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).ValueGeneratedNever();
            entity.Property(row => row.Version).HasMaxLength(100);
            entity.Property(row => row.EntryPath).HasMaxLength(512);
            entity.Property(row => row.Manifest).HasColumnType("jsonb");
            entity.Property(row => row.ArchiveKey).HasMaxLength(255);
            entity.Property(row => row.StoragePrefix).HasMaxLength(255);
            entity.Property(row => row.Sha256).HasMaxLength(64).IsFixedLength();
            entity.Property(row => row.CreatedAt).HasPrecision(0);
        });
        model.Entity<AssignmentWorkSession>(entity =>
        {
            entity.ToTable("assignment_work_sessions");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).ValueGeneratedNever();
            entity.Property(row => row.StartAt).HasPrecision(3);
            entity.Property(row => row.EndAt).HasPrecision(3);
            entity.Property(row => row.CreatedAt).HasPrecision(0);
            entity.Property(row => row.UpdatedAt).HasPrecision(0);
        });
        model.Entity<ToolRuntimeSession>(entity =>
        {
            entity.ToTable("tool_runtime_sessions");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).ValueGeneratedNever();
            entity.Property(row => row.LoginSessionId).HasMaxLength(255);
            entity.Property(row => row.Mode).HasMaxLength(20);
            entity.Property(row => row.Capabilities).HasColumnType("jsonb");
            entity.Property(row => row.ExpiresAt).HasPrecision(0);
            entity.Property(row => row.RevokedAt).HasPrecision(0);
            entity.Property(row => row.CreatedAt).HasPrecision(0);
            entity.Property(row => row.UpdatedAt).HasPrecision(0);
        });
        model.Entity<EventBatch>(entity =>
        {
            entity.ToTable("event_batches");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).ValueGeneratedNever();
            entity.Property(row => row.ClientAt).HasPrecision(3);
            entity.Property(row => row.ReceivedAt).HasPrecision(3);
            entity.Property(row => row.Events).HasColumnType("jsonb");
            entity.Property(row => row.PayloadHash).HasMaxLength(64).IsFixedLength();
            entity.Property(row => row.PreviousChainHash).HasMaxLength(64).IsFixedLength();
            entity.Property(row => row.ChainHash).HasMaxLength(64).IsFixedLength();
        });
    }
}
