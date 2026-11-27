using System.Text.Json;
using Lernumi.Api.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Lernumi.Api.Access;

public static class PermissionCatalog
{
    public static readonly IReadOnlyDictionary<string, string[]> Bundles = new Dictionary<string, string[]>
    {
        ["institution.settings.manage"] = ["institution.settings.view", "institution.settings.update"],
        ["subject.manage"] = ["subject.create", "subject.view", "subject.update", "subject.delete"],
        ["term.manage"] = ["term.create", "term.view", "term.update", "term.delete"],
        ["role.manage"] = ["role.create", "role.view", "role.update", "role.delete"],
        ["role_request.review"] = ["role_request.view", "role_request.approve", "role_request.reject"],
        ["scope_request.review"] = ["scope_request.view", "scope_request.approve", "scope_request.reject"],
        ["role_assignment.manage"] = ["role_assignment.view", "role_assignment.create", "role_assignment.revoke"],
        ["scope_assignment.manage"] = ["scope_assignment.view", "scope_assignment.create", "scope_assignment.revoke"],
        ["scope_assignment_code.manage"] = ["scope_assignment_code.view", "scope_assignment_code.create", "scope_assignment_code.revoke"],
        ["offering.manage"] = ["offering.view", "offering.update", "offering.delete"],
        ["assessment.manage"] = ["assessment.create", "assessment.view", "assessment.update", "assessment.delete"]
    };

    private static readonly IReadOnlyDictionary<string, string[]> Implications = new Dictionary<string, string[]>(Bundles)
    {
        ["assessment.view"] = ["assessment.view_published"],
        ["assessment.attempt"] = ["attempt.start", "attempt.submit"],
        ["tool_session.replay_all"] = ["attempt.replay", "tool_session.replay_own"]
    };

    public static readonly string[] Codes = new[]
    {
        "institution.view", "institution.settings.view", "institution.settings.update", "offering.create", "member.view", "audit.view",
        "assessment.view_published", "assessment.attempt", "attempt.start", "attempt.submit", "attempt.view_own", "attempt.view_all",
        "attempt.mark", "attempt.replay", "attempt.result.finalize", "tool.launch", "tool_session.replay_own", "tool_session.replay_all"
    }.Concat(Bundles.Keys).Concat(Bundles.Values.SelectMany(parts => parts)).Distinct().ToArray();

    public static bool InstitutionOnly(string code) => code.StartsWith("institution.", StringComparison.Ordinal)
        || code.StartsWith("subject.", StringComparison.Ordinal) || code.StartsWith("term.", StringComparison.Ordinal)
        || code.StartsWith("role.", StringComparison.Ordinal) || code.StartsWith("role_request.", StringComparison.Ordinal)
        || code is "offering.create" or "audit.view";

    public static string[] Expand(IEnumerable<string> codes)
    {
        var expanded = codes.ToHashSet(StringComparer.Ordinal);
        var queue = new Queue<string>(expanded);
        while (queue.TryDequeue(out var code))
        {
            if (!Implications.TryGetValue(code, out var parts)) continue;
            foreach (var part in parts)
                if (expanded.Add(part)) queue.Enqueue(part);
        }
        foreach (var (bundle, parts) in Bundles)
            if (parts.All(expanded.Contains)) expanded.Add(bundle);
        if (expanded.Contains("attempt.start") && expanded.Contains("attempt.submit")) expanded.Add("assessment.attempt");
        return expanded.ToArray();
    }
}

public sealed class AccessService(Db db)
{
    public Task<bool> IsAdmin(Guid userId) =>
        db.Context.Users.AnyAsync(user => user.Id == userId && user.IsActive && user.IsAdmin);

    public async Task<bool> Can(Guid userId, string permission, Guid institutionId, Guid? offeringId = null, Guid? roleAssignmentId = null)
    {
        if (!PermissionCatalog.Codes.Contains(permission)) return false;
        var user = await db.Context.Users.Where(row => row.Id == userId).Select(row => new { row.IsAdmin, row.IsActive }).SingleOrDefaultAsync();
        if (user is null || !user.IsActive) return false;
        if (user.IsAdmin) return true;
        if (offeringId is not null && !await db.Context.Offerings.AnyAsync(offering => offering.Id == offeringId && offering.InstitutionId == institutionId))
            return false;

        var institutionView = permission == "institution.view";
        var allowOfferingScope = !PermissionCatalog.InstitutionOnly(permission) && offeringId.HasValue;
        var assignments =
            from assignment in db.Context.RoleAssignments
            join role in db.Context.Roles on assignment.RoleId equals role.Id
            where assignment.UserId == userId && assignment.RevokedAt == null && role.InstitutionId == institutionId
                && (!roleAssignmentId.HasValue || assignment.Id == roleAssignmentId)
                && (institutionView || role.ScopeType == "INSTITUTION" || (allowOfferingScope
                    && db.Context.ScopeAssignments.Any(scope =>
                        scope.RoleAssignmentId == assignment.Id && scope.OfferingId == offeringId && scope.RevokedAt == null)))
            select assignment.RoleId;
        if (institutionView) return await assignments.AnyAsync();
        var permissions = new List<string>();
        foreach (var roleId in await assignments.Distinct().ToArrayAsync())
            permissions.AddRange(await RolePermissions(roleId));
        return PermissionCatalog.Expand(permissions).Contains(permission);
    }

    public async Task Authorize(Guid userId, string permission, Guid institutionId, Guid? offeringId = null, Guid? roleAssignmentId = null)
    {
        if (!await Can(userId, permission, institutionId, offeringId, roleAssignmentId))
            throw new ApiException(403, "You do not have permission in this scope.");
    }

    public async Task<string[]> RolePermissions(Guid roleId)
    {
        var rows = await db.Query("""
            with recursive inherited(id,institution_id,scope_type) as (
                select id,institution_id,scope_type from roles where id=@roleId
                union
                select child.id,child.institution_id,child.scope_type from inherited parent
                join role_inclusions i on i.including_role_id=parent.id
                join roles child on child.id=i.included_role_id and child.institution_id=parent.institution_id and child.scope_type=parent.scope_type
            ) select distinct p.permission_code from inherited join role_permissions p on p.role_id=inherited.id order by p.permission_code
            """, new { roleId });
        return PermissionCatalog.Expand(rows.Select(row => row.Get<string>("permission_code")));
    }

    public async Task<Guid[]> OfferingIds(Guid userId, string permission = "offering.view")
    {
        var ids = new List<Guid>();
        foreach (var offering in await db.Context.Offerings.Select(row => new { row.Id, row.InstitutionId }).ToListAsync())
            if (await Can(userId, permission, offering.InstitutionId, offering.Id)) ids.Add(offering.Id);
        return ids.ToArray();
    }

    public async Task<Guid[]> InstitutionIds(Guid userId, string permission = "institution.view")
    {
        var ids = new List<Guid>();
        foreach (var institution in await db.Context.Institutions.Select(row => row.Id).ToArrayAsync())
            if (await Can(userId, permission, institution)) ids.Add(institution);
        return ids.ToArray();
    }

    public async Task<object[]> Contexts(Guid userId)
    {
        var result = new List<object>();
        var rows = await (
            from assignment in db.Context.RoleAssignments
            join role in db.Context.Roles on assignment.RoleId equals role.Id
            join institution in db.Context.Institutions on role.InstitutionId equals institution.Id
            join user in db.Context.Users on assignment.UserId equals user.Id
            where assignment.UserId == userId && assignment.RevokedAt == null && user.IsActive
            select new { assignment.Id, assignment.RoleId, role.RoleCode, role.RoleName, role.ScopeType, role.InstitutionId, institution.Name }
        ).ToListAsync();
        foreach (var row in rows)
        {
            var id = row.Id;
            var institutionId = row.InstitutionId;
            var offerings = row.ScopeType == "OFFERING"
                ? await db.Context.ScopeAssignments.Where(scope => scope.RoleAssignmentId == id && scope.RevokedAt == null)
                    .Select(scope => scope.OfferingId).ToArrayAsync()
                : await db.Context.Offerings.Where(offering => offering.InstitutionId == institutionId).Select(offering => offering.Id).ToArrayAsync();
            result.Add(new
            {
                id, roleAssignmentId = id, institution = new { id = institutionId, name = row.Name },
                role = new { id = row.RoleId, roleCode = row.RoleCode, roleName = row.RoleName, scopeType = row.ScopeType },
                permissions = await RolePermissions(row.RoleId), offeringIds = offerings
            });
        }
        return result.ToArray();
    }

    public Task Audit(Guid? actorId, Guid? institutionId, string action, Guid? subjectId = null, object? metadata = null) =>
        db.Add(new AccessAuditLog
        {
            Id = Guid.NewGuid(), InstitutionId = institutionId, ActorId = actorId, Action = action, SubjectId = subjectId,
            Metadata = JsonSerializer.Serialize(metadata ?? Array.Empty<object>()), CreatedAt = DateTime.UtcNow
        });
}
