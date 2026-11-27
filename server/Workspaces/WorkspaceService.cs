using Lernumi.Api.Access;
using Lernumi.Api.Infrastructure;
using Lernumi.Api.Tools;
using Microsoft.EntityFrameworkCore;

namespace Lernumi.Api.Workspaces;

public sealed class WorkspaceService(Db db, AccessService access)
{
    private IQueryable<WorkspaceView> Workspaces =>
        from workspace in db.Context.Workspaces
        join owner in db.Context.PersonalWorkspaces on workspace.Id equals owner.WorkspaceId into owners
        from owner in owners.DefaultIfEmpty()
        join assignment in db.Context.AssignmentWorkspaces on workspace.Id equals assignment.WorkspaceId into assignments
        from assignment in assignments.DefaultIfEmpty()
        join attempt in db.Context.AssessmentAttempts on assignment.AttemptId equals attempt.Id into attempts
        from attempt in attempts.DefaultIfEmpty()
        join assessment in db.Context.Assessments on attempt.AssessmentId equals assessment.Id into assessments
        from assessment in assessments.DefaultIfEmpty()
        join offering in db.Context.Offerings on assessment.OfferingId equals offering.Id into offerings
        from offering in offerings.DefaultIfEmpty()
        select new WorkspaceView
        {
            Workspace = workspace,
            PersonalOwner = (Guid?)owner.UserId, AttemptId = (Guid?)attempt.Id, AttemptUserId = (Guid?)attempt.UserId,
            GroupId = attempt.GroupId, SubmitAt = attempt.SubmitAt, AssessmentId = (Guid?)attempt.AssessmentId,
            AssessmentName = assessment.Name, OfferingId = (Guid?)assessment.OfferingId, InstitutionId = (Guid?)offering.InstitutionId,
            DocumentCount = db.Context.Documents.LongCount(document => document.WorkspaceId == workspace.Id)
        };

    public async Task<WorkspaceView> Get(Guid id) => await Workspaces.SingleOrDefaultAsync(row => row.Workspace.Id == id)
        ?? throw HttpApi.Missing();

    public async Task<(List<WorkspaceView> Rows, int Total)> List(Guid userId, string? search, int page, int perPage)
    {
        var offeringIds = await access.OfferingIds(userId, "attempt.view_own");
        var query = Workspaces.Where(row => row.PersonalOwner == userId ||
            (row.OfferingId.HasValue && offeringIds.Contains(row.OfferingId.Value) &&
                (row.AttemptUserId == userId || db.Context.AssessmentGroupMembers.Any(member => member.GroupId == row.GroupId && member.UserId == userId))));
        if (search is not null)
        {
            var pattern = Db.ContainsPattern(search);
            query = query.Where(row => EF.Functions.ILike(row.Workspace.Name, pattern, "\\"));
        }
        var total = await query.CountAsync();
        var offset = ((long)page - 1) * perPage;
        if (offset >= total) return ([], total);
        var rows = await query.OrderByDescending(row => row.Workspace.LastOpenedAt == null)
            .ThenByDescending(row => row.Workspace.LastOpenedAt).ThenBy(row => row.Workspace.Id)
            .Skip((int)offset).Take(perPage).ToListAsync();
        return (rows, total);
    }

    public Task<Guid> ForAttemptAsync(Guid attemptId) => db.Transaction(async () =>
    {
        var attempt = await db.One("""
            select a.id, s.name from assessment_attempts a join assessments s on s.id = a.assessment_id
            where a.id = @attemptId for update of a
            """, new { attemptId }) ?? throw HttpApi.Missing();
        var existing = await db.Context.AssignmentWorkspaces.SingleOrDefaultAsync(row => row.AttemptId == attemptId);
        if (existing is not null) return existing.WorkspaceId;
        var name = string.Concat(attempt.Str("name")!.EnumerateRunes().Take(120));
        var id = await Create(name);
        await db.Add(new AssignmentWorkspace { WorkspaceId = id, AttemptId = attemptId });
        return id;
    });

    public Task<Guid> CreatePersonal(Guid userId, string name) => db.Transaction(async () =>
    {
        var id = await Create(name);
        await db.Add(new PersonalWorkspace { WorkspaceId = id, UserId = userId });
        return id;
    });

    private async Task<Guid> Create(string name)
    {
        var id = Guid.CreateVersion7();
        var now = DateTime.UtcNow;
        await db.Add(new Workspace { Id = id, Name = name, LastOpenedAt = now, CreatedAt = now, UpdatedAt = now });
        return id;
    }

    internal Task<int> Touch(Guid id) => db.Context.Workspaces.Where(workspace => workspace.Id == id)
        .ExecuteUpdateAsync(setters => setters.SetProperty(workspace => workspace.LastOpenedAt, DateTime.UtcNow)
            .SetProperty(workspace => workspace.UpdatedAt, DateTime.UtcNow));

    public async Task Authorize(Guid userId, WorkspaceView workspace, bool write = false)
    {
        if (workspace.PersonalOwner is { } personalOwner)
        {
            if (personalOwner != userId) throw HttpApi.Missing();
            return;
        }

        if (workspace.AttemptId is null) throw HttpApi.Missing();
        var owner = await IsAttemptOwner(userId, workspace.AttemptUserId, workspace.GroupId);
        string[] permissions = owner
            ? ["attempt.view_own"]
            : ["attempt.view_all", "attempt.mark", "attempt.result.finalize", "tool_session.replay_all"];
        foreach (var permission in permissions)
        {
            if (!await access.Can(userId, permission, workspace.InstitutionId.GetValueOrDefault(), workspace.OfferingId.GetValueOrDefault())) continue;
            if (write && (!owner || workspace.SubmitAt is not null))
            {
                throw new ToolApiException("WORKSPACE_READ_ONLY", "This assessment workspace is read-only.", 403);
            }
            return;
        }
        throw HttpApi.Missing();
    }

    public async Task<bool> IsAttemptOwner(Guid userId, Guid? owner, Guid? groupId)
    {
        if (owner == userId) return true;
        return groupId.HasValue && await db.Context.AssessmentGroupMembers
            .AnyAsync(member => member.GroupId == groupId && member.UserId == userId);
    }

    public async Task<object> Resource(Guid userId, WorkspaceView row)
    {
        var submitted = row.SubmitAt is not null;
        var attemptId = row.AttemptId;
        return new
        {
            row.Workspace.Id, row.Workspace.Name, row.Kind, row.DocumentCount,
            createdAt = HttpApi.Iso(row.Workspace.CreatedAt),
            updatedAt = HttpApi.Iso(row.Workspace.UpdatedAt),
            lastOpenedAt = HttpApi.Iso(row.Workspace.LastOpenedAt),
            submitted,
            readOnly = attemptId.HasValue && (submitted || !await IsAttemptOwner(userId, row.AttemptUserId, row.GroupId)),
            attempt = attemptId is { } id ? new
            {
                id,
                assessmentId = row.AssessmentId.GetValueOrDefault(), row.AssessmentName,
                submitAt = HttpApi.Iso(row.SubmitAt),
                offeringId = row.OfferingId.GetValueOrDefault()
            } : null
        };
    }
}

public sealed class WorkspaceView
{
    public required Workspace Workspace { get; init; }
    public Guid? PersonalOwner { get; init; }
    public Guid? AttemptId { get; init; }
    public Guid? AttemptUserId { get; init; }
    public Guid? GroupId { get; init; }
    public DateTime? SubmitAt { get; init; }
    public Guid? AssessmentId { get; init; }
    public string? AssessmentName { get; init; }
    public Guid? OfferingId { get; init; }
    public Guid? InstitutionId { get; init; }
    public long DocumentCount { get; init; }
    public string Kind => PersonalOwner is null ? "ASSIGNMENT" : "PERSONAL";
}
