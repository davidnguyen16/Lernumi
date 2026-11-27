using Lernumi.Api.Academic;
using Lernumi.Api.Infrastructure;
using Lernumi.Api.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Lernumi.Api.Learning;

internal sealed partial class LearningEndpoints
{
    internal async Task<IResult> Attempts()
    {
        var filters = ReadLearningFilters(requireAssessment: true);
        var id = filters.Assessment!.Value;
        var assessment = await FindAssessment(id);
        var offering = await FindOffering(assessment.OfferingId);
        await RequirePublished(assessment, offering);
        await Authorize("attempt.view_own", offering);
        var own = OwnAttempts(id, Actor);
        var total = await own.CountAsync();
        var page = await own.OrderByDescending(row => row.StartAt).ThenByDescending(row => row.Id)
            .Skip(filters.Offset).Take(filters.PerPage).ToListAsync();
        var attempts = new List<object>(page.Count);
        foreach (var attempt in page) attempts.Add(await AttemptData(attempt));
        return HttpApi.Json(new { attempts, meta = filters.Meta(total) });
    }

    internal async Task<IResult> StartAttempt()
    {
        var input = await Body();
        var assessmentId = input.Id("assessmentId", required: true) ?? default;
        var groupId = input.Id("groupId", nullable: true);
        input.Complete();
        var actor = Actor;
        var attempt = await db.Transaction(async () =>
        {
            var assessment = await FindAssessment(assessmentId, writeLock: true);
            var offering = await FindOffering(assessment.OfferingId);
            await RequirePublished(assessment, offering);
            await Authorize("attempt.start", offering);
            await Authorize("attempt.view_own", offering);
            if (assessment.IsGroup)
            {
                if (!groupId.HasValue) throw HttpApi.Invalid("groupId", "Select a group for this assessment.");
                var group = await FindGroup(groupId.Value, writeLock: true);
                EnsureGroupAssessment(group, assessmentId);
                if (!await GroupHasMember(groupId.Value, actor))
                    throw HttpApi.Error(403, "Only group members can start a group attempt.");
                foreach (var member in await GroupMembers(groupId.Value))
                    if (!await EligibleMember(member.UserId, offering))
                        throw HttpApi.Error(409, "Every group member needs active assessment access.");
            }
            else if (groupId.HasValue) throw HttpApi.Invalid("groupId", "Individual assessments cannot use a group.");

            var now = DateTime.UtcNow;
            var created = new AssessmentAttempt
            {
                Id = Guid.CreateVersion7(), UserId = actor, AssessmentId = assessmentId, GroupId = groupId,
                StartAt = now, CreatedAt = now, UpdatedAt = now
            };
            await db.Add(created);
            await context.RequestServices.GetRequiredService<WorkspaceService>().ForAttemptAsync(created.Id);
            return await FindAttempt(created.Id);
        });
        return HttpApi.Json(new { attempt = await AttemptData(attempt) }, 201);
    }

    internal async Task<IResult> ShowAttempt(Guid id)
    {
        var attempt = await FindAttempt(id);
        var (assessment, offering) = await RequireOwnAttempt(attempt);
        var canReplay = await Can("tool_session.replay_own", offering);
        var sessions = canReplay ? await AttemptSessions(id, ascending: false) : [];
        return HttpApi.Json(new
        {
            attempt = await AttemptData(attempt), assessment = await AssessmentData(assessment, offering),
            result = await ResultData(id), sessions = sessions.Select(SessionData), canReplay
        });
    }

    internal async Task<IResult> SubmitAttempt(Guid id)
    {
        await Body();
        var submitAt = await db.Transaction(async () =>
        {
            var attempt = await FindAttempt(id, writeLock: true);
            var (_, offering) = await RequireOwnAttempt(attempt);
            await Authorize("attempt.submit", offering);
            if (attempt.SubmitAt != null) throw HttpApi.Error(409, "This attempt has already been submitted.");
            var now = DateTime.UtcNow;
            if (await db.Context.AssessmentAttempts.Where(row => row.Id == id).ExecuteUpdateAsync(setters => setters
                .SetProperty(row => row.SubmitAt, now).SetProperty(row => row.UpdatedAt, now)) == 0) throw HttpApi.Missing();
            await db.Context.AssignmentWorkSessions.Where(session => session.EndAt == null &&
                db.Context.AssignmentWorkspaces.Any(workspace => workspace.WorkspaceId == session.AssignmentWorkspaceId && workspace.AttemptId == id))
                .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.EndAt, now).SetProperty(row => row.UpdatedAt, now));
            return HttpApi.Iso((await FindAttempt(id)).SubmitAt);
        });
        return HttpApi.Json(new { attempt = new { id, submitAt } });
    }

    private async Task<(Assessment Assessment, OfferingSummary Offering)> RequireOwnAttempt(AssessmentAttempt attempt)
    {
        if (!await OwnsAttempt(attempt)) throw HttpApi.Error(404, "Attempt not found.");
        var assessment = await FindAssessment(attempt.AssessmentId);
        var offering = await FindOffering(assessment.OfferingId);
        await RequirePublished(assessment, offering);
        await Authorize("attempt.view_own", offering);
        return (assessment, offering);
    }

    private async Task<bool> OwnsAttempt(AssessmentAttempt attempt) => attempt.UserId == Actor ||
        (attempt.GroupId is Guid group && await GroupHasMember(group, Actor));

    private async Task<object> AttemptData(AssessmentAttempt attempt)
    {
        var id = attempt.Id;
        var workspace = await (from assignment in db.Context.AssignmentWorkspaces
            join row in db.Context.Workspaces on assignment.WorkspaceId equals row.Id
            where assignment.AttemptId == id
            select new { row.Id, row.Name, row.LastOpenedAt }).FirstOrDefaultAsync();
        var groupId = attempt.GroupId;
        return new
        {
            id, userId = attempt.UserId, assessmentId = attempt.AssessmentId, groupId,
            startAt = HttpApi.Iso(attempt.StartAt), submitAt = HttpApi.Iso(attempt.SubmitAt),
            workspaceId = workspace?.Id,
            workspace = workspace == null ? null : new { id = workspace.Id, name = workspace.Name, lastOpenedAt = HttpApi.Iso(workspace.LastOpenedAt) },
            group = groupId.HasValue ? await GroupData(await FindGroup(groupId.Value)) : null
        };
    }

    private Task<List<SessionSummary>> AttemptSessions(Guid id, bool ascending)
    {
        var query = from workspace in db.Context.AssignmentWorkspaces
            join session in db.Context.AssignmentWorkSessions on workspace.WorkspaceId equals session.AssignmentWorkspaceId
            join tool in db.Context.Tools on session.ToolId equals tool.Id
            where workspace.AttemptId == id
            select new { Session = session, ToolName = tool.Name };
        var ordered = ascending ? query.OrderBy(row => row.Session.StartAt).ThenBy(row => row.Session.Id)
            : query.OrderByDescending(row => row.Session.StartAt);
        return ordered.Select(row => new SessionSummary(row.Session.Id, row.Session.ToolId, row.ToolName, row.Session.ToolVersionId,
            row.Session.StartAt, row.Session.EndAt, db.Context.EventBatches.Count(batch => batch.AssignmentWorkSessionId == row.Session.Id))).ToListAsync();
    }

    private static object SessionData(SessionSummary session) => new
    {
        id = session.Id, toolId = session.ToolId, toolName = session.ToolName,
        toolVersionId = session.ToolVersionId, startedAt = HttpApi.Iso(session.StartAt),
        endedAt = HttpApi.Iso(session.EndAt), eventBatchCount = session.BatchCount
    };

    private sealed record SessionSummary(Guid Id, Guid ToolId, string ToolName, Guid ToolVersionId, DateTime StartAt, DateTime? EndAt, int BatchCount);
}
