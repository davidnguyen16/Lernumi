using Lernumi.Api.Academic;
using Lernumi.Api.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Lernumi.Api.Access;

internal sealed partial class AccessManagement
{
    private sealed class RoleRequestRow
    {
        public required RoleRequest Request { get; init; }
        public required AccessRole Role { get; init; }
        public required string UserName { get; init; }
        public required string UserEmail { get; init; }
    }

    private sealed class ScopeRequestRow
    {
        public required ScopeAssignmentRequest Request { get; init; }
        public required AccessRole Role { get; init; }
        public required Guid UserId { get; init; }
        public required string UserName { get; init; }
        public required string UserEmail { get; init; }
        public required Offering Offering { get; init; }
        public required Subject Subject { get; init; }
        public required StudyTerm Term { get; init; }
    }

    private IQueryable<RoleRequestRow> RoleRequestRows() =>
        from request in db.Context.RoleRequests
        join user in db.Context.Users on request.UserId equals user.Id
        join role in db.Context.Roles on request.RoleId equals role.Id
        select new RoleRequestRow { Request = request, Role = role, UserName = user.Name, UserEmail = user.Email };

    private IQueryable<ScopeRequestRow> ScopeRequestRows() =>
        from request in db.Context.ScopeAssignmentRequests
        join assignment in db.Context.RoleAssignments on request.RoleAssignmentId equals assignment.Id
        join role in db.Context.Roles on assignment.RoleId equals role.Id
        join user in db.Context.Users on assignment.UserId equals user.Id
        join offering in db.Context.Offerings on request.OfferingId equals offering.Id
        join subject in db.Context.Subjects on offering.SubjectId equals subject.Id
        join term in db.Context.StudyTerms on offering.TermId equals term.Id
        select new ScopeRequestRow
        {
            Request = request, Role = role, UserId = user.Id, UserName = user.Name, UserEmail = user.Email,
            Offering = offering, Subject = subject, Term = term
        };

    public async Task<IResult> RoleRequests(HttpContext http, Guid? institution = null)
    {
        var actor = HttpApi.Actor(http);
        var options = Index(http);
        if (institution is Guid tenant)
        {
            await Institution(tenant);
            await access.Authorize(actor, "role_request.view", tenant);
        }
        var query = RoleRequestRows().Where(row => options.Status == null || row.Request.Status == options.Status);
        query = institution is null ? query.Where(row => row.Request.UserId == actor)
            : query.Where(row => row.Request.InstitutionId == institution && (!options.UserId.HasValue || row.Request.UserId == options.UserId));
        var rows = await query.OrderByDescending(row => row.Request.RequestedAt).ThenBy(row => row.Request.Id)
            .Skip(options.Offset).Take(options.PerPage).ToListAsync();
        return HttpApi.Page(rows.Select(RoleRequestData), options.Page, options.PerPage, await query.CountAsync());
    }

    public async Task<IResult> CreateRoleRequest(HttpContext http, Guid institution)
    {
        var actor = HttpApi.Actor(http);
        var input = await HttpApi.Body(http.Request);
        var roleId = input.RequireId("roleId");
        var note = PlatformAccounts.OptionalString(input, "note", 2000);
        var data = await InInstitution(institution, async () =>
        {
            var role = await Role(institution, roleId);
            var mode = role.RequestMode;
            if (mode != "PUBLIC" && (mode != "CONDITIONAL" || !await PrerequisiteRoles(actor).AnyAsync(id => id == roleId)))
                throw HttpApi.Error(403, "This role cannot be requested by your account.");
            if (await db.Context.RoleAssignments.AnyAsync(row => row.RoleId == roleId && row.UserId == actor && row.RevokedAt == null))
                throw HttpApi.Error(409, "You already hold this role.");
            if (await db.Context.RoleRequests.AnyAsync(row => row.RoleId == roleId && row.UserId == actor && row.Status == "PENDING"))
                throw HttpApi.Error(409, "A pending request already exists.");
            var id = Guid.NewGuid();
            var now = DateTime.UtcNow;
            await db.Add(new RoleRequest
            {
                Id = id, UserId = actor, InstitutionId = institution, RoleId = roleId, Note = note,
                RequestedAt = now, CreatedAt = now, UpdatedAt = now
            });
            await access.Audit(actor, institution, "role_request.created", id, new { note });
            return RoleRequestData(await FindRoleRequest(id, institution));
        });
        return HttpApi.Data(data, 201);
    }

    public async Task<IResult> ReviewRoleRequest(HttpContext http, Guid institution, Guid application)
    {
        var actor = HttpApi.Actor(http);
        var input = await HttpApi.Body(http.Request);
        var decision = Choice(input, "decision", Decisions);
        var note = PlatformAccounts.OptionalString(input, "note", 2000);
        var approved = decision == "APPROVED";
        var data = await InInstitution(institution, async () =>
        {
            var item = await FindRoleRequest(application, institution, tracking: true);
            var request = item.Request;
            await access.Authorize(actor, approved ? "role_request.approve" : "role_request.reject", institution);
            await CanReview(request.Status, request.UserId, actor);
            if (approved)
            {
                await Delegate(actor, request.RoleId, institution);
                var user = await accounts.UserForUpdate(request.UserId) ?? throw HttpApi.Missing();
                if (!user.IsActive) throw HttpApi.Error(422, "This account is disabled.");
                request.ApprovedAssignmentId = await GrantRole(actor, user.Id, await Role(institution, request.RoleId), [], approved: true);
            }
            request.Status = decision;
            request.ProcessedAt = request.UpdatedAt = DateTime.UtcNow;
            request.ProcessedById = actor;
            if (input.Has("note")) request.Note = note;
            await db.SaveChanges();
            await access.Audit(actor, institution, "role_request." + decision.ToLowerInvariant(), application, new { decisionNote = note });
            return RoleRequestData(await FindRoleRequest(application, institution));
        });
        return HttpApi.Data(data);
    }

    public async Task<IResult> ScopeRequests(HttpContext http, Guid? institution = null)
    {
        var actor = HttpApi.Actor(http);
        var options = Index(http);
        var ids = institution is Guid tenant ? await VisibleOfferings(actor, tenant, "scope_request.view") : [];
        var query = ScopeRequestRows().Where(row => options.Status == null || row.Request.Status == options.Status);
        query = institution is null ? query.Where(row => row.UserId == actor) : query.Where(row => ids.Contains(row.Request.OfferingId)
            && (!options.OfferingId.HasValue || row.Request.OfferingId == options.OfferingId));
        var rows = await query.OrderByDescending(row => row.Request.RequestedAt).ThenBy(row => row.Request.Id)
            .Skip(options.Offset).Take(options.PerPage).ToListAsync();
        return HttpApi.Page(rows.Select(ScopeRequestData), options.Page, options.PerPage, await query.CountAsync());
    }

    public async Task<IResult> CreateScopeRequest(HttpContext http, Guid institution)
    {
        var actor = HttpApi.Actor(http);
        var input = await HttpApi.Body(http.Request);
        var assignmentId = input.RequireId("roleAssignmentId");
        var offeringId = input.RequireId("offeringId");
        var note = PlatformAccounts.OptionalString(input, "note", 2000);
        var data = await InInstitution(institution, async () =>
        {
            var offering = await Offering(institution, offeringId);
            var assignment = await Assignment(assignmentId, userId: actor, active: true);
            ValidateScope(assignment, offering);
            if (await HasScope(assignmentId, offeringId)) throw HttpApi.Error(409, "You already have access to this offering.");
            if (await db.Context.ScopeAssignmentRequests.AnyAsync(row => row.RoleAssignmentId == assignmentId
                && row.OfferingId == offeringId && row.Status == "PENDING"))
                throw HttpApi.Error(409, "A pending request already exists.");
            var id = Guid.NewGuid();
            var now = DateTime.UtcNow;
            await db.Add(new ScopeAssignmentRequest
            {
                Id = id, RoleAssignmentId = assignmentId, OfferingId = offeringId, Note = note,
                RequestedAt = now, CreatedAt = now, UpdatedAt = now
            });
            await access.Audit(actor, institution, "scope_request.created", id, new { note });
            return ScopeRequestData(await FindScopeRequest(id, institution));
        });
        return HttpApi.Data(data, 201);
    }

    public async Task<IResult> ReviewScopeRequest(HttpContext http, Guid institution, Guid application)
    {
        var actor = HttpApi.Actor(http);
        var input = await HttpApi.Body(http.Request);
        var decision = Choice(input, "decision", Decisions);
        var note = PlatformAccounts.OptionalString(input, "note", 2000);
        var approved = decision == "APPROVED";
        var data = await InInstitution(institution, async () =>
        {
            var item = await FindScopeRequest(application, institution, tracking: true);
            var request = item.Request;
            var offeringId = request.OfferingId;
            await access.Authorize(actor, approved ? "scope_request.approve" : "scope_request.reject", institution, offeringId);
            await CanReview(request.Status, item.UserId, actor);
            if (approved)
            {
                await Delegate(actor, item.Role.Id, institution, offeringId);
                var scope = await GrantScope(actor, await Assignment(request.RoleAssignmentId), await Offering(institution, offeringId));
                request.ApprovedScopeAssignmentId = scope.Id;
            }
            request.Status = decision;
            request.ProcessedAt = request.UpdatedAt = DateTime.UtcNow;
            request.ProcessedById = actor;
            if (input.Has("note")) request.Note = note;
            await db.SaveChanges();
            await access.Audit(actor, institution, "scope_request." + decision.ToLowerInvariant(), application, new { decisionNote = note });
            return ScopeRequestData(await FindScopeRequest(application, institution));
        });
        return HttpApi.Data(data);
    }

    public async Task<IResult> ScopeCodes(HttpContext http, Guid institution)
    {
        var options = Index(http);
        var ids = await VisibleOfferings(HttpApi.Actor(http), institution, "scope_assignment_code.view");
        var query = db.Context.ScopeAssignmentCodes.Where(row => ids.Contains(row.OfferingId)
            && (!options.OfferingId.HasValue || row.OfferingId == options.OfferingId));
        var rows = await query.OrderByDescending(row => row.CreatedAt).ThenBy(row => row.Id).Skip(options.Offset).Take(options.PerPage).ToListAsync();
        return HttpApi.Page(rows.Select(CodeData), options.Page, options.PerPage, await query.CountAsync());
    }

    public async Task<IResult> CreateScopeCode(HttpContext http, Guid institution)
    {
        var actor = HttpApi.Actor(http);
        var input = await HttpApi.Body(http.Request);
        var offeringId = input.RequireId("offeringId");
        var expires = PlatformAccounts.Expiry(input, DateTime.UtcNow.AddDays(7), true);
        var code = PlatformSession.RandomToken(20);
        var data = await InInstitution(institution, async () =>
        {
            await Offering(institution, offeringId);
            await access.Authorize(actor, "scope_assignment_code.create", institution, offeringId);
            var now = DateTime.UtcNow;
            var row = new ScopeAssignmentCode
            {
                Id = Guid.NewGuid(), OfferingId = offeringId, CreatedById = actor, CodeHash = PlatformSession.HashToken(code),
                ExpiresAt = expires, CreatedAt = now, UpdatedAt = now
            };
            await db.Add(row);
            await access.Audit(actor, institution, "scope_code.created", row.Id);
            return CodeData(await db.Context.ScopeAssignmentCodes.SingleAsync(item => item.Id == row.Id));
        });
        data["code"] = code;
        return HttpApi.Data(data, 201);
    }

    public async Task<IResult> RevokeScopeCode(HttpContext http, Guid institution, Guid code)
    {
        var actor = HttpApi.Actor(http);
        await InInstitution(institution, async () =>
        {
            var row = await db.Context.ScopeAssignmentCodes.FromSql($"""
                select c.* from scope_assignment_codes c join offerings o on o.id=c.offering_id
                where c.id={code} and o.institution_id={institution} for update of c
                """).AsTracking().SingleOrDefaultAsync() ?? throw HttpApi.Missing();
            await access.Authorize(actor, "scope_assignment_code.revoke", institution, row.OfferingId);
            if (row.UsedAt is not null) throw HttpApi.Error(409, "A used code cannot be revoked. Revoke the scope assignment instead.");
            if (row.RevokedAt is not null) return;
            row.RevokedAt = row.UpdatedAt = DateTime.UtcNow;
            row.RevokedById = actor;
            await db.SaveChanges();
            await access.Audit(actor, institution, "scope_code.revoked", code);
        });
        return Results.NoContent();
    }

    public async Task<IResult> RedeemScopeCode(HttpContext http)
    {
        var actor = HttpApi.Actor(http);
        var input = await HttpApi.Body(http.Request);
        var hash = PlatformSession.HashToken(input.RequireString("code", 100));
        var assignmentId = input.RequireId("roleAssignmentId");
        var match = await (from codeRow in db.Context.ScopeAssignmentCodes
            join offering in db.Context.Offerings on codeRow.OfferingId equals offering.Id
            where codeRow.CodeHash == hash
            select new { codeRow.Id, offering.InstitutionId }).SingleOrDefaultAsync();
        if (match is null) throw HttpApi.Invalid("code", "This scope code is invalid.");
        var institution = match.InstitutionId;
        var code = match.Id;
        var scope = await InInstitution(institution, async () =>
        {
            var row = await db.Context.ScopeAssignmentCodes.FromSql($"select * from scope_assignment_codes where id={code} for update")
                .AsTracking().SingleOrDefaultAsync() ?? throw HttpApi.Missing();
            var offeringId = row.OfferingId;
            if (row.UsedAt is not null || row.RevokedAt is not null || row.ExpiresAt < DateTime.UtcNow)
                throw HttpApi.Error(409, "This code has expired or is no longer available.");
            var assignment = await Assignment(assignmentId, userId: actor, active: true);
            var offering = await Offering(institution, offeringId);
            ValidateScope(assignment, offering);
            if (await HasScope(assignmentId, offeringId)) throw HttpApi.Error(409, "This role already has the offering scope.");
            var issuer = row.CreatedById;
            await access.Authorize(issuer, "scope_assignment_code.create", institution, offeringId);
            await Delegate(issuer, assignment.Role.Id, institution, offeringId);
            var result = await GrantScope(null, assignment, offering, code);
            row.UsedAt = row.UpdatedAt = DateTime.UtcNow;
            await db.SaveChanges();
            await access.Audit(actor, institution, "scope_code.redeemed", code, new { scopeAssignmentId = result.Id });
            return result;
        });
        return HttpApi.Data(FlatScope(scope), 201);
    }

    private async Task<Guid[]> VisibleOfferings(Guid actor, Guid institution, string permission)
    {
        await Institution(institution);
        var ids = new List<Guid>();
        foreach (var id in await db.Context.Offerings.Where(row => row.InstitutionId == institution).Select(row => row.Id).ToArrayAsync())
            if (await access.Can(actor, permission, institution, id)) ids.Add(id);
        if (ids.Count == 0 && !await access.Can(actor, permission, institution)) throw HttpApi.Error(403, "Forbidden");
        return ids.ToArray();
    }

    private async Task<RoleRequestRow> FindRoleRequest(Guid id, Guid institution, bool tracking = false)
    {
        var query = RoleRequestRows().Where(row => row.Request.Id == id && row.Request.InstitutionId == institution);
        return await (tracking ? query.AsTracking() : query).SingleOrDefaultAsync() ?? throw HttpApi.Missing();
    }

    private async Task<ScopeRequestRow> FindScopeRequest(Guid id, Guid institution, bool tracking = false)
    {
        var query = ScopeRequestRows().Where(row => row.Request.Id == id && row.Offering.InstitutionId == institution);
        return await (tracking ? query.AsTracking() : query).SingleOrDefaultAsync() ?? throw HttpApi.Missing();
    }

    private async Task CanReview(string status, Guid requester, Guid actor)
    {
        if (status != "PENDING") throw HttpApi.Error(409, "This request has already been processed.");
        if (requester == actor && !await access.IsAdmin(actor)) throw HttpApi.Error(403, "You cannot review your own request.");
    }

    private static object RoleRequestData(RoleRequestRow row)
    {
        var request = row.Request;
        return new
        {
            id = request.Id, userId = request.UserId, institutionId = request.InstitutionId, roleId = request.RoleId,
            status = request.Status, note = request.Note, requestedAt = HttpApi.Iso(request.RequestedAt), processedAt = HttpApi.Iso(request.ProcessedAt),
            processedById = request.ProcessedById, approvedAssignmentId = request.ApprovedAssignmentId,
            createdAt = HttpApi.Iso(request.CreatedAt), updatedAt = HttpApi.Iso(request.UpdatedAt),
            user = new { id = request.UserId, name = row.UserName, email = row.UserEmail }, role = MiniRole(row.Role)
        };
    }

    private static object ScopeRequestData(ScopeRequestRow row)
    {
        var request = row.Request;
        return new
        {
            id = request.Id, roleAssignmentId = request.RoleAssignmentId, offeringId = request.OfferingId,
            status = request.Status, note = request.Note, requestedAt = HttpApi.Iso(request.RequestedAt), processedAt = HttpApi.Iso(request.ProcessedAt),
            processedById = request.ProcessedById, approvedScopeAssignmentId = request.ApprovedScopeAssignmentId,
            createdAt = HttpApi.Iso(request.CreatedAt), updatedAt = HttpApi.Iso(request.UpdatedAt),
            user = new { id = row.UserId, name = row.UserName, email = row.UserEmail }, role = MiniRole(row.Role),
            offering = new
            {
                id = row.Offering.Id, institutionId = row.Offering.InstitutionId, subjectId = row.Offering.SubjectId,
                subjectCode = row.Subject.SubjectCode, subjectName = row.Subject.SubjectName, termId = row.Offering.TermId,
                year = row.Term.Year, session = row.Term.Session
            }
        };
    }

    private static Dictionary<string, object?> CodeData(ScopeAssignmentCode row) => new()
    {
        ["id"] = row.Id, ["offeringId"] = row.OfferingId, ["createdById"] = row.CreatedById,
        ["expiresAt"] = HttpApi.Iso(row.ExpiresAt), ["usedAt"] = HttpApi.Iso(row.UsedAt), ["revokedAt"] = HttpApi.Iso(row.RevokedAt),
        ["revokedById"] = row.RevokedById, ["createdAt"] = HttpApi.Iso(row.CreatedAt), ["updatedAt"] = HttpApi.Iso(row.UpdatedAt)
    };
}
