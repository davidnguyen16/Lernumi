using System.Linq.Expressions;
using System.Text.Json;
using Lernumi.Api.Access;
using Lernumi.Api.Infrastructure;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Lernumi.Api.Academic;

public static class AcademicApi
{
    public static WebApplication MapAcademicApi(this WebApplication app)
    {
        var api = app.MapGroup("/api/v1").WithMetadata(new PlatformAuth());
        api.MapGet("/institution-directory", (HttpContext context, Db db, AccessService access) =>
            new AcademicEndpoints(context, db, access).List(AcademicResource.Directory));
        var admin = api.MapGroup("/admin");
        MapResource(admin, "/institutions", "institution", AcademicResource.Institution, admin: true);
        foreach (var (name, resource) in new[]
        {
            ("subjects", AcademicResource.Subject), ("terms", AcademicResource.Term),
            ("offerings", AcademicResource.Offering), ("assessments", AcademicResource.Assessment)
        })
            admin.MapGet("/" + name, (HttpContext context, Db db, AccessService access) =>
                new AcademicEndpoints(context, db, access).List(resource, admin: true));

        MapResource(api, "/institutions", "institution", AcademicResource.Institution, allowCreateAndDelete: false);
        var institution = api.MapGroup("/institutions/{institution:guid}");
        MapResource(institution, "/subjects", "subject", AcademicResource.Subject);
        MapResource(institution, "/terms", "term", AcademicResource.Term);
        MapResource(institution.MapGroup("/terms/{term:guid}"), "/periods", "period", AcademicResource.Period);
        MapResource(institution, "/offerings", "offering", AcademicResource.Offering);
        MapResource(institution.MapGroup("/offerings/{offering:guid}"), "/assessments", "assessment", AcademicResource.Assessment);
        return app;
    }

    private static void MapResource(RouteGroupBuilder group, string path, string routeKey, AcademicResource resource,
        bool admin = false, bool allowCreateAndDelete = true)
    {
        group.MapGet(path, (HttpContext context, Db db, AccessService access) =>
            new AcademicEndpoints(context, db, access).List(resource, admin));
        var item = path + "/{" + routeKey + ":guid}";
        group.MapGet(item, (HttpContext context, Db db, AccessService access) =>
            new AcademicEndpoints(context, db, access).Show(resource, routeKey));
        group.MapMethods(item, ["PUT", "PATCH"], (HttpContext context, Db db, AccessService access) =>
            new AcademicEndpoints(context, db, access).Write(resource, routeKey));
        if (!allowCreateAndDelete) return;
        group.MapPost(path, (HttpContext context, Db db, AccessService access) =>
            new AcademicEndpoints(context, db, access).Write(resource));
        group.MapDelete(item, (HttpContext context, Db db, AccessService access) =>
            new AcademicEndpoints(context, db, access).Delete(resource, routeKey));
    }
}

internal enum AcademicResource { Directory, Institution, Subject, Term, Period, Offering, Assessment }

internal sealed partial class AcademicEndpoints(HttpContext context, Db db, AccessService access)
{
    private Guid Actor => HttpApi.Actor(context);
    private HttpRequest Request => context.Request;

    private static string Table(AcademicResource resource) => resource switch
    {
        AcademicResource.Directory or AcademicResource.Institution => "institutions",
        AcademicResource.Subject => "subjects",
        AcademicResource.Term => "study_terms",
        AcademicResource.Period => "study_term_periods",
        AcademicResource.Offering => "offerings",
        AcademicResource.Assessment => "assessments",
        _ => throw new ArgumentOutOfRangeException(nameof(resource))
    };

    internal async Task<IResult> List(AcademicResource resource, bool admin = false)
    {
        var parent = await FindParent(resource);
        var filters = ReadFilters(resource, admin);
        if (admin && !await access.IsAdmin(Actor)) throw HttpApi.Error(403, "Forbidden");

        var data = db.Context;
        var search = filters.Search == null ? null : Db.ContainsPattern(filters.Search);
        var institution = parent.Institution ?? filters.Institution;
        switch (resource)
        {
            case AcademicResource.Directory:
            {
                var query = data.Institutions.Where(row => data.Roles.Any(role => role.InstitutionId == row.Id &&
                    (role.RequestMode == "PUBLIC" || role.RequestMode == "CONDITIONAL")) &&
                    (search == null || EF.Functions.ILike(row.Name, search, "\\")));
                return await ReadPage(resource, filters, query, InstitutionOrder(query, filters));
            }
            case AcademicResource.Institution:
            {
                var query = data.Institutions.Where(row => search == null || EF.Functions.ILike(row.Name, search, "\\"));
                if (!admin && !await access.IsAdmin(Actor))
                {
                    var allowed = await access.InstitutionIds(Actor, "institution.settings.view");
                    query = query.Where(row => allowed.Contains(row.Id));
                }
                return await ReadPage(resource, filters, query, InstitutionOrder(query, filters));
            }
            case AcademicResource.Subject:
            {
                if (parent.Institution is Guid subjectInstitution)
                    await access.Authorize(Actor, "subject.view", subjectInstitution);
                var query = data.Subjects.Where(row => (!institution.HasValue || row.InstitutionId == institution) &&
                    (search == null || EF.Functions.ILike(row.SubjectCode, search, "\\") || EF.Functions.ILike(row.SubjectName, search, "\\")));
                var descending = IsDescending(filters.Sort);
                var ordered = filters.Sort?.TrimStart('-') switch
                {
                    "name" => Sort(query, row => row.SubjectName, descending),
                    "createdAt" => Sort(query, row => row.CreatedAt, descending),
                    _ => Sort(query, row => row.SubjectCode, descending)
                };
                return await ReadPage(resource, filters, query, ordered);
            }
            case AcademicResource.Term:
            {
                if (parent.Institution is Guid termInstitution)
                    await access.Authorize(Actor, "term.view", termInstitution);
                var year = (short?)filters.Year;
                var session = (short?)filters.Session;
                var query = data.StudyTerms.Where(row => (!institution.HasValue || row.InstitutionId == institution) &&
                    (!year.HasValue || row.Year == year) && (!session.HasValue || row.Session == session));
                var descending = IsDescending(filters.Sort ?? "-year");
                var ordered = filters.Sort?.TrimStart('-') == "createdAt"
                    ? Sort(query, row => row.CreatedAt, descending)
                    : Sort(query, row => row.Year, descending);
                ordered = descending ? ordered.ThenByDescending(row => row.Session) : ordered.ThenBy(row => row.Session);
                return await ReadPage(resource, filters, query, ordered);
            }
            case AcademicResource.Period:
            {
                await access.Authorize(Actor, "term.view", parent.Institution!.Value);
                var query = data.StudyTermPeriods.Where(row => row.StudyTermId == parent.Term &&
                    (filters.Type == null || row.Type == filters.Type) && (search == null || EF.Functions.ILike(row.Name, search, "\\")));
                return await ReadPage(resource, filters, query, query.OrderBy(row => row.StartAt));
            }
            case AcademicResource.Offering:
            {
                var query = data.Offerings.Where(row => (!institution.HasValue || row.InstitutionId == institution) &&
                    (!filters.Subject.HasValue || row.SubjectId == filters.Subject) && (!filters.Term.HasValue || row.TermId == filters.Term) &&
                    (search == null || data.Subjects.Any(subject => subject.Id == row.SubjectId &&
                        (EF.Functions.ILike(subject.SubjectCode, search, "\\") || EF.Functions.ILike(subject.SubjectName, search, "\\")))));
                if (!admin && !await access.IsAdmin(Actor))
                {
                    var allowed = await access.OfferingIds(Actor);
                    query = query.Where(row => allowed.Contains(row.Id));
                }
                return await ReadPage(resource, filters, query, Sort(query, row => row.CreatedAt, IsDescending(filters.Sort ?? "-createdAt")));
            }
            case AcademicResource.Assessment:
            {
                if (parent.Offering is Guid offering)
                    await access.Authorize(Actor, "assessment.view", parent.Institution!.Value, offering);
                var offeringId = parent.Offering ?? filters.Offering;
                var query = data.Assessments.Where(row => (!offeringId.HasValue || row.OfferingId == offeringId) &&
                    (search == null || EF.Functions.ILike(row.Name, search, "\\")));
                if (admin && filters.Institution.HasValue)
                    query = query.Where(row => data.Offerings.Any(offering => offering.Id == row.OfferingId && offering.InstitutionId == filters.Institution));
                var descending = IsDescending(filters.Sort);
                var ordered = filters.Sort?.TrimStart('-') switch
                {
                    "publishAt" => Sort(query, row => row.PublishAt, descending),
                    "createdAt" => Sort(query, row => row.CreatedAt, descending),
                    _ => Sort(query, row => row.Name, descending)
                };
                return await ReadPage(resource, filters, query, ordered);
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(resource));
        }
    }

    private async Task<IResult> ReadPage<T>(AcademicResource resource, Filters filters, IQueryable<T> query, IOrderedQueryable<T> ordered)
        where T : class, IAcademicRecord
    {
        var total = await query.CountAsync();
        var offset = ((long)filters.Page - 1) * filters.PerPage;
        var rows = offset >= total ? [] : await ordered.ThenBy(row => EF.Property<Guid>(row, "Id")).Skip((int)offset).Take(filters.PerPage).ToListAsync();
        var items = new List<object>(rows.Count);
        foreach (var row in rows) items.Add(await Project(resource, row, counts: true));
        return resource == AcademicResource.Directory ? DirectoryPage(items, filters, total)
            : HttpApi.Page(items, filters.Page, filters.PerPage, total);
    }

    internal async Task<IResult> Show(AcademicResource resource, string routeKey)
    {
        var parent = await FindParent(resource);
        var id = RouteId(routeKey)!.Value;
        var row = await Find(resource, id, parent);
        var (permission, institution, offering) = Permission(resource, parent, id, "view");
        await access.Authorize(Actor, permission, institution, offering);
        return HttpApi.Data(await Project(resource, row, counts: true));
    }

    internal async Task<IResult> Write(AcademicResource resource, string? routeKey = null)
    {
        var parent = await FindParent(resource);
        Guid? id = routeKey == null ? null : RouteId(routeKey);
        if (id.HasValue) await Find(resource, id.Value, parent);
        var allowed = resource == AcademicResource.Institution && id == null
            ? await access.IsAdmin(Actor)
            : await CanWrite(resource, parent, id, id.HasValue ? "update" : "create");
        if (!allowed) throw HttpApi.Error(403, "This action is unauthorized.");

        var input = new DomainInput(await HttpApi.Body(Request));
        IAcademicRecord row = resource switch
        {
            AcademicResource.Institution => await WriteInstitution(input, id),
            AcademicResource.Subject => await WriteSubject(input, parent.Institution!.Value, id),
            AcademicResource.Term => await WriteTerm(input, parent.Institution!.Value, id),
            AcademicResource.Period => await WritePeriod(input, parent.Term!.Value, id),
            AcademicResource.Offering => await WriteOffering(input, parent.Institution!.Value, id),
            AcademicResource.Assessment => await WriteAssessment(input, parent.Offering!.Value, id),
            _ => throw new ArgumentOutOfRangeException(nameof(resource))
        };

        var payload = await Project(resource, row, resource is AcademicResource.Offering or AcademicResource.Assessment);
        if (id.HasValue) return HttpApi.Data(payload);
        var basePath = resource == AcademicResource.Institution ? "/api/v1/institutions" : Request.Path.Value?.TrimEnd('/');
        context.Response.Headers.Location = UriHelper.BuildAbsolute(Request.Scheme, Request.Host, Request.PathBase,
            new PathString($"{basePath}/{row.Id}"));
        return HttpApi.Data(payload, 201);
    }

    internal async Task<IResult> Delete(AcademicResource resource, string routeKey)
    {
        var parent = await FindParent(resource);
        var id = RouteId(routeKey)!.Value;
        await Find(resource, id, parent);
        if (resource == AcademicResource.Institution)
        {
            if (!await access.IsAdmin(Actor)) throw HttpApi.Error(403, "Forbidden");
        }
        else
        {
            var (permission, institution, offering) = Permission(resource, parent, id, "delete");
            await access.Authorize(Actor, permission, institution, offering);
        }
        return await DeleteResource(resource, parent, id);
    }

    private async Task<bool> CanWrite(AcademicResource resource, Parent parent, Guid? id, string operation)
    {
        var (permission, institution, offering) = Permission(resource, parent, id, operation);
        return await access.Can(Actor, permission, institution, offering);
    }

    private static (string Permission, Guid Institution, Guid? Offering) Permission(AcademicResource resource, Parent parent, Guid? id, string operation) => resource switch
    {
        AcademicResource.Institution => ($"institution.settings.{operation}", id!.Value, null),
        AcademicResource.Subject => ($"subject.{operation}", parent.Institution!.Value, null),
        AcademicResource.Term => ($"term.{operation}", parent.Institution!.Value, null),
        AcademicResource.Period => (operation == "view" ? "term.view" : "term.update", parent.Institution!.Value, null),
        AcademicResource.Offering => ($"offering.{operation}", parent.Institution!.Value, id),
        AcademicResource.Assessment => ($"assessment.{operation}", parent.Institution!.Value, parent.Offering),
        _ => throw new ArgumentOutOfRangeException(nameof(resource))
    };

    private async Task<Parent> FindParent(AcademicResource resource)
    {
        if (resource is AcademicResource.Institution or AcademicResource.Directory) return new(null, null, null);
        var institution = RouteId("institution");
        var term = resource == AcademicResource.Period ? RouteId("term") : null;
        var offering = resource == AcademicResource.Assessment ? RouteId("offering") : null;
        if (institution.HasValue) await Find(AcademicResource.Institution, institution.Value, new(null, null, null));
        if (term.HasValue) await Find(AcademicResource.Term, term.Value, new(institution, null, null));
        if (offering.HasValue) await Find(AcademicResource.Offering, offering.Value, new(institution, null, null));
        return new(institution, term, offering);
    }

    private Guid? RouteId(string name)
    {
        if (!Request.RouteValues.TryGetValue(name, out var value)) return null;
        return Guid.TryParseExact(value?.ToString(), "D", out var id) ? id : throw HttpApi.Missing();
    }

    private async Task<IAcademicRecord> Find(AcademicResource resource, Guid id, Parent parent, bool writeLock = false) => resource switch
    {
        AcademicResource.Directory or AcademicResource.Institution => await FindEntity<Institution>(resource, id, writeLock),
        AcademicResource.Subject => await FindEntity<Subject>(resource, id, writeLock, parent.Institution, "InstitutionId", "institution_id"),
        AcademicResource.Term => await FindEntity<StudyTerm>(resource, id, writeLock, parent.Institution, "InstitutionId", "institution_id"),
        AcademicResource.Period => await FindEntity<StudyTermPeriod>(resource, id, writeLock, parent.Term, "StudyTermId", "study_term_id"),
        AcademicResource.Offering => await FindEntity<Offering>(resource, id, writeLock, parent.Institution, "InstitutionId", "institution_id"),
        AcademicResource.Assessment => await FindEntity<Assessment>(resource, id, writeLock, parent.Offering, "OfferingId", "offering_id"),
        _ => throw new ArgumentOutOfRangeException(nameof(resource))
    };

    private async Task<T> FindEntity<T>(AcademicResource resource, Guid id, bool writeLock, Guid? parent = null,
        string? parentProperty = null, string? parentColumn = null) where T : class, IAcademicRecord
    {
        var set = db.Context.Set<T>();
        IQueryable<T> query;
        if (writeLock)
        {
            var related = parent.HasValue ? $" and {parentColumn} = @parentId" : "";
            var sql = $"select * from {Table(resource)} where id = @id{related} for update";
            var parameters = new List<object> { new NpgsqlParameter("id", id) };
            if (parent is Guid parentId) parameters.Add(new NpgsqlParameter("parentId", parentId));
            query = set.FromSqlRaw(sql, parameters.ToArray());
        }
        else
        {
            query = set.Where(row => EF.Property<Guid>(row, "Id") == id);
            if (parent.HasValue) query = query.Where(row => EF.Property<Guid>(row, parentProperty!) == parent);
        }
        return await query.FirstOrDefaultAsync() ?? throw HttpApi.Missing();
    }

    private Filters ReadFilters(AcademicResource resource, bool admin)
    {
        var query = Request.Query.ToDictionary(entry => entry.Key, object? (entry) => entry.Value.Count == 1
            ? entry.Value.ToString() : entry.Value.ToArray());
        if (query.TryGetValue("perPage", out var alias)) query.TryAdd("per_page", alias);
        var input = new DomainInput(JsonSerializer.SerializeToElement(query));
        var page = input.Integer("page", 1, int.MaxValue) ?? 1;
        var perPage = input.Integer("per_page", 1, 100) ?? 15;
        var search = input.Text("search", 200, nullable: true);
        var sort = input.Text("sort", 20);
        var strictSubject = resource == AcademicResource.Subject && !admin;
        var sorts = strictSubject
            ? new[] { "name", "subjectCode", "createdAt" }
            : new[] { "name", "subjectCode", "createdAt", "year", "publishAt" };
        if (sort != null && !sorts.Contains(sort.StartsWith('-') ? sort[1..] : sort))
            input.Reject("sort", "The selected sort is invalid.");

        var institution = strictSubject ? null : input.Id("institutionId");
        var subject = strictSubject ? null : input.Id("subjectId");
        var term = strictSubject ? null : input.Id("termId");
        var offering = strictSubject ? null : input.Id("offeringId");
        var year = strictSubject ? null : input.Integer("year", 1000, 9999);
        var session = strictSubject ? null : input.Integer("session", 1, 99);
        var type = strictSubject ? null : input.Text("type", 20);
        if (type != null && !PeriodTypes.Contains(type)) input.Reject("type", "The selected type is invalid.");
        input.Complete();
        return new(page, perPage, search, sort, institution, subject, term, offering, year, session, type);
    }

    private static IOrderedQueryable<Institution> InstitutionOrder(IQueryable<Institution> query, Filters filters) =>
        filters.Sort?.TrimStart('-') == "createdAt" ? Sort(query, row => row.CreatedAt, IsDescending(filters.Sort))
            : Sort(query, row => row.Name, IsDescending(filters.Sort));

    private static IOrderedQueryable<T> Sort<T, TKey>(IQueryable<T> query, Expression<Func<T, TKey>> key, bool descending) =>
        descending ? query.OrderByDescending(key) : query.OrderBy(key);

    private static bool IsDescending(string? sort) => sort?.StartsWith('-') == true;

    private IResult DirectoryPage(List<object> items, Filters filters, int total)
    {
        var path = UriHelper.BuildAbsolute(Request.Scheme, Request.Host, Request.PathBase, Request.Path);
        var query = Request.Query.Where(x => x.Key != "page").SelectMany(x => x.Value.Select(v => KeyValuePair.Create(x.Key, v)));
        string Link(int page) => path + QueryString.Create(query.Append(KeyValuePair.Create("page", (string?)page.ToString())));
        var last = Math.Max(1, (int)Math.Ceiling((double)total / filters.PerPage));
        var links = new
        {
            first = Link(1), last = Link(last), prev = filters.Page > 1 ? Link(filters.Page - 1) : null,
            next = filters.Page < last ? Link(filters.Page + 1) : null
        };
        return HttpApi.Json(new
        {
            data = items, links, meta = new { current_page = filters.Page, last_page = last, per_page = filters.PerPage, total }
        });
    }

    private readonly record struct Parent(Guid? Institution, Guid? Term, Guid? Offering);
    private readonly record struct Filters(int Page, int PerPage, string? Search, string? Sort, Guid? Institution, Guid? Subject,
        Guid? Term, Guid? Offering, int? Year, int? Session, string? Type);
    private static readonly string[] PeriodTypes = ["TEACHING", "BREAK", "EXAM"];
}
