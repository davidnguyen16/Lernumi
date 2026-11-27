using Lernumi.Api.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Lernumi.Api.Persistence;

public sealed partial class LernumiDbContext
{
    public DbSet<Workspace> Workspaces => Set<Workspace>();
    public DbSet<PersonalWorkspace> PersonalWorkspaces => Set<PersonalWorkspace>();
    public DbSet<AssignmentWorkspace> AssignmentWorkspaces => Set<AssignmentWorkspace>();
    public DbSet<Document> Documents => Set<Document>();

    static partial void ConfigureWorkspaces(ModelBuilder model)
    {
        model.Entity<Workspace>(entity =>
        {
            entity.ToTable("workspaces");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).ValueGeneratedNever();
            entity.Property(row => row.Name).HasMaxLength(120);
            entity.Property(row => row.LastOpenedAt).HasPrecision(0);
            entity.Property(row => row.CreatedAt).HasPrecision(0);
            entity.Property(row => row.UpdatedAt).HasPrecision(0);
        });
        model.Entity<PersonalWorkspace>(entity =>
        {
            entity.ToTable("personal_workspaces");
            entity.HasKey(row => row.WorkspaceId);
            entity.Property(row => row.WorkspaceId).ValueGeneratedNever();
        });
        model.Entity<AssignmentWorkspace>(entity =>
        {
            entity.ToTable("assignment_workspaces");
            entity.HasKey(row => row.WorkspaceId);
            entity.Property(row => row.WorkspaceId).ValueGeneratedNever();
        });
        model.Entity<Document>(entity =>
        {
            entity.ToTable("documents");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).ValueGeneratedNever();
            entity.Property(row => row.Name).HasMaxLength(255);
            entity.Property(row => row.EntryKind).HasMaxLength(10);
            entity.Property(row => row.ContentHash).HasMaxLength(64).IsFixedLength();
            entity.Property(row => row.ContentKey).HasMaxLength(255);
            entity.Property(row => row.MimeType).HasMaxLength(150);
            entity.Property(row => row.CreatedAt).HasPrecision(0);
            entity.Property(row => row.UpdatedAt).HasPrecision(0);
        });
    }
}
