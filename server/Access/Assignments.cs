using Lernumi.Api.Academic;
using Lernumi.Api.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Lernumi.Api.Access;

internal sealed partial class AccessManagement
{
    private sealed class AssignmentRow
    {
        public required RoleAssignment Assignment { get; init; }
        public required AccessRole Role { get; init; }
        public required string UserName { get; init; }
        public required string UserEmail { get; init; }
    }

    private IQueryable<AssignmentRow> AssignmentRows() =>
        from assignment in db.Context.RoleAssignments
        join role in db.Context.Roles on assignment.RoleId equals role.Id
        join user in db.Context.Users on assignment.UserId equals user.Id
        select new AssignmentRow { Assignment = assignment, Role = role, UserName = user.Name, UserEmail = user.Email };

    public async Task<IResult> Assignments(HttpContext http, Guid? institution = null)
    {
        var actor = HttpApi.Actor(http);
        var options = Index(http);
        var offering = institution is null ? null : options.OfferingId;
        if (institution is Guid tenant)
        {
            await Institution(tenant);
            if (offering is Guid target) await Offering(tenant, target);
            await access.Authorize(actor, "role_assignment.view", tenant, offering);
        }
        var query = AssignmentRows().Where(row => options.IncludeRevoked || row.Assignment.RevokedAt == null);
        query = institution is null ? query.Where(row => row.Assignment.UserId == actor) : query.Where(row =>
            row.Role.InstitutionId == institution && (!options.UserId.HasValue || row.Assignment.UserId == options.UserId)
            && (!options.RoleId.HasValue || row.Assignment.RoleId == options.RoleId)
            && (!offering.HasValue || row.Role.ScopeType == "INSTITUTION" || db.Context.ScopeAssignments.Any(scope =>
                scope.RoleAssignmentId == row.Assignment.Id && scope.OfferingId == offering && (options.IncludeRevoked || scope.RevokedAt == null))));
        var rows = await query.OrderByDescending(row => row.Assignment.GrantedAt).ThenBy(row => row.Assignment.Id)
            .Skip(options.Offset).Take(options.PerPage).ToListAsync();
        var data = new List<object>();
        foreach (var row in rows) data.Add(await AssignmentData(row, offering, institution is null || options.IncludeRevoked));
        var total = await query.CountAsync();
        return HttpApi.Page(data, options.Page, options.PerPage, total);
    }

    public async Task<IResult> CreateAssignment(HttpContext http, Guid institution)
    {
        var actor = HttpApi.Actor(http);
        var input = await HttpApi.Body(http.Request);
        var userId = input.RequireId("userId");
        var roleId = input.RequireId("roleId");
        var offeringIds = input.Has("offeringIds") ? IdList(input, "offeringIds") : [];
        var data = await InInstitution(institution, async () =>
        {
            var user = await accounts.UserForUpdate(userId) ?? throw HttpApi.Invalid("userId", "The selected userId is invalid.");
            var role = await Role(institution, roleId);
            if (!user.IsActive) throw HttpApi.Error(422, "The target account is disabled.");
            if (role.ScopeType == "INSTITUTION" && offeringIds.Length > 0)
                throw HttpApi.Invalid("offeringIds", "Institution roles do not have offering scopes.");
            if (offeringIds.Length == 0)
            {
                await access.Authorize(actor, "role_assignment.create", institution);
                await Delegate(actor, roleId, institution);
            }
            foreach (var offering in offeringIds)
            {
                await Offering(institution, offering);
                await access.Authorize(actor, "role_assignment.create", institution, offering);
                await Delegate(actor, roleId, institution, offering);
            }
            var id = await GrantRole(actor, user.Id, role, offeringIds);
            return await AssignmentData(await Assignment(id, institution));
        });
        return HttpApi.Data(data, 201);
    }

    public async Task<IResult> RevokeAssignment(HttpContext http, Guid institution, Guid assignment)
    {
        var actor = HttpApi.Actor(http);
        await InInstitution(institution, async () =>
        {
            var row = await Assignment(assignment, institution);
            await access.Authorize(actor, "role_assignment.revoke", institution);
            await Delegate(actor, row.Role.Id, institution);
            if (row.Assignment.RevokedAt is not null) return;
            await db.Context.RoleAssignments.Where(row => row.Id == assignment).ExecuteUpdateAsync(setters => setters
                .SetProperty(row => row.RevokedAt, row => DateTime.UtcNow).SetProperty(row => row.RevokedById, (Guid?)actor)
                .SetProperty(row => row.UpdatedAt, row => DateTime.UtcNow));
            await db.Context.ScopeAssignments.Where(row => row.RoleAssignmentId == assignment && row.RevokedAt == null)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(row => row.RevokedAt, row => DateTime.UtcNow).SetProperty(row => row.RevokedById, (Guid?)actor)
                    .SetProperty(row => row.UpdatedAt, row => DateTime.UtcNow));
            await access.Audit(actor, institution, "role_assignment.revoked", assignment);
        });
        return Results.NoContent();
    }

    public async Task<IResult> CreateScope(HttpContext http, Guid institution, Guid assignment)
    {
        var actor = HttpApi.Actor(http);
        var input = await HttpApi.Body(http.Request);
        var offeringId = input.RequireId("offeringId");
        var scope = await InInstitution(institution, async () =>
        {
            var roleAssignment = await Assignment(assignment, institution);
            var offering = await Offering(institution, offeringId);
            await access.Authorize(actor, "scope_assignment.create", institution, offeringId);
            await Delegate(actor, roleAssignment.Role.Id, institution, offeringId);
            var granted = await GrantScope(actor, roleAssignment, offering);
            await access.Audit(actor, institution, "scope_assignment.granted", granted.Id);
            return granted;
        });
        return HttpApi.Data(FlatScope(scope), 201);
    }

    public async Task<IResult> RevokeScope(HttpContext http, Guid institution, Guid assignment, Guid scope)
    {
        var actor = HttpApi.Actor(http);
        await InInstitution(institution, async () =>
        {
            var roleAssignment = await Assignment(assignment, institution);
            var row = await db.Context.ScopeAssignments.AsTracking().SingleOrDefaultAsync(row => row.Id == scope && row.RoleAssignmentId == assignment)
                ?? throw HttpApi.Missing();
            var offeringId = row.OfferingId;
            await access.Authorize(actor, "scope_assignment.revoke", institution, offeringId);
            await Delegate(actor, roleAssignment.Role.Id, institution, offeringId);
            if (row.RevokedAt is not null) return;
            row.RevokedAt = row.UpdatedAt = DateTime.UtcNow;
            row.RevokedById = actor;
            await db.SaveChanges();
            await access.Audit(actor, institution, "scope_assignment.revoked", scope);
        });
        return Results.NoContent();
    }

    public async Task<IResult> Members(HttpContext http, Guid institution)
    {
        var actor = HttpApi.Actor(http);
        var options = Index(http);
        await Institution(institution);
        if (options.OfferingId is Guid offering) await Offering(institution, offering);
        await access.Authorize(actor, "member.view", institution, options.OfferingId);
        var scopeIds =
            from assignment in db.Context.RoleAssignments
            join role in db.Context.Roles on assignment.RoleId equals role.Id
            where assignment.RevokedAt == null && role.InstitutionId == institution
                && (!options.OfferingId.HasValue || role.ScopeType == "INSTITUTION" || db.Context.ScopeAssignments.Any(scope =>
                    scope.RoleAssignmentId == assignment.Id && scope.OfferingId == options.OfferingId && scope.RevokedAt == null))
            select assignment.UserId;
        var members = SearchUsers(options.Search).Where(user => scopeIds.Contains(user.Id));
        var rows = await members.OrderBy(row => row.Name).ThenBy(row => row.Id).Skip(options.Offset).Take(options.PerPage)
            .Select(row => new { id = row.Id, name = row.Name, email = row.Email, isActive = row.IsActive }).ToListAsync();
        return HttpApi.Json(new
        {
            data = rows,
            meta = CompactMeta(options, await members.CountAsync())
        });
    }

    private async Task<AssignmentRow> Assignment(Guid id, Guid? institution = null, Guid? userId = null, bool active = false) =>
        await AssignmentRows().SingleOrDefaultAsync(row => row.Assignment.Id == id
            && (!institution.HasValue || row.Role.InstitutionId == institution) && (!userId.HasValue || row.Assignment.UserId == userId)
            && (!active || row.Assignment.RevokedAt == null)) ?? throw HttpApi.Missing();

    private async Task<Guid> GrantRole(Guid? actor, Guid userId, AccessRole role, Guid[] offeringIds, bool approved = false)
    {
        var roleId = role.Id;
        var institution = role.InstitutionId;
        var id = await db.Context.RoleAssignments.Where(row => row.UserId == userId && row.RoleId == roleId && row.RevokedAt == null)
            .Select(row => (Guid?)row.Id).SingleOrDefaultAsync();
        if (id is null)
        {
            var now = DateTime.UtcNow;
            var row = new RoleAssignment
            {
                Id = Guid.NewGuid(), UserId = userId, RoleId = roleId, GrantedById = approved ? null : actor,
                GrantedAt = now, CreatedAt = now, UpdatedAt = now
            };
            await db.Add(row);
            id = row.Id;
        }
        if (offeringIds.Length > 0)
        {
            var assignment = await Assignment(id.Value, institution);
            foreach (var offering in offeringIds) await GrantScope(actor, assignment, await Offering(institution, offering));
        }
        await access.Audit(actor, institution, "role_assignment.granted", id, new { userId, roleId });
        return id.Value;
    }

    private static void ValidateScope(AssignmentRow assignment, Offering offering)
    {
        if (assignment.Assignment.RevokedAt is not null || assignment.Role.ScopeType != "OFFERING" || assignment.Role.InstitutionId != offering.InstitutionId)
            throw HttpApi.Error(422, "The active offering role and offering must belong to the same institution.");
    }

    private async Task<ScopeAssignment> GrantScope(Guid? actor, AssignmentRow assignment, Offering offering, Guid? code = null)
    {
        ValidateScope(assignment, offering);
        var assignmentId = assignment.Assignment.Id;
        var offeringId = offering.Id;
        var existing = await db.Context.ScopeAssignments.SingleOrDefaultAsync(row =>
            row.RoleAssignmentId == assignmentId && row.OfferingId == offeringId && row.RevokedAt == null);
        if (existing is not null) return existing;
        var now = DateTime.UtcNow;
        var granted = new ScopeAssignment
        {
            Id = Guid.NewGuid(), RoleAssignmentId = assignmentId, OfferingId = offeringId, GrantedById = actor, ScopeAssignmentCodeId = code,
            GrantedAt = now, CreatedAt = now, UpdatedAt = now
        };
        await db.Add(granted);
        return await db.Context.ScopeAssignments.SingleAsync(row => row.Id == granted.Id);
    }

    private Task<bool> HasScope(Guid assignmentId, Guid offeringId) => db.Context.ScopeAssignments.AnyAsync(row =>
        row.RoleAssignmentId == assignmentId && row.OfferingId == offeringId && row.RevokedAt == null);

    private async Task<object> AssignmentData(AssignmentRow row, Guid? offering = null, bool revoked = true)
    {
        var assignment = row.Assignment;
        var id = assignment.Id;
        var userId = assignment.UserId;
        var scopes = await db.Context.ScopeAssignments.Where(scope => scope.RoleAssignmentId == id
            && (!offering.HasValue || scope.OfferingId == offering) && (revoked || scope.RevokedAt == null)).ToListAsync();
        return new
        {
            id, userId, user = new { id = userId, name = row.UserName, email = row.UserEmail },
            roleId = assignment.RoleId, role = MiniRole(row.Role), institutionId = row.Role.InstitutionId,
            grantedById = assignment.GrantedById, grantedAt = HttpApi.Iso(assignment.GrantedAt), revokedAt = HttpApi.Iso(assignment.RevokedAt),
            revokedById = assignment.RevokedById, scopeAssignments = scopes.Select(FlatScope).ToArray()
        };
    }

    private static object MiniRole(AccessRole row) => new
    {
        id = row.Id, roleCode = row.RoleCode, roleName = row.RoleName, scopeType = row.ScopeType
    };

    private static object FlatScope(ScopeAssignment row) => new
    {
        id = row.Id, roleAssignmentId = row.RoleAssignmentId, offeringId = row.OfferingId,
        grantedById = row.GrantedById, scopeAssignmentCodeId = row.ScopeAssignmentCodeId,
        grantedAt = HttpApi.Iso(row.GrantedAt), revokedAt = HttpApi.Iso(row.RevokedAt), revokedById = row.RevokedById,
        createdAt = HttpApi.Iso(row.CreatedAt), updatedAt = HttpApi.Iso(row.UpdatedAt)
    };
}
