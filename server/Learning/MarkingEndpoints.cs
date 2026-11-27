using System.Globalization;
using Lernumi.Api.Academic;
using Lernumi.Api.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Lernumi.Api.Learning;

internal sealed partial class LearningEndpoints
{
    private static readonly string[] StaffPermissions =
        ["attempt.view_all", "attempt.mark", "attempt.result.finalize", "tool_session.replay_all"];

    internal async Task<IResult> Marking(Guid institutionId)
    {
        await FindInstitution(institutionId);
        var filters = ReadLearningFilters();
        var offerings = await FindOfferings(filters, institution: institutionId, learning: false);
        var terms = new Dictionary<Guid, MarkingTerm>();
        foreach (var offering in offerings)
        {
            var staff = await IsMarkingStaff(offering);
            if (!staff && !await Can("assessment.view", offering)) continue;
            var offeringId = offering.Id;
            var termId = offering.TermId;
            if (!terms.TryGetValue(termId, out var term))
            {
                var now = DateTime.UtcNow;
                var current = await db.Context.StudyTermPeriods.AnyAsync(p => p.StudyTermId == termId && p.StartAt <= now && p.EndAt >= now);
                term = new(termId, offering.Year, offering.Session, current);
                terms.Add(termId, term);
            }
            term.Subjects.Add(new
            {
                id = offering.SubjectId, offeringId, code = offering.SubjectCode, name = offering.SubjectName,
                assessmentCount = await db.Context.Assessments.CountAsync(row => row.OfferingId == offeringId),
                students = staff ? await MarkingStudents(offeringId, filters) : []
            });
        }
        if (terms.Count == 0 && !await access.IsAdmin(Actor))
            throw HttpApi.Error(403, "This role cannot browse marking in this institution.");
        return HttpApi.Json(new { terms = terms.Values });
    }

    private async Task<List<MarkingStudent>> MarkingStudents(Guid offeringId, LearningFilters filters)
    {
        var actor = Actor;
        var assessmentId = filters.Assessment;
        var student = filters.Student;
        var data = db.Context;
        var attempts = await (from attempt in data.AssessmentAttempts
            join assessment in data.Assessments on attempt.AssessmentId equals assessment.Id
            join user in data.Users on attempt.UserId equals user.Id
            join result in data.AssessmentAttemptResults on attempt.Id equals result.AttemptId into results
            from result in results.DefaultIfEmpty()
            join officialMark in data.AssessmentAttemptMarks on result.MarkId equals officialMark.Id into officialMarks
            from officialMark in officialMarks.DefaultIfEmpty()
            where assessment.OfferingId == offeringId && (!assessmentId.HasValue || attempt.AssessmentId == assessmentId) &&
                (!student.HasValue || attempt.UserId == student || data.AssessmentGroupMembers.Any(member => member.GroupId == attempt.GroupId && member.UserId == student))
            orderby attempt.StartAt descending, attempt.Id descending
            select new
            {
                Attempt = attempt, AssessmentName = assessment.Name, StudentName = user.Name, StudentEmail = user.Email,
                MarkCount = data.AssessmentAttemptMarks.Count(mark => mark.AttemptId == attempt.Id && mark.Status != "DRAFT"),
                HasDraft = data.AssessmentAttemptMarks.Any(mark => mark.AttemptId == attempt.Id && mark.Status == "DRAFT" && mark.MarkedById == actor),
                OfficialScore = officialMark.Score, OfficialScale = (decimal?)officialMark.OutOf
            }).ToListAsync();
        var students = new Dictionary<Guid, MarkingStudent>();
        foreach (var row in attempts)
        {
            var attempt = row.Attempt;
            var groupId = attempt.GroupId;
            var owners = new List<(Guid Id, string? Name, string? Email)>();
            if (groupId.HasValue)
                owners.AddRange((await GroupMembers(groupId.Value)).Select(member => (member.UserId, (string?)member.Name, (string?)member.Email)));
            else owners.Add((attempt.UserId, row.StudentName, row.StudentEmail));
            var officialScore = row.OfficialScore is null ? null : $"{Scale(row.OfficialScore)} / {Scale(row.OfficialScale)}";
            var overview = new
            {
                id = attempt.Id, assessmentId = attempt.AssessmentId, assessmentName = row.AssessmentName,
                startedAt = HttpApi.Iso(attempt.StartAt), submitted = attempt.SubmitAt != null, groupId,
                markCount = row.MarkCount, hasDraft = row.HasDraft, officialScore
            };
            foreach (var owner in owners)
            {
                if (!students.TryGetValue(owner.Id, out var value))
                {
                    value = new(owner.Id, owner.Name, owner.Email);
                    students.Add(owner.Id, value);
                }
                value.Attempts.Add(overview);
            }
        }
        return students.Values.ToList();
    }

    internal async Task<IResult> MarkingAttempt(Guid institutionId, Guid id)
    {
        await FindInstitution(institutionId);
        var (attempt, assessment, offering) = await AttemptInInstitution(institutionId, id);
        if (!await IsMarkingStaff(offering)) throw HttpApi.Error(403, "This role cannot inspect this attempt.");
        var student = await db.Context.Users.Where(user => user.Id == attempt.UserId)
            .Select(user => new { id = user.Id, displayName = user.Name, email = user.Email }).SingleAsync();
        var actor = Actor;
        var marks = await MarkQuery.Where(row => row.Mark.AttemptId == id && (row.Mark.Status != "DRAFT" || row.Mark.MarkedById == actor)).ToListAsync();
        var canReplay = await Can("tool_session.replay_all", offering);
        var sessions = canReplay ? await AttemptSessions(id, ascending: true) : [];
        var flags = new List<object>();
        var submitAt = attempt.SubmitAt;
        var dueAt = assessment.DueAt;
        if (canReplay && submitAt > dueAt)
            flags.Add(new { key = "submitted-after-due", severity = "NOTICE", label = "Submitted after the due time",
                detail = "The recorded submission time is later than the assessment due time.", at = HttpApi.Iso(submitAt) });
        if (canReplay && submitAt.HasValue && sessions.Count == 0)
            flags.Add(new { key = "no-recorded-session", severity = "NOTICE", label = "No recorded tool session",
                detail = "This attempt has no recorded assignment tool session.", at = HttpApi.Iso(submitAt) });
        var latest = sessions.LastOrDefault();
        return HttpApi.Json(new
        {
            attempt = await AttemptData(attempt), assessment = await AssessmentData(assessment, offering), student,
            marks = marks.Select(MarkData), result = await ResultData(id), flags, sessions = sessions.Select(SessionData),
            replay = latest == null ? null : new
            {
                workSessionId = latest.Id, toolId = latest.ToolId, toolName = latest.ToolName, toolVersionId = latest.ToolVersionId
            },
            canViewMarks = true, canReplay,
            canMark = submitAt.HasValue && !await OwnsAttempt(attempt) && await Can("attempt.mark", offering),
            canFinalise = await Can("attempt.result.finalize", offering)
        });
    }

    internal async Task<IResult> CreateMark(Guid institutionId, Guid id)
    {
        await FindInstitution(institutionId);
        await Body();
        var actor = Actor;
        var (markId, created) = await db.Transaction(async () =>
        {
            await RequireMarkAccess(institutionId, id);
            var marks = db.Context.AssessmentAttemptMarks.Where(mark => mark.AttemptId == id && mark.MarkedById == actor);
            var existing = await marks.Where(mark => mark.Status == "DRAFT").Select(mark => (Guid?)mark.Id).FirstOrDefaultAsync();
            if (existing.HasValue) return (existing.Value, false);
            var previous = await marks.Where(mark => mark.Status == "SUBMITTED" || mark.Status == "SUPERSEDED")
                .OrderByDescending(mark => mark.SubmittedAt).ThenByDescending(mark => mark.CreatedAt).Select(mark => (Guid?)mark.Id).FirstOrDefaultAsync();
            var now = DateTime.UtcNow;
            var draft = new AssessmentAttemptMark
            {
                Id = Guid.CreateVersion7(), AttemptId = id, MarkedById = actor, SupersedesMarkId = previous,
                OutOf = 100m, Status = "DRAFT", CreatedAt = now, UpdatedAt = now
            };
            await db.Add(draft);
            return (draft.Id, true);
        });
        return HttpApi.Json(new { mark = await FindMarkData(markId) }, created ? 201 : 200);
    }

    internal async Task<IResult> UpdateMark(Guid institutionId, Guid id, Guid markId)
    {
        await FindInstitution(institutionId);
        await FindAttempt(id);
        var input = await Body();
        var score = input.Decimal("score", 0, 1000000, nullable: true);
        var outOf = input.Decimal("outOf", 0, 1000000, exclusiveMin: true);
        var feedback = input.Text("feedback", 10000, nullable: true);
        if (!(input.Has("score") || input.Has("outOf") || input.Has("feedback")))
            input.Reject("score", "Provide a score, scale, or feedback.");
        input.Complete();
        await db.Transaction(async () =>
        {
            await RequireMarkAccess(institutionId, id);
            var draft = await DraftForUpdate(id, markId);
            var adjustedScore = input.Has("score") ? score : draft.Score;
            if (adjustedScore > (outOf ?? draft.OutOf))
                throw HttpApi.Invalid("score", "Score cannot exceed the maximum mark.");
            var entry = db.Context.Attach(draft);
            try
            {
                draft.Score = adjustedScore;
                if (outOf.HasValue) draft.OutOf = outOf.Value;
                if (input.Has("feedback")) draft.Feedback = feedback;
                draft.UpdatedAt = DateTime.UtcNow;
                await db.SaveChanges();
            }
            finally { entry.State = EntityState.Detached; }
        });
        return HttpApi.Json(new { mark = await FindMarkData(markId) });
    }

    internal async Task<IResult> SubmitMark(Guid institutionId, Guid id, Guid markId)
    {
        await FindInstitution(institutionId);
        await Body();
        await db.Transaction(async () =>
        {
            await RequireMarkAccess(institutionId, id);
            var draft = await DraftForUpdate(id, markId);
            if (draft.Score == null) throw HttpApi.Invalid("score", "Enter a score before submitting.");
            var previous = draft.SupersedesMarkId;
            var now = DateTime.UtcNow;
            var marks = db.Context.AssessmentAttemptMarks;
            if (previous.HasValue) await marks.Where(mark => mark.Id == previous && mark.AttemptId == id && mark.Status == "SUBMITTED")
                .ExecuteUpdateAsync(setters => setters.SetProperty(mark => mark.Status, "SUPERSEDED").SetProperty(mark => mark.UpdatedAt, now));
            await marks.Where(mark => mark.Id == markId).ExecuteUpdateAsync(setters => setters.SetProperty(mark => mark.Status, "SUBMITTED")
                .SetProperty(mark => mark.SubmittedAt, now).SetProperty(mark => mark.UpdatedAt, now));
        });
        return HttpApi.Json(new { mark = await FindMarkData(markId) });
    }

    internal async Task<IResult> Finalise(Guid institutionId, Guid id)
    {
        await FindInstitution(institutionId);
        await FindAttempt(id);
        var input = await Body();
        var markId = input.Id("markId", required: true);
        var note = input.Text("note", 10000, nullable: true);
        input.Complete();
        var actor = Actor;
        await db.Transaction(async () =>
        {
            var (attempt, _, offering) = await AttemptInInstitution(institutionId, id, writeLock: true);
            await Authorize("attempt.result.finalize", offering);
            if (await OwnsAttempt(attempt)) throw HttpApi.Error(403, "You cannot finalise your own result.");
            if (attempt.SubmitAt == null) throw HttpApi.Error(409, "Submit the attempt before finalising a result.");
            if (!await db.Context.AssessmentAttemptMarks.AnyAsync(mark => mark.Id == markId && mark.AttemptId == id && mark.Status == "SUBMITTED"))
                throw HttpApi.Invalid("markId", "Select a submitted mark belonging to this attempt.");
            var now = DateTime.UtcNow;
            await db.Execute("""
                insert into assessment_attempt_results (attempt_id, mark_id, finalised_by_id, finalised_at, note, created_at, updated_at)
                values (@id, @markId, @actor, @now, @note, @now, @now)
                on conflict (attempt_id) do update set mark_id = excluded.mark_id, finalised_by_id = excluded.finalised_by_id,
                    finalised_at = excluded.finalised_at, note = excluded.note, updated_at = excluded.updated_at
                """, new { id, markId, actor, now, note });
        });
        return HttpApi.Json(new { result = await ResultData(id) });
    }

    internal async Task<IResult> ClearResult(Guid institutionId, Guid id)
    {
        await FindInstitution(institutionId);
        await Body();
        await db.Transaction(async () =>
        {
            var (attempt, _, offering) = await AttemptInInstitution(institutionId, id, writeLock: true);
            await Authorize("attempt.result.finalize", offering);
            if (await OwnsAttempt(attempt)) throw HttpApi.Error(403, "You cannot change your own result.");
            await db.Context.AssessmentAttemptResults.Where(result => result.AttemptId == id).ExecuteDeleteAsync();
        });
        return Results.NoContent();
    }

    private async Task<(AssessmentAttempt Attempt, Assessment Assessment, OfferingSummary Offering)> AttemptInInstitution(Guid institutionId, Guid id, bool writeLock = false)
    {
        var attempt = await FindAttempt(id, writeLock);
        var assessment = await FindAssessment(attempt.AssessmentId);
        var offering = await FindOffering(assessment.OfferingId);
        if (offering.InstitutionId != institutionId) throw HttpApi.Error(404, "Attempt not found.");
        return (attempt, assessment, offering);
    }

    private async Task<bool> IsMarkingStaff(OfferingSummary offering)
    {
        foreach (var permission in StaffPermissions)
            if (await Can(permission, offering)) return true;
        return false;
    }

    private async Task RequireMarkAccess(Guid institutionId, Guid id)
    {
        var (attempt, _, offering) = await AttemptInInstitution(institutionId, id, writeLock: true);
        await Authorize("attempt.mark", offering);
        if (await OwnsAttempt(attempt)) throw HttpApi.Error(403, "You cannot mark your own attempt.");
        if (attempt.SubmitAt == null) throw HttpApi.Error(409, "Only submitted attempts can be marked.");
    }

    private async Task<AssessmentAttemptMark> DraftForUpdate(Guid id, Guid markId)
    {
        var actor = Actor;
        return await db.Context.AssessmentAttemptMarks.FromSqlInterpolated($"""
            select * from assessment_attempt_marks
            where id = {markId} and attempt_id = {id} and marked_by_id = {actor} and status = 'DRAFT' for update
            """).FirstOrDefaultAsync() ?? throw HttpApi.Missing();
    }

    private async Task<object> FindMarkData(Guid id) => MarkData(
        await MarkQuery.FirstOrDefaultAsync(row => row.Mark.Id == id) ?? throw HttpApi.Missing());

    private IQueryable<MarkSummary> MarkQuery =>
        from mark in db.Context.AssessmentAttemptMarks join user in db.Context.Users on mark.MarkedById equals user.Id
        select new MarkSummary
        {
            Mark = mark, MarkerName = user.Name, MarkerEmail = user.Email,
            Official = db.Context.AssessmentAttemptResults.Any(result => result.AttemptId == mark.AttemptId && result.MarkId == mark.Id)
        };

    private object MarkData(MarkSummary row) => new
    {
        id = row.Mark.Id, attemptId = row.Mark.AttemptId, markedById = row.Mark.MarkedById,
        markerName = row.MarkerName, markerEmail = row.MarkerEmail,
        score = Scale(row.Mark.Score), outOf = Scale(row.Mark.OutOf), feedback = row.Mark.Feedback,
        status = row.Mark.Status, supersedesMarkId = row.Mark.SupersedesMarkId,
        createdAt = HttpApi.Iso(row.Mark.CreatedAt), updatedAt = HttpApi.Iso(row.Mark.UpdatedAt),
        submittedAt = HttpApi.Iso(row.Mark.SubmittedAt), official = row.Official, own = row.Mark.MarkedById == Actor
    };

    private async Task<object?> ResultData(Guid id)
    {
        var row = await db.Context.AssessmentAttemptResults.FirstOrDefaultAsync(result => result.AttemptId == id);
        return row == null ? null : new
        {
            attemptId = id, markId = row.MarkId, finalisedById = row.FinalisedById, finalisedAt = HttpApi.Iso(row.FinalisedAt),
            note = row.Note, mark = await FindMarkData(row.MarkId)
        };
    }

    private static string? Scale(decimal? amount) => amount?.ToString("0.00", CultureInfo.InvariantCulture);

    private sealed record MarkSummary
    {
        public required AssessmentAttemptMark Mark { get; init; }
        public required string MarkerName { get; init; }
        public required string MarkerEmail { get; init; }
        public bool Official { get; init; }
    }

    private sealed record MarkingTerm(Guid Id, int Year, int Session, bool Current)
    {
        public string Label => $"{Year} · Session {Session}";
        public string? PeriodLabel => null;
        public List<object> Subjects { get; } = [];
    }

    private sealed record MarkingStudent(Guid Id, string? DisplayName, string? Email)
    {
        public List<object> Attempts { get; } = [];
    }
}
