using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using Lernumi.Api.Access;
using Lernumi.Api.Academic;
using Lernumi.Api.Infrastructure;

namespace Lernumi.Api.Learning;

public static class LearningApi
{
    public static WebApplication MapLearningApi(this WebApplication app)
    {
        var api = app.MapGroup("/api/v1").WithMetadata(new PlatformAuth());
        var me = api.MapGroup("/me");
        Map(me, "GET", "/offerings", handler => handler.Offerings());
        Map(me, "GET", "/offerings/{offering:guid}", handler => handler.Offering(handler.Route("offering")));
        Map(me, "GET", "/assessments/{assessment:guid}", handler => handler.Assessment(handler.Route("assessment")));
        Map(me, "GET", "/attempts", handler => handler.Attempts());
        Map(me, "POST", "/attempts", handler => handler.StartAttempt());
        Map(me, "GET", "/attempts/{attempt:guid}", handler => handler.ShowAttempt(handler.Route("attempt")));
        Map(me, "POST", "/attempts/{attempt:guid}/submit", handler => handler.SubmitAttempt(handler.Route("attempt")));
        var groups = me.MapGroup("/assessments/{assessment:guid}/groups");
        Map(groups, "GET", "", handler => handler.Groups(handler.Route("assessment")));
        Map(groups, "POST", "", handler => handler.WriteGroup(handler.Route("assessment")));
        Map(groups, "GET", "/{group:guid}", handler => handler.Group(handler.Route("assessment"), handler.Route("group")));
        foreach (var method in new[] { "PUT", "PATCH" })
        {
            Map(groups, method, "/{group:guid}", handler => handler.WriteGroup(handler.Route("assessment"), handler.Route("group")));
            Map(me, method, "/calendar-events/{event:guid}", handler => handler.WriteEvent(handler.Route("event")));
        }
        Map(groups, "DELETE", "/{group:guid}", handler => handler.DeleteGroup(handler.Route("assessment"), handler.Route("group")));
        Map(me, "GET", "/calendar", handler => handler.Calendar());
        Map(me, "GET", "/calendar-events", handler => handler.Events());
        Map(me, "POST", "/calendar-events", handler => handler.WriteEvent());
        Map(me, "DELETE", "/calendar-events/{event:guid}", handler => handler.DeleteEvent(handler.Route("event")));
        Map(me, "GET", "/assessment-plans", handler => handler.Plans());
        Map(me, "PUT", "/assessment-plans/{assessment:guid}", handler => handler.WritePlan(handler.Route("assessment")));
        Map(me, "DELETE", "/assessment-plans/{assessment:guid}", handler => handler.DeletePlan(handler.Route("assessment")));

        var institution = api.MapGroup("/institutions/{institution:guid}");
        Map(institution, "GET", "/marking", handler => handler.Marking(handler.Route("institution")));
        var attempt = institution.MapGroup("/attempts/{attempt:guid}");
        Map(attempt, "GET", "", handler => handler.MarkingAttempt(handler.Route("institution"), handler.Route("attempt")));
        Map(attempt, "POST", "/marks", handler => handler.CreateMark(handler.Route("institution"), handler.Route("attempt")));
        Map(attempt, "PATCH", "/marks/{mark:guid}", handler => handler.UpdateMark(handler.Route("institution"), handler.Route("attempt"), handler.Route("mark")));
        Map(attempt, "POST", "/marks/{mark:guid}/submit", handler => handler.SubmitMark(handler.Route("institution"), handler.Route("attempt"), handler.Route("mark")));
        Map(attempt, "PUT", "/result", handler => handler.Finalise(handler.Route("institution"), handler.Route("attempt")));
        Map(attempt, "DELETE", "/result", handler => handler.ClearResult(handler.Route("institution"), handler.Route("attempt")));
        return app;
    }

    private static void Map(RouteGroupBuilder group, string method, string path, Func<LearningEndpoints, Task<IResult>> handler) =>
        group.MapMethods(path, [method], (HttpContext context, Db db, AccessService access) =>
            handler(new LearningEndpoints(context, db, access)));
}

internal sealed partial class LearningEndpoints(HttpContext context, Db db, AccessService access)
{
    private (Guid? Id, bool Valid)? bodyContext;
    private Guid Actor => HttpApi.Actor(context);
    private HttpRequest Request => context.Request;

    internal Guid Route(string key) => Guid.TryParseExact(Request.RouteValues[key]?.ToString(), "D", out var id)
        ? id : throw HttpApi.Missing();

    private (Guid? Id, bool Valid) RoleContext
    {
        get
        {
            if (bodyContext.HasValue) return bodyContext.Value;
            if (!Request.Query.TryGetValue("roleAssignmentId", out var selected) || string.IsNullOrWhiteSpace(selected.ToString()))
                return (null, true);
            return Guid.TryParseExact(selected.ToString().Trim(), "D", out var value) ? (value, true) : (null, false);
        }
    }

    private async Task<DomainInput> Body()
    {
        var body = await HttpApi.Body(Request);
        if (body.Has("roleAssignmentId"))
        {
            var raw = body.Raw("roleAssignmentId");
            var role = body.String("roleAssignmentId");
            bodyContext = raw.ValueKind == JsonValueKind.Null || (raw.ValueKind == JsonValueKind.String && role == null)
                ? (null, true) : Guid.TryParseExact(role, "D", out var value) ? (value, true) : (null, false);
        }
        return new(body);
    }

    private Task<bool> Can(string permission, OfferingSummary offering, Guid? user = null)
    {
        var (role, valid) = user.HasValue ? (null, true) : RoleContext;
        return valid ? access.Can(user ?? Actor, permission, offering.InstitutionId, offering.Id, role)
            : Task.FromResult(false);
    }

    private async Task Authorize(string permission, OfferingSummary offering)
    {
        if (!await Can(permission, offering))
            throw HttpApi.Error(403, "This role cannot perform that action in this offering.");
    }

    private IQueryable<OfferingSummary> OfferingQuery =>
        from offering in db.Context.Offerings
        join institution in db.Context.Institutions on offering.InstitutionId equals institution.Id
        join subject in db.Context.Subjects on offering.SubjectId equals subject.Id
        join term in db.Context.StudyTerms on offering.TermId equals term.Id
        select new OfferingSummary
        {
            Id = offering.Id, InstitutionId = institution.Id, InstitutionName = institution.Name,
            SubjectId = subject.Id, SubjectCode = subject.SubjectCode, SubjectName = subject.SubjectName,
            SubjectDescription = subject.SubjectDescription, TermId = term.Id, Year = term.Year, Session = term.Session
        };

    private async Task<OfferingSummary> FindOffering(Guid id) =>
        await OfferingQuery.FirstOrDefaultAsync(row => row.Id == id) ?? throw HttpApi.Missing();

    private async Task<Assessment> FindAssessment(Guid id, bool writeLock = false)
    {
        var query = db.Context.Assessments;
        return (writeLock
            ? await query.FromSqlInterpolated($"select * from assessments where id = {id} for update").FirstOrDefaultAsync()
            : await query.FirstOrDefaultAsync(row => row.Id == id)) ?? throw HttpApi.Missing();
    }

    private async Task<AssessmentAttempt> FindAttempt(Guid id, bool writeLock = false)
    {
        var query = db.Context.AssessmentAttempts;
        return (writeLock
            ? await query.FromSqlInterpolated($"select * from assessment_attempts where id = {id} for update").FirstOrDefaultAsync()
            : await query.FirstOrDefaultAsync(row => row.Id == id)) ?? throw HttpApi.Missing();
    }

    private async Task FindInstitution(Guid id)
    {
        if (!await db.Context.Institutions.AnyAsync(row => row.Id == id)) throw HttpApi.Missing();
    }

    private static bool Published(Assessment assessment) =>
        assessment.PublishAt is DateTime publishAt && publishAt <= DateTime.UtcNow;

    private async Task RequirePublished(Assessment assessment, OfferingSummary offering)
    {
        if (!Published(assessment) || !await Can("offering.view", offering) || !await Can("assessment.view_published", offering))
            throw HttpApi.Error(404, "Assessment not found.");
    }

    private async Task<List<OfferingSummary>> FindOfferings(LearningFilters filters, Guid? institution = null, bool learning = true)
    {
        var institutionId = institution ?? (learning ? filters.Institution : null);
        var search = learning && filters.Search != null ? Db.ContainsPattern(filters.Search) : null;
        var rows = await OfferingQuery.Where(row => (!institutionId.HasValue || row.InstitutionId == institutionId) &&
            (!filters.Term.HasValue || row.TermId == filters.Term) && (!filters.Subject.HasValue || row.SubjectId == filters.Subject) &&
            (search == null || EF.Functions.ILike(row.SubjectCode, search, "\\") || EF.Functions.ILike(row.SubjectName, search, "\\")))
            .OrderBy(row => row.Id).ToListAsync();
        if (!learning) return rows;
        var accessible = new List<OfferingSummary>();
        foreach (var row in rows)
            if (await Can("offering.view", row)) accessible.Add(row);
        return accessible;
    }

    internal async Task<IResult> Offerings()
    {
        var filters = ReadLearningFilters();
        var all = await FindOfferings(filters);
        var offerings = new List<object>();
        foreach (var row in all.Skip(filters.Offset).Take(filters.PerPage))
            offerings.Add(await OfferingData(row));
        return HttpApi.Json(new { offerings, meta = filters.Meta(all.Count) });
    }

    internal async Task<IResult> Offering(Guid id)
    {
        var row = await FindOffering(id);
        await Authorize("offering.view", row);
        return HttpApi.Json(new { offering = await OfferingData(row, withAssessments: true) });
    }

    internal async Task<IResult> Assessment(Guid id)
    {
        var row = await FindAssessment(id);
        var offering = await FindOffering(row.OfferingId);
        await RequirePublished(row, offering);
        var data = await AssessmentData(row, offering);
        data["tools"] = await (from allowed in db.Context.AssessmentAllowedTools
            join tool in db.Context.Tools on allowed.ToolId equals tool.Id
            where allowed.AssessmentId == id
            select new { id = tool.Id, code = tool.Code, name = tool.Name, description = tool.Description }).ToListAsync();
        return HttpApi.Json(new { assessment = data });
    }

    private IQueryable<Assessment> PublishedAssessments(Guid offeringId) =>
        db.Context.Assessments.Where(row => row.OfferingId == offeringId && row.PublishAt <= DateTime.UtcNow);

    private async Task<Dictionary<string, object?>> OfferingData(OfferingSummary offering, bool withAssessments = false)
    {
        var canView = await Can("assessment.view_published", offering);
        var id = offering.Id;
        var published = canView ? await PublishedAssessments(id).ToListAsync() : [];
        var data = new Dictionary<string, object?>
        {
            ["id"] = id,
            ["institution"] = new { id = offering.InstitutionId, name = offering.InstitutionName },
            ["subject"] = new
            {
                id = offering.SubjectId, code = offering.SubjectCode, name = offering.SubjectName,
                description = offering.SubjectDescription
            },
            ["term"] = await TermData(offering),
            ["publishedAssessmentCount"] = canView ? published.Count : (int?)null
        };
        if (withAssessments)
        {
            var assessments = new List<object>();
            foreach (var assessment in published) assessments.Add(await AssessmentData(assessment, offering, withOffering: false));
            data["assessments"] = canView ? assessments : null;
        }
        return data;
    }

    private async Task<Dictionary<string, object?>> AssessmentData(Assessment assessment, OfferingSummary offering, bool withOffering = true)
    {
        var canView = await Can("attempt.view_own", offering);
        var data = new Dictionary<string, object?>
        {
            ["id"] = assessment.Id,
            ["name"] = assessment.Name,
            ["description"] = assessment.Description,
            ["weight"] = assessment.Weight,
            ["hurdle"] = assessment.Hurdle,
            ["isGroup"] = assessment.IsGroup,
            ["publishAt"] = HttpApi.Iso(assessment.PublishAt),
            ["dueAt"] = HttpApi.Iso(assessment.DueAt),
            ["expectedDue"] = assessment.ExpectedDue,
            ["ownAttemptCount"] = canView ? await OwnAttempts(assessment.Id, Actor).CountAsync() : (int?)null
        };
        if (withOffering) data["offering"] = await OfferingData(offering);
        return data;
    }

    private IQueryable<AssessmentAttempt> OwnAttempts(Guid assessmentId, Guid userId) =>
        db.Context.AssessmentAttempts.Where(attempt => attempt.AssessmentId == assessmentId &&
            (attempt.UserId == userId || db.Context.AssessmentGroupMembers.Any(member => member.GroupId == attempt.GroupId && member.UserId == userId)));

    private async Task<object> TermData(OfferingSummary offering) => new
    {
        id = offering.TermId, year = offering.Year, session = offering.Session,
        periods = (await Periods(offering.TermId)).Select(period => new
        {
            id = period.Id, name = period.Name, type = period.Type,
            startAt = HttpApi.Iso(period.StartAt), endAt = HttpApi.Iso(period.EndAt)
        })
    };

    private Task<List<StudyTermPeriod>> Periods(Guid id) => db.Context.StudyTermPeriods.Where(row => row.StudyTermId == id)
        .OrderBy(row => row.StartAt).ThenBy(row => row.Id).ToListAsync();

    private sealed record OfferingSummary
    {
        public Guid Id { get; init; }
        public Guid InstitutionId { get; init; }
        public required string InstitutionName { get; init; }
        public Guid SubjectId { get; init; }
        public required string SubjectCode { get; init; }
        public required string SubjectName { get; init; }
        public string? SubjectDescription { get; init; }
        public Guid TermId { get; init; }
        public short Year { get; init; }
        public short Session { get; init; }
    }

    private DomainInput QueryInput() => new(JsonSerializer.SerializeToElement(Request.Query.ToDictionary(
        pair => pair.Key, object? (pair) => pair.Value.Count == 1 ? pair.Value.ToString() : pair.Value.ToArray())));

    private LearningFilters ReadLearningFilters(bool requireAssessment = false)
    {
        var input = QueryInput();
        input.Id("roleAssignmentId", nullable: true);
        var institution = input.Id("institutionId", nullable: true);
        var term = input.Id("termId", nullable: true);
        var subject = input.Id("subjectId", nullable: true);
        var assessment = input.Id("assessmentId", required: requireAssessment, nullable: !requireAssessment);
        var student = input.Id("studentId", nullable: true);
        var search = input.Text("search", 200, nullable: true);
        var page = input.Integer("page", 1, int.MaxValue) ?? 1;
        var perPage = input.Integer("perPage", 1, 100) ?? 15;
        input.Complete();
        return new(institution, term, subject, assessment, student, search, page, perPage);
    }

    private readonly record struct LearningFilters(Guid? Institution, Guid? Term, Guid? Subject, Guid? Assessment, Guid? Student,
        string? Search, int Page, int PerPage)
    {
        public int Offset => (int)Math.Min(int.MaxValue, ((long)Page - 1) * PerPage);
        public object Meta(int total) => new
        {
            current_page = Page, per_page = PerPage, total, last_page = Math.Max(1, (int)Math.Ceiling(total / (double)PerPage))
        };
    }
}
