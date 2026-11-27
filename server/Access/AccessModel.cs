using Lernumi.Api.Academic;
using Lernumi.Api.Access;
using Microsoft.EntityFrameworkCore;

namespace Lernumi.Api.Persistence;

public sealed partial class LernumiDbContext
{
    public DbSet<UserAccount> Users => Set<UserAccount>();
    public DbSet<UserSession> Sessions => Set<UserSession>();
    public DbSet<PasswordResetToken> PasswordResetTokens => Set<PasswordResetToken>();
    public DbSet<PersonalAccessToken> PersonalAccessTokens => Set<PersonalAccessToken>();
    public DbSet<Permission> Permissions => Set<Permission>();
    public DbSet<AccessRole> Roles => Set<AccessRole>();
    public DbSet<RolePermission> RolePermissions => Set<RolePermission>();
    public DbSet<RoleInclusion> RoleInclusions => Set<RoleInclusion>();
    public DbSet<RoleRequestVisibility> RoleRequestVisibilities => Set<RoleRequestVisibility>();
    public DbSet<RoleAssignment> RoleAssignments => Set<RoleAssignment>();
    public DbSet<ScopeAssignmentCode> ScopeAssignmentCodes => Set<ScopeAssignmentCode>();
    public DbSet<ScopeAssignment> ScopeAssignments => Set<ScopeAssignment>();
    public DbSet<RoleRequest> RoleRequests => Set<RoleRequest>();
    public DbSet<ScopeAssignmentRequest> ScopeAssignmentRequests => Set<ScopeAssignmentRequest>();
    public DbSet<AccessAuditLog> AccessAuditLogs => Set<AccessAuditLog>();

    static partial void ConfigureAccess(ModelBuilder model)
    {
        var user = model.Entity<UserAccount>();
        user.ToTable("users").HasKey(x => x.Id);
        user.Property(x => x.Id).ValueGeneratedNever();
        user.Property(x => x.Name).HasMaxLength(200);
        user.Property(x => x.FirstName).HasMaxLength(100);
        user.Property(x => x.LastName).HasMaxLength(100);
        user.Property(x => x.Email).HasMaxLength(254);
        user.Property(x => x.Password).HasMaxLength(255);
        user.Property(x => x.AvatarKey).HasMaxLength(255);
        user.Property(x => x.RememberToken).HasMaxLength(100);
        user.HasIndex(x => x.Email).IsUnique().HasDatabaseName("users_email_unique");

        var session = model.Entity<UserSession>();
        session.ToTable("sessions").HasKey(x => x.Id);
        session.Property(x => x.Id).HasMaxLength(255).ValueGeneratedNever();
        session.Property(x => x.IpAddress).HasMaxLength(45);
        session.HasOne<UserAccount>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        session.HasIndex(x => x.LastActivity).HasDatabaseName("sessions_last_activity_index");

        var reset = model.Entity<PasswordResetToken>();
        reset.ToTable("password_reset_tokens").HasKey(x => x.Email);
        reset.Property(x => x.Email).HasMaxLength(255).ValueGeneratedNever();
        reset.Property(x => x.Token).HasMaxLength(255);

        var token = model.Entity<PersonalAccessToken>();
        token.ToTable("personal_access_tokens").HasKey(x => x.Id);
        token.Property(x => x.Id).UseSerialColumn();
        token.Property(x => x.TokenableType).HasMaxLength(255);
        token.Property(x => x.Name).HasMaxLength(255);
        token.Property(x => x.Token).HasMaxLength(64);
        token.HasIndex(x => x.Token).IsUnique().HasDatabaseName("personal_access_tokens_token_unique");
        token.HasIndex(x => x.ExpiresAt).HasDatabaseName("personal_access_tokens_expires_at_index");
        token.HasIndex(x => new { x.TokenableType, x.TokenableId }).HasDatabaseName("personal_access_tokens_tokenable_type_tokenable_id_index");

        var permission = model.Entity<Permission>();
        permission.ToTable("permissions").HasKey(x => x.Code);
        permission.Property(x => x.Code).HasMaxLength(100).ValueGeneratedNever();
        permission.Property(x => x.Description).HasMaxLength(255);

        var role = model.Entity<AccessRole>();
        role.ToTable("roles").HasKey(x => x.Id);
        role.Property(x => x.Id).ValueGeneratedNever();
        role.Property(x => x.RoleCode).HasMaxLength(100);
        role.Property(x => x.RoleName).HasMaxLength(200);
        role.Property(x => x.ScopeType).HasMaxLength(20);
        role.Property(x => x.RequestMode).HasMaxLength(20);
        role.Property(x => x.AutoGrantEmailRegex).HasMaxLength(500);
        role.HasOne<Institution>().WithMany().HasForeignKey(x => x.InstitutionId).OnDelete(DeleteBehavior.Restrict);
        role.HasIndex(x => new { x.InstitutionId, x.RoleCode }).IsUnique().HasDatabaseName("roles_institution_id_role_code_unique");

        var rolePermission = model.Entity<RolePermission>();
        rolePermission.ToTable("role_permissions").HasKey(x => new { x.RoleId, x.PermissionCode });
        rolePermission.Property(x => x.PermissionCode).HasMaxLength(100);
        rolePermission.HasOne<AccessRole>().WithMany().HasForeignKey(x => x.RoleId).OnDelete(DeleteBehavior.Cascade);
        rolePermission.HasOne<Permission>().WithMany().HasForeignKey(x => x.PermissionCode).OnDelete(DeleteBehavior.Restrict);

        var inclusion = model.Entity<RoleInclusion>();
        inclusion.ToTable("role_inclusions").HasKey(x => new { x.IncludingRoleId, x.IncludedRoleId });
        inclusion.HasOne<AccessRole>().WithMany().HasForeignKey(x => x.IncludingRoleId).OnDelete(DeleteBehavior.Cascade);
        inclusion.HasOne<AccessRole>().WithMany().HasForeignKey(x => x.IncludedRoleId).OnDelete(DeleteBehavior.Restrict);

        var visibility = model.Entity<RoleRequestVisibility>();
        visibility.ToTable("role_request_visibilities").HasKey(x => new { x.RequestableRoleId, x.RequiredRoleId });
        visibility.HasOne<AccessRole>().WithMany().HasForeignKey(x => x.RequestableRoleId).OnDelete(DeleteBehavior.Cascade);
        visibility.HasOne<AccessRole>().WithMany().HasForeignKey(x => x.RequiredRoleId).OnDelete(DeleteBehavior.Restrict);

        var assignment = model.Entity<RoleAssignment>();
        assignment.ToTable("role_assignments").HasKey(x => x.Id);
        assignment.Property(x => x.Id).ValueGeneratedNever();
        assignment.HasOne<UserAccount>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
        assignment.HasOne<UserAccount>().WithMany().HasForeignKey(x => x.GrantedById).OnDelete(DeleteBehavior.Restrict);
        assignment.HasOne<UserAccount>().WithMany().HasForeignKey(x => x.RevokedById).OnDelete(DeleteBehavior.Restrict);
        assignment.HasOne<AccessRole>().WithMany().HasForeignKey(x => x.RoleId).OnDelete(DeleteBehavior.Restrict);
        assignment.HasIndex(x => new { x.UserId, x.RoleId }).IsUnique().HasFilter("revoked_at IS NULL").HasDatabaseName("role_assignments_active_unique");

        var code = model.Entity<ScopeAssignmentCode>();
        code.ToTable("scope_assignment_codes").HasKey(x => x.Id);
        code.Property(x => x.Id).ValueGeneratedNever();
        code.Property(x => x.CodeHash).HasMaxLength(64);
        code.HasOne<Offering>().WithMany().HasForeignKey(x => x.OfferingId).OnDelete(DeleteBehavior.Restrict);
        code.HasOne<UserAccount>().WithMany().HasForeignKey(x => x.CreatedById).OnDelete(DeleteBehavior.Restrict);
        code.HasOne<UserAccount>().WithMany().HasForeignKey(x => x.RevokedById).OnDelete(DeleteBehavior.Restrict);
        code.HasIndex(x => x.CodeHash).IsUnique().HasDatabaseName("scope_assignment_codes_code_hash_unique");

        var scope = model.Entity<ScopeAssignment>();
        scope.ToTable("scope_assignments").HasKey(x => x.Id);
        scope.Property(x => x.Id).ValueGeneratedNever();
        scope.HasOne<Offering>().WithMany().HasForeignKey(x => x.OfferingId).OnDelete(DeleteBehavior.Restrict);
        scope.HasOne<RoleAssignment>().WithMany().HasForeignKey(x => x.RoleAssignmentId).OnDelete(DeleteBehavior.Restrict);
        scope.HasOne<ScopeAssignmentCode>().WithMany().HasForeignKey(x => x.ScopeAssignmentCodeId).OnDelete(DeleteBehavior.Restrict);
        scope.HasOne<UserAccount>().WithMany().HasForeignKey(x => x.GrantedById).OnDelete(DeleteBehavior.Restrict);
        scope.HasOne<UserAccount>().WithMany().HasForeignKey(x => x.RevokedById).OnDelete(DeleteBehavior.Restrict);
        scope.HasIndex(x => x.ScopeAssignmentCodeId).IsUnique().HasDatabaseName("scope_assignments_scope_assignment_code_id_unique");
        scope.HasIndex(x => new { x.RoleAssignmentId, x.OfferingId }).IsUnique().HasFilter("revoked_at IS NULL").HasDatabaseName("scope_assignments_active_unique");

        var roleRequest = model.Entity<RoleRequest>();
        roleRequest.ToTable("role_requests").HasKey(x => x.Id);
        roleRequest.Property(x => x.Id).ValueGeneratedNever();
        roleRequest.Property(x => x.Status).HasMaxLength(20);
        roleRequest.HasOne<Institution>().WithMany().HasForeignKey(x => x.InstitutionId).OnDelete(DeleteBehavior.Restrict);
        roleRequest.HasOne<UserAccount>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
        roleRequest.HasOne<UserAccount>().WithMany().HasForeignKey(x => x.ProcessedById).OnDelete(DeleteBehavior.SetNull);
        roleRequest.HasOne<AccessRole>().WithMany().HasForeignKey(x => x.RoleId).OnDelete(DeleteBehavior.Restrict);
        roleRequest.HasOne<RoleAssignment>().WithMany().HasForeignKey(x => x.ApprovedAssignmentId).OnDelete(DeleteBehavior.Restrict);
        roleRequest.HasIndex(x => x.ApprovedAssignmentId).IsUnique().HasDatabaseName("role_requests_approved_assignment_id_unique");
        roleRequest.HasIndex(x => new { x.UserId, x.RoleId }).IsUnique().HasFilter("status = 'PENDING'").HasDatabaseName("role_requests_pending_unique");

        var scopeRequest = model.Entity<ScopeAssignmentRequest>();
        scopeRequest.ToTable("scope_assignment_requests").HasKey(x => x.Id);
        scopeRequest.Property(x => x.Id).ValueGeneratedNever();
        scopeRequest.Property(x => x.Status).HasMaxLength(20);
        scopeRequest.HasOne<Offering>().WithMany().HasForeignKey(x => x.OfferingId).OnDelete(DeleteBehavior.Restrict);
        scopeRequest.HasOne<RoleAssignment>().WithMany().HasForeignKey(x => x.RoleAssignmentId).OnDelete(DeleteBehavior.Restrict);
        scopeRequest.HasOne<ScopeAssignment>().WithMany().HasForeignKey(x => x.ApprovedScopeAssignmentId).OnDelete(DeleteBehavior.Restrict);
        scopeRequest.HasOne<UserAccount>().WithMany().HasForeignKey(x => x.ProcessedById).OnDelete(DeleteBehavior.SetNull);
        scopeRequest.HasIndex(x => x.ApprovedScopeAssignmentId).IsUnique().HasDatabaseName("scope_assignment_requests_approved_scope_assignment_id_unique");
        scopeRequest.HasIndex(x => new { x.RoleAssignmentId, x.OfferingId }).IsUnique().HasFilter("status = 'PENDING'").HasDatabaseName("scope_requests_pending_unique");

        var audit = model.Entity<AccessAuditLog>();
        audit.ToTable("access_audit_logs").HasKey(x => x.Id);
        audit.Property(x => x.Id).ValueGeneratedNever();
        audit.Property(x => x.Action).HasMaxLength(100);
        audit.Property(x => x.Metadata).HasColumnType("jsonb");
        audit.HasOne<Institution>().WithMany().HasForeignKey(x => x.InstitutionId).OnDelete(DeleteBehavior.Restrict);
        audit.HasOne<UserAccount>().WithMany().HasForeignKey(x => x.ActorId).OnDelete(DeleteBehavior.SetNull);
        audit.HasIndex(x => new { x.InstitutionId, x.CreatedAt }).HasDatabaseName("access_audit_logs_institution_id_created_at_index");
    }
}
