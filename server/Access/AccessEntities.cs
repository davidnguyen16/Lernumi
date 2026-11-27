namespace Lernumi.Api.Access;

public sealed class UserAccount
{
    public Guid Id { get; set; }
    public required string Name { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public required string Email { get; set; }
    public DateTime? EmailVerifiedAt { get; set; }
    public required string Password { get; set; }
    public bool IsAdmin { get; set; }
    public bool IsActive { get; set; } = true;
    public string? AvatarKey { get; set; }
    public string? RememberToken { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

public sealed class UserSession
{
    public required string Id { get; set; }
    public Guid? UserId { get; set; }
    public string? IpAddress { get; set; }
    public string? UserAgent { get; set; }
    public required string Payload { get; set; }
    public int LastActivity { get; set; }
}

public sealed class PasswordResetToken
{
    public required string Email { get; set; }
    public required string Token { get; set; }
    public DateTime? CreatedAt { get; set; }
}

public sealed class PersonalAccessToken
{
    public long Id { get; set; }
    public required string TokenableType { get; set; }
    public Guid TokenableId { get; set; }
    public required string Name { get; set; }
    public required string Token { get; set; }
    public string? Abilities { get; set; }
    public DateTime? LastUsedAt { get; set; }
    public DateTime? ExpiresAt { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

public sealed class Permission
{
    public required string Code { get; set; }
    public required string Description { get; set; }
}

public sealed class AccessRole
{
    public Guid Id { get; set; }
    public Guid InstitutionId { get; set; }
    public required string RoleCode { get; set; }
    public required string RoleName { get; set; }
    public required string ScopeType { get; set; }
    public string RequestMode { get; set; } = "DISABLED";
    public string? AutoGrantEmailRegex { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

public sealed class RolePermission
{
    public Guid RoleId { get; set; }
    public required string PermissionCode { get; set; }
}

public sealed class RoleInclusion
{
    public Guid IncludingRoleId { get; set; }
    public Guid IncludedRoleId { get; set; }
}

public sealed class RoleRequestVisibility
{
    public Guid RequestableRoleId { get; set; }
    public Guid RequiredRoleId { get; set; }
}

public sealed class RoleAssignment
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public Guid RoleId { get; set; }
    public Guid? GrantedById { get; set; }
    public DateTime GrantedAt { get; set; }
    public DateTime? RevokedAt { get; set; }
    public Guid? RevokedById { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

public sealed class ScopeAssignmentCode
{
    public Guid Id { get; set; }
    public Guid OfferingId { get; set; }
    public Guid CreatedById { get; set; }
    public required string CodeHash { get; set; }
    public DateTime? ExpiresAt { get; set; }
    public DateTime? UsedAt { get; set; }
    public DateTime? RevokedAt { get; set; }
    public Guid? RevokedById { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

public sealed class ScopeAssignment
{
    public Guid Id { get; set; }
    public Guid RoleAssignmentId { get; set; }
    public Guid OfferingId { get; set; }
    public Guid? GrantedById { get; set; }
    public Guid? ScopeAssignmentCodeId { get; set; }
    public DateTime GrantedAt { get; set; }
    public DateTime? RevokedAt { get; set; }
    public Guid? RevokedById { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

public sealed class RoleRequest
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public Guid InstitutionId { get; set; }
    public Guid RoleId { get; set; }
    public string Status { get; set; } = "PENDING";
    public string? Note { get; set; }
    public DateTime RequestedAt { get; set; }
    public DateTime? ProcessedAt { get; set; }
    public Guid? ProcessedById { get; set; }
    public Guid? ApprovedAssignmentId { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

public sealed class ScopeAssignmentRequest
{
    public Guid Id { get; set; }
    public Guid RoleAssignmentId { get; set; }
    public Guid OfferingId { get; set; }
    public string Status { get; set; } = "PENDING";
    public string? Note { get; set; }
    public DateTime RequestedAt { get; set; }
    public DateTime? ProcessedAt { get; set; }
    public Guid? ProcessedById { get; set; }
    public Guid? ApprovedScopeAssignmentId { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

public sealed class AccessAuditLog
{
    public Guid Id { get; set; }
    public Guid? InstitutionId { get; set; }
    public Guid? ActorId { get; set; }
    public required string Action { get; set; }
    public Guid? SubjectId { get; set; }
    public required string Metadata { get; set; }
    public DateTime CreatedAt { get; set; }
}
