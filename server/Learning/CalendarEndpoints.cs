using System.Globalization;
using Lernumi.Api.Academic;
using Lernumi.Api.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Lernumi.Api.Learning;

internal sealed partial class LearningEndpoints
{
    internal async Task<IResult> Calendar()
    {
        var filters = ReadLearningFilters();
        var accessible = await FindOfferings(filters);
        var terms = new Dictionary<Guid, object>();
        var offerings = new List<object>();
        var assessmentIds = new List<Guid>();
        var canSeeAssessments = false;
        foreach (var offering in accessible)
        {
            var id = offering.Id;
            var termId = offering.TermId;
            if (!terms.ContainsKey(termId)) terms.Add(termId, await TermData(offering));
            var assessments = new List<object>();
            if (await Can("assessment.view_published", offering))
            {
                canSeeAssessments = true;
                foreach (var assessment in await PublishedAssessments(id).ToListAsync())
                {
                    assessmentIds.Add(assessment.Id);
                    assessments.Add(new
                    {
                        id = assessment.Id, offeringId = id, name = assessment.Name, weight = assessment.Weight,
                        hurdle = assessment.Hurdle, isGroup = assessment.IsGroup,
                        dueAt = HttpApi.Iso(assessment.DueAt), expectedDue = assessment.ExpectedDue
                    });
                }
            }
            offerings.Add(new
            {
                id, termId, subject = new { code = offering.SubjectCode, name = offering.SubjectName }, assessments
            });
        }
        var actor = Actor;
        var events = await db.Context.CalendarEvents.Where(row => row.UserId == actor).OrderBy(row => row.StartAt).ToListAsync();
        var plans = await db.Context.AssessmentPlans.Where(row => row.UserId == actor && assessmentIds.Contains(row.AssessmentId)).ToListAsync();
        return HttpApi.Json(new
        {
            timeZone = "Australia/Sydney", canSeeAssessments, terms = terms.Values, offerings,
            events = events.Select(EventData), plans = plans.Select(PlanData)
        });
    }

    internal async Task<IResult> Events()
    {
        var input = QueryInput();
        var from = input.Date("from");
        var to = input.Date("to");
        if (to < from) input.Reject("to", "The to field must be a date after or equal to from.");
        input.Complete();
        var actor = Actor;
        var rows = await db.Context.CalendarEvents.Where(row => row.UserId == actor &&
            (!from.HasValue || row.EndAt > from) && (!to.HasValue || row.StartAt < to))
            .OrderBy(row => row.StartAt).ThenBy(row => row.Id).ToListAsync();
        return HttpApi.Json(new { events = rows.Select(EventData) });
    }

    internal async Task<IResult> WriteEvent(Guid? id = null)
    {
        var actor = Actor;
        var input = await Body();
        var required = !HttpMethods.IsPatch(Request.Method);
        var title = input.Text("title", 120, required: required);
        var note = input.Text("note", 2000, nullable: true);
        var start = input.Date("startAt", required: required, explicitOffset: true);
        var end = input.Date("endAt", required: required, explicitOffset: true);
        var offeringId = input.Id("offeringId", nullable: true);
        input.Complete();
        var row = await db.Transaction(async () =>
        {
            var events = db.Context.CalendarEvents;
            var current = id.HasValue
                ? await events.FromSqlInterpolated($"select * from calendar_events where id = {id.Value} and user_id = {actor} for update")
                    .FirstOrDefaultAsync() ?? throw HttpApi.Missing()
                : null;
            var newStart = start ?? current?.StartAt;
            var newEnd = end ?? current?.EndAt;
            if (newEnd <= newStart || (newEnd - newStart)?.TotalHours > 24)
                throw HttpApi.Invalid("endAt", "Events must end after they start and last at most 24 hours.");
            if (offeringId.HasValue) await Authorize("offering.view", await FindOffering(offeringId.Value));

            var now = DateTime.UtcNow;
            if (current == null)
            {
                current = new CalendarEvent
                {
                    Id = Guid.CreateVersion7(), UserId = actor, Title = title!, Note = note, OfferingId = offeringId,
                    StartAt = start!.Value, EndAt = end!.Value, CreatedAt = now, UpdatedAt = now
                };
                await db.Add(current);
            }
            else
            {
                var titleChanged = input.Has("title");
                var noteChanged = input.Has("note");
                var offeringChanged = input.Has("offeringId");
                if (!(titleChanged || noteChanged || offeringChanged || start.HasValue || end.HasValue)) return current;
                var entry = db.Context.Attach(current);
                try
                {
                    if (titleChanged) current.Title = title!;
                    if (noteChanged) current.Note = note;
                    if (offeringChanged) current.OfferingId = offeringId;
                    if (start.HasValue) current.StartAt = start.Value;
                    if (end.HasValue) current.EndAt = end.Value;
                    current.UpdatedAt = now;
                    await db.SaveChanges();
                }
                finally { entry.State = EntityState.Detached; }
            }
            return await events.FirstAsync(row => row.Id == current.Id);
        });
        return HttpApi.Json(new { @event = EventData(row) }, id.HasValue ? 200 : 201);
    }

    internal async Task<IResult> DeleteEvent(Guid id)
    {
        var actor = Actor;
        if (await db.Context.CalendarEvents.Where(row => row.Id == id && row.UserId == actor).ExecuteDeleteAsync() == 0)
            throw HttpApi.Error(404, "Event not found.");
        return Results.NoContent();
    }

    internal async Task<IResult> Plans()
    {
        var actor = Actor;
        var all = await (from plan in db.Context.AssessmentPlans join assessment in db.Context.Assessments on plan.AssessmentId equals assessment.Id
            where plan.UserId == actor && assessment.PublishAt <= DateTime.UtcNow
            select new { Plan = plan, assessment.OfferingId }).ToListAsync();
        var plans = new List<object>();
        foreach (var plan in all)
        {
            var offering = await FindOffering(plan.OfferingId);
            if (await Can("offering.view", offering) && await Can("assessment.view_published", offering))
                plans.Add(PlanData(plan.Plan));
        }
        return HttpApi.Json(new { plans });
    }

    internal async Task<IResult> WritePlan(Guid assessmentId)
    {
        var assessment = await FindAssessment(assessmentId);
        var input = await Body();
        var startDate = CivilDate(input, "startDate");
        var endDate = CivilDate(input, "endDate");
        if (endDate < startDate) input.Reject("endDate", "The end date field must be a date after or equal to start date.");
        input.Complete();
        await RequirePublished(assessment, await FindOffering(assessment.OfferingId));
        var actor = Actor;
        // The unique user/assessment pair also serializes concurrent first writes.
        await db.Execute("""
            insert into assessment_plans (id, user_id, assessment_id, start_date, end_date, created_at, updated_at)
            values (@id, @actor, @assessmentId, @startDate, @endDate, @now, @now)
            on conflict (user_id, assessment_id) do update set start_date = excluded.start_date,
                end_date = excluded.end_date, updated_at = excluded.updated_at
            """, new { id = Guid.CreateVersion7(), actor, assessmentId, startDate, endDate, now = DateTime.UtcNow });
        return HttpApi.Json(new { plan = new { assessmentId, startDate = HttpApi.Iso(startDate), endDate = HttpApi.Iso(endDate) } });
    }

    internal async Task<IResult> DeletePlan(Guid assessmentId)
    {
        await FindAssessment(assessmentId);
        var actor = Actor;
        await db.Context.AssessmentPlans.Where(row => row.UserId == actor && row.AssessmentId == assessmentId).ExecuteDeleteAsync();
        return Results.NoContent();
    }

    private static DateOnly? CivilDate(DomainInput input, string field)
    {
        var value = input.Text(field, 10, required: true);
        if (DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) return date;
        input.Reject(field, $"The {DomainInput.Label(field)} field must match the format Y-m-d.");
        return null;
    }

    private static object EventData(CalendarEvent row) => new
    {
        id = row.Id, title = row.Title, note = row.Note,
        startAt = HttpApi.Iso(row.StartAt), endAt = HttpApi.Iso(row.EndAt), offeringId = row.OfferingId
    };

    private static object PlanData(AssessmentPlan row) => new
    {
        assessmentId = row.AssessmentId, startDate = HttpApi.Iso(row.StartDate), endDate = HttpApi.Iso(row.EndDate)
    };
}
