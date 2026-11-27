using Lernumi.Api.Infrastructure;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Lernumi.Api.Academic;

internal sealed partial class AcademicEndpoints
{
    private bool Partial => HttpMethods.IsPatch(Request.Method);
    private bool Replace => HttpMethods.IsPut(Request.Method);

    private async Task<Institution> WriteInstitution(DomainInput input, Guid? id)
    {
        var name = input.Text("name", 200, required: !Partial);
        var website = input.Text("website", 2048, nullable: true);
        if (website != null && (!Uri.TryCreate(website, UriKind.Absolute, out var url) ||
            url.Scheme is not ("http" or "https") || url.Host.Length == 0))
            input.Reject("website", "The website field must be a valid URL.");
        input.Complete();

        var changeName = input.Has("name");
        var changeWebsite = input.Has("website") || Replace;
        return await db.Transaction(async () =>
        {
            var record = id.HasValue ? await FindEntity<Institution>(AcademicResource.Institution, id.Value, true) : new Institution();
            return await Save(record, id.HasValue, changeName || changeWebsite, row =>
            {
                if (changeName) row.Name = name!;
                if (changeWebsite) row.Website = website;
            });
        });
    }

    private async Task<Subject> WriteSubject(DomainInput input, Guid institutionId, Guid? id)
    {
        var code = input.Text("subjectCode", 20, required: !Partial)?.ToUpperInvariant();
        var name = input.Text("subjectName", 200, required: !Partial);
        var description = input.Text("subjectDescription", 1000, nullable: true);
        if (code != null && (code.Length < 2 || code.Any(c => !char.IsAsciiLetterUpper(c) && !char.IsAsciiDigit(c) && c != '-')))
            input.Reject("subjectCode", "The subject code field format is invalid.");
        input.Complete();

        var changeCode = input.Has("subjectCode");
        var changeName = input.Has("subjectName");
        var changeDescription = input.Has("subjectDescription") || Replace;
        try
        {
            return await db.Transaction(async () =>
            {
                var record = id.HasValue
                    ? await FindEntity<Subject>(AcademicResource.Subject, id.Value, true, institutionId, "InstitutionId", "institution_id")
                    : new Subject { InstitutionId = institutionId };
                return await Save(record, id.HasValue, changeCode || changeName || changeDescription, row =>
                {
                    if (changeCode) row.SubjectCode = code!;
                    if (changeName) row.SubjectName = name!;
                    if (changeDescription) row.SubjectDescription = description;
                });
            });
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.UniqueViolation &&
                                               error.ConstraintName == "subjects_institution_id_subject_code_unique")
        {
            throw HttpApi.Invalid("subjectCode", "The subject code has already been taken for this institution.");
        }
    }

    private async Task<StudyTerm> WriteTerm(DomainInput input, Guid institutionId, Guid? id)
    {
        var year = input.Integer("year", 1000, 9999, required: !Partial);
        var session = input.Integer("session", 1, 99, required: !Partial);
        var periods = input.Array("periods", 0, 100);
        var validated = new List<PeriodValues>(periods.Length);
        for (var index = 0; index < periods.Length; index++)
        {
            var item = new DomainInput(periods[index], $"periods.{index}.");
            validated.Add(ReadPeriod(item, null, required: true));
            foreach (var error in item.Errors) input.Errors.TryAdd(error.Key, error.Value);
        }
        input.Complete();

        try
        {
            return await db.Transaction(async () =>
            {
                var record = id.HasValue
                    ? await FindEntity<StudyTerm>(AcademicResource.Term, id.Value, true, institutionId, "InstitutionId", "institution_id")
                    : new StudyTerm { InstitutionId = institutionId };
                var saved = await Save(record, id.HasValue, year.HasValue || session.HasValue, row =>
                {
                    if (year.HasValue) row.Year = (short)year.Value;
                    if (session.HasValue) row.Session = (short)session.Value;
                });

                if (input.Has("periods") || Replace)
                {
                    await db.Context.StudyTermPeriods.Where(period => period.StudyTermId == saved.Id).ExecuteDeleteAsync();
                    var now = DateTime.UtcNow;
                    var replacements = validated.Select(period => new StudyTermPeriod
                    {
                        Id = Guid.CreateVersion7(), StudyTermId = saved.Id, Name = period.Name!, Type = period.Type!,
                        StartAt = period.Start!.Value, EndAt = period.End!.Value, CreatedAt = now, UpdatedAt = now
                    }).ToArray();
                    db.Context.StudyTermPeriods.AddRange(replacements);
                    try { await db.SaveChanges(); }
                    finally
                    {
                        foreach (var period in replacements) db.Context.Entry(period).State = EntityState.Detached;
                    }
                }
                return saved;
            });
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.UniqueViolation &&
                                               error.ConstraintName == "study_terms_institution_id_year_session_unique")
        {
            throw HttpApi.Invalid("session", "This year and session already exist in this institution.");
        }
    }

    private Task<StudyTermPeriod> WritePeriod(DomainInput input, Guid termId, Guid? id) => db.Transaction(async () =>
    {
        // Coordinate with bulk term-period replacement while validating and updating this row.
        await Find(AcademicResource.Term, termId, default, writeLock: true);
        var existing = id.HasValue ? await FindEntity<StudyTermPeriod>(AcademicResource.Period, id.Value, true, termId, "StudyTermId", "study_term_id") : null;
        var values = ReadPeriod(input, existing, required: !Partial);
        input.Complete();
        return await Save(existing ?? new StudyTermPeriod { StudyTermId = termId }, existing != null, values != default, row =>
        {
            if (values.Name != null) row.Name = values.Name;
            if (values.Type != null) row.Type = values.Type;
            if (values.Start.HasValue) row.StartAt = values.Start.Value;
            if (values.End.HasValue) row.EndAt = values.End.Value;
        });
    });

    private readonly record struct PeriodValues(string? Name, string? Type, DateTime? Start, DateTime? End);

    private static PeriodValues ReadPeriod(DomainInput input, StudyTermPeriod? existing, bool required)
    {
        var name = input.Text("name", 120, required);
        var type = input.Text("type", 20, required);
        if (type != null && !PeriodTypes.Contains(type)) input.Reject("type", "The selected type is invalid.");
        var start = input.Date("startAt", required);
        var end = input.Date("endAt", required);
        if ((end ?? existing?.EndAt) <= (start ?? existing?.StartAt))
            input.Reject("endAt", "The end time must be after the start time.");
        return new(name, type, start, end);
    }

    private async Task<Offering> WriteOffering(DomainInput input, Guid institutionId, Guid? id)
    {
        var subjectId = input.Id("subjectId", required: !Partial);
        var termId = input.Id("termId", required: !Partial);
        if (subjectId.HasValue && !await db.Context.Subjects.AnyAsync(row => row.Id == subjectId && row.InstitutionId == institutionId))
            input.Reject("subjectId", "The selected subject id is invalid.");
        if (termId.HasValue && !await db.Context.StudyTerms.AnyAsync(row => row.Id == termId && row.InstitutionId == institutionId))
            input.Reject("termId", "The selected term id is invalid.");
        input.Complete();

        try
        {
            return await db.Transaction(async () =>
            {
                var current = id.HasValue
                    ? await FindEntity<Offering>(AcademicResource.Offering, id.Value, true, institutionId, "InstitutionId", "institution_id")
                    : null;
                if (current != null && ((subjectId.HasValue && subjectId != current.SubjectId) || (termId.HasValue && termId != current.TermId))
                    && await db.Context.Assessments.AnyAsync(row => row.OfferingId == id))
                    throw HttpApi.Error(409, "An offering with assessments cannot be moved to another subject or term.");
                return await Save(current ?? new Offering { InstitutionId = institutionId }, current != null, subjectId.HasValue || termId.HasValue,
                    row =>
                    {
                        if (subjectId.HasValue) row.SubjectId = subjectId.Value;
                        if (termId.HasValue) row.TermId = termId.Value;
                    });
            });
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.UniqueViolation &&
                                               error.ConstraintName == "offerings_subject_id_term_id_unique")
        {
            throw HttpApi.Invalid("subjectId", "This subject is already offered in this term.");
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            throw error.ConstraintName?.Contains("subject", StringComparison.Ordinal) == true
                ? HttpApi.Invalid("subjectId", "The selected subject id is invalid.")
                : HttpApi.Invalid("termId", "The selected term id is invalid.");
        }
    }

    private async Task<Assessment> WriteAssessment(DomainInput input, Guid offeringId, Guid? id)
    {
        var name = input.Text("name", 200, required: !Partial);
        var description = input.Text("description", 100000, nullable: true);
        var weight = input.Decimal("weight", 0, 100, required: !Partial);
        var hurdle = input.Boolean("hurdle");
        var isGroup = input.Boolean("isGroup");
        var publication = input.Date("publishAt", nullable: true);
        var due = input.Date("dueAt", nullable: true);
        var expected = input.Text("expectedDue", 500, nullable: true);
        var tools = input.IdArray("allowedToolIds", 0, 100);
        if (tools.Length > 0)
        {
            var existing = (await db.Context.Tools.Where(row => tools.Contains(row.Id)).Select(row => row.Id).ToListAsync()).ToHashSet();
            for (var i = 0; i < tools.Length; i++)
                if (!existing.Contains(tools[i])) input.Reject($"allowedToolIds.{i}", $"The selected allowedToolIds.{i} is invalid.");
        }
        input.Complete();

        return await db.Transaction(async () =>
        {
            // Every operation that changes total weight coordinates on this offering row.
            await Find(AcademicResource.Offering, offeringId, default, writeLock: true);
            var current = id.HasValue ? await FindEntity<Assessment>(AcademicResource.Assessment, id.Value, true, offeringId, "OfferingId", "offering_id") : null;
            var publishAt = Partial && !input.Has("publishAt") ? current?.PublishAt : publication;
            var dueAt = Partial && !input.Has("dueAt") ? current?.DueAt : due;
            if (dueAt < publishAt) throw HttpApi.Invalid("dueAt", "The due time must be at or after the publication time.");
            var otherWeights = await db.Context.Assessments.Where(row => row.OfferingId == offeringId && row.Id != id).SumAsync(row => row.Weight);
            if (otherWeights + (weight ?? current?.Weight ?? 0m) > 100m)
                throw HttpApi.Invalid("weight", "The total assessment weight for this offering cannot exceed 100%.");

            var syncTools = input.Has("allowedToolIds") || Replace;
            if (current != null && await HasAssessmentHistory(current.Id))
            {
                if ((input.Has("isGroup") || Replace) && (isGroup ?? false) != current.IsGroup)
                    throw HttpApi.Invalid("isGroup", "The group mode cannot change after a group or attempt exists.");
                if (syncTools)
                {
                    var matches = await db.Context.AssessmentAllowedTools.Where(row => row.AssessmentId == current.Id)
                        .Select(row => row.ToolId).ToListAsync();
                    if (!matches.ToHashSet().SetEquals(tools))
                        throw HttpApi.Invalid("allowedToolIds", "Allowed tools cannot change after a group or attempt exists.");
                }
            }

            var changed = Replace || input.Has("name") || input.Has("description") || input.Has("weight") || input.Has("hurdle")
                || input.Has("isGroup") || input.Has("publishAt") || input.Has("dueAt") || input.Has("expectedDue");
            var saved = await Save(current ?? new Assessment { OfferingId = offeringId }, current != null, changed, row =>
            {
                if (input.Has("name")) row.Name = name!;
                if (input.Has("description") || Replace) row.Description = description;
                if (input.Has("weight")) row.Weight = weight!.Value;
                if (input.Has("hurdle") || Replace) row.Hurdle = hurdle ?? false;
                if (input.Has("isGroup") || Replace) row.IsGroup = isGroup ?? false;
                if (input.Has("publishAt") || Replace) row.PublishAt = publication;
                if (input.Has("dueAt") || Replace) row.DueAt = due;
                if (input.Has("expectedDue") || Replace) row.ExpectedDue = expected;
            });

            if (syncTools)
            {
                var assessmentId = saved.Id;
                await db.Context.AssessmentAllowedTools.Where(row => row.AssessmentId == assessmentId && !tools.Contains(row.ToolId)).ExecuteDeleteAsync();
                if (tools.Length > 0) await db.Execute("""
                    insert into assessment_allow_tools (assessment_id, tool_id)
                    select @assessmentId, unnest(@tools::uuid[])
                    on conflict do nothing
                    """, new { assessmentId, tools });
            }
            return saved;
        });
    }

    private async Task<bool> HasAssessmentHistory(Guid id) =>
        await db.Context.AssessmentAttempts.AnyAsync(row => row.AssessmentId == id) ||
        await db.Context.AssessmentGroups.AnyAsync(row => row.AssessmentId == id);

    private async Task<IResult> DeleteResource(AcademicResource resource, Parent parent, Guid id)
    {
        var foreignKey = resource switch
        {
            AcademicResource.Institution => "This institution still has linked roles or history.",
            AcademicResource.Subject => "This subject still has linked records.",
            AcademicResource.Term => "This term still has linked records.",
            AcademicResource.Period => "This period still has linked records.",
            AcademicResource.Offering => "This offering still has linked scopes or history.",
            _ => "This assessment still has linked records."
        };
        try
        {
            await db.Transaction(async () =>
            {
                if (resource == AcademicResource.Assessment)
                    await Find(AcademicResource.Offering, parent.Offering!.Value, default, writeLock: true);
                if (resource == AcademicResource.Period)
                    await Find(AcademicResource.Term, parent.Term!.Value, default, writeLock: true);
                await Find(resource, id, parent, writeLock: true);
                await DeleteRecord(resource, id);
            });
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            throw HttpApi.Error(409, foreignKey);
        }
        return Results.NoContent();
    }

    private async Task DeleteRecord(AcademicResource resource, Guid id)
    {
        var data = db.Context;
        switch (resource)
        {
            case AcademicResource.Institution:
                if (await data.Subjects.AnyAsync(row => row.InstitutionId == id) || await data.StudyTerms.AnyAsync(row => row.InstitutionId == id) ||
                    await data.Offerings.AnyAsync(row => row.InstitutionId == id))
                    throw HttpApi.Error(409, "Remove this institution's subjects, terms and offerings first.");
                await data.Institutions.Where(row => row.Id == id).ExecuteDeleteAsync();
                break;
            case AcademicResource.Subject:
                if (await data.Offerings.AnyAsync(row => row.SubjectId == id))
                    throw HttpApi.Error(409, "This subject still has offerings.");
                await data.Subjects.Where(row => row.Id == id).ExecuteDeleteAsync();
                break;
            case AcademicResource.Term:
                if (await data.Offerings.AnyAsync(row => row.TermId == id))
                    throw HttpApi.Error(409, "This term still has offerings.");
                await data.StudyTerms.Where(row => row.Id == id).ExecuteDeleteAsync();
                break;
            case AcademicResource.Period:
                await data.StudyTermPeriods.Where(row => row.Id == id).ExecuteDeleteAsync();
                break;
            case AcademicResource.Offering:
                if (await data.Assessments.AnyAsync(row => row.OfferingId == id))
                    throw HttpApi.Error(409, "This offering still has assessments.");
                await data.Offerings.Where(row => row.Id == id).ExecuteDeleteAsync();
                break;
            case AcademicResource.Assessment:
                if (await HasAssessmentHistory(id))
                    throw HttpApi.Error(409, "Assessments with attempts or groups must be retained.");
                await data.Assessments.Where(row => row.Id == id).ExecuteDeleteAsync();
                break;
        }
    }

    private async Task<T> Save<T>(T row, bool existing, bool changed, Action<T> apply) where T : class, IAcademicRecord
    {
        if (existing && !changed) return row;
        var now = DateTime.UtcNow;
        if (existing)
        {
            var entry = db.Context.Attach(row);
            try
            {
                apply(row);
                row.UpdatedAt = now;
                await db.SaveChanges();
            }
            catch (DbUpdateConcurrencyException) { throw HttpApi.Missing(); }
            finally { entry.State = EntityState.Detached; }
        }
        else
        {
            apply(row);
            row.Id = Guid.CreateVersion7();
            row.CreatedAt = row.UpdatedAt = now;
            await db.Add(row);
        }
        return await db.Context.Set<T>().FirstOrDefaultAsync(item => EF.Property<Guid>(item, "Id") == row.Id) ?? throw HttpApi.Missing();
    }

    private async Task<object> Project(AcademicResource resource, IAcademicRecord row, bool counts)
    {
        var id = row.Id;
        if (resource == AcademicResource.Directory && row is Institution entry)
            return new { id, name = entry.Name, website = entry.Website };
        var data = new Dictionary<string, object?>
        {
            ["id"] = id,
            ["createdAt"] = HttpApi.Iso(row.CreatedAt),
            ["updatedAt"] = HttpApi.Iso(row.UpdatedAt)
        };
        var store = db.Context;
        switch (row)
        {
            case Institution institution:
                data["name"] = institution.Name;
                data["website"] = institution.Website;
                data["logoUrl"] = institution.LogoKey == null ? null : UriHelper.BuildAbsolute(Request.Scheme, Request.Host, Request.PathBase,
                    $"/api/v1/institutions/{id}/logo");
                if (counts)
                {
                    data["counts"] = await store.Institutions.Where(item => item.Id == id).Select(item => new
                    {
                        subjects = store.Subjects.LongCount(subject => subject.InstitutionId == item.Id),
                        terms = store.StudyTerms.LongCount(term => term.InstitutionId == item.Id),
                        roles = store.Roles.LongCount(role => role.InstitutionId == item.Id),
                        requests = store.RoleRequests.LongCount(request => request.InstitutionId == item.Id) +
                            store.ScopeAssignmentRequests.LongCount(request => store.Offerings.Any(offering => offering.Id == request.OfferingId && offering.InstitutionId == item.Id))
                    }).FirstOrDefaultAsync() ?? new { subjects = 0L, terms = 0L, roles = 0L, requests = 0L };
                }
                break;
            case Subject subject:
                data["institutionId"] = subject.InstitutionId;
                data["subjectCode"] = subject.SubjectCode;
                data["subjectName"] = subject.SubjectName;
                data["subjectDescription"] = subject.SubjectDescription;
                if (counts) data["offeringCount"] = await store.Offerings.CountAsync(item => item.SubjectId == id);
                break;
            case StudyTerm term:
                data["institutionId"] = term.InstitutionId;
                data["year"] = term.Year;
                data["session"] = term.Session;
                var periods = await store.StudyTermPeriods.Where(item => item.StudyTermId == id).OrderBy(item => item.StartAt).ThenBy(item => item.Id).ToListAsync();
                var termPeriods = new List<object>(periods.Count);
                foreach (var period in periods) termPeriods.Add(await Project(AcademicResource.Period, period, counts: false));
                data["periods"] = termPeriods;
                if (counts) data["offeringCount"] = await store.Offerings.CountAsync(item => item.TermId == id);
                break;
            case StudyTermPeriod period:
                data["studyTermId"] = period.StudyTermId;
                data["name"] = period.Name;
                data["type"] = period.Type;
                data["startAt"] = HttpApi.Iso(period.StartAt);
                data["endAt"] = HttpApi.Iso(period.EndAt);
                break;
            case Offering offering:
                data["institutionId"] = offering.InstitutionId;
                data["subjectId"] = offering.SubjectId;
                data["termId"] = offering.TermId;
                data["institution"] = await Project(AcademicResource.Institution, await Find(AcademicResource.Institution, offering.InstitutionId, default), counts: false);
                data["subject"] = await Project(AcademicResource.Subject, await Find(AcademicResource.Subject, offering.SubjectId, default), counts: false);
                data["term"] = await Project(AcademicResource.Term, await Find(AcademicResource.Term, offering.TermId, default), counts: false);
                if (counts) data["assessmentCount"] = await store.Assessments.CountAsync(item => item.OfferingId == id);
                break;
            case Assessment assessment:
                data["offeringId"] = assessment.OfferingId;
                data["name"] = assessment.Name;
                data["description"] = assessment.Description;
                data["weight"] = assessment.Weight;
                data["hurdle"] = assessment.Hurdle;
                data["isGroup"] = assessment.IsGroup;
                data["publishAt"] = HttpApi.Iso(assessment.PublishAt);
                data["dueAt"] = HttpApi.Iso(assessment.DueAt);
                data["expectedDue"] = assessment.ExpectedDue;
                data["allowedTools"] = await (from allowed in store.AssessmentAllowedTools
                    join tool in store.Tools on allowed.ToolId equals tool.Id
                    where allowed.AssessmentId == id
                    select new { id = tool.Id, code = tool.Code, name = tool.Name, description = tool.Description }).ToListAsync();
                if (counts) data["attemptCount"] = await store.AssessmentAttempts.CountAsync(item => item.AssessmentId == id);
                break;
        }
        return data;
    }
}
