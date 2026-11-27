using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lernumi.Api.Academic;
using Lernumi.Api.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using PCRE;

namespace Lernumi.Api.Access;

internal sealed partial class AccessManagement(Db db, AccessService access, PlatformAccounts accounts, PlatformSession sessions)
{
    private static readonly string[] Decisions = ["APPROVED", "REJECTED"];
    private static readonly string[] Statuses = ["PENDING", .. Decisions];

    private sealed record ListOptions(int Page, int PerPage, string? Search, Guid? UserId, Guid? RoleId, Guid? OfferingId, string? Status, bool IncludeRevoked)
    {
        public int Offset => (int)Math.Min(((long)Page - 1) * PerPage, int.MaxValue);
    }

    public async Task<IResult> Users(HttpContext http)
    {
        await RequireAdmin(HttpApi.Actor(http));
        var options = Index(http);
        var users = SearchUsers(options.Search);
        var page = await UsersWithCounts(users.OrderBy(user => user.Name).ThenBy(user => user.Id)
            .Skip(options.Offset).Take(options.PerPage)).ToListAsync();
        return HttpApi.Page(page.Select(row => accounts.UserData(http.Request, row.User, row.Roles, row.Attempts)),
            options.Page, options.PerPage, await users.CountAsync());
    }

    private IQueryable<UserAccount> SearchUsers(string? search)
    {
        var pattern = search is null ? null : Db.ContainsPattern(search);
        return pattern is null ? db.Context.Users : db.Context.Users.Where(user =>
            EF.Functions.ILike(user.Name, pattern, "\\") || EF.Functions.ILike(user.Email, pattern, "\\"));
    }

    private sealed record UserCounts(UserAccount User, int Roles, int Attempts);

    private IQueryable<UserCounts> UsersWithCounts(IQueryable<UserAccount> users) => users.Select(user => new UserCounts(user,
        db.Context.RoleAssignments.Count(assignment => assignment.UserId == user.Id && assignment.RevokedAt == null),
        db.Context.AssessmentAttempts.Count(attempt => attempt.UserId == user.Id)));

    public async Task<IResult> ShowUser(HttpContext http, Guid user)
    {
        await RequireAdmin(HttpApi.Actor(http));
        var row = await UsersWithCounts(db.Context.Users.Where(row => row.Id == user)).SingleOrDefaultAsync() ?? throw HttpApi.Missing();
        return HttpApi.Data(accounts.UserData(http.Request, row.User, row.Roles, row.Attempts));
    }

    public async Task<IResult> CreateUser(HttpContext http)
    {
        var actor = HttpApi.Actor(http);
        await RequireAdmin(actor);
        var input = await HttpApi.Body(http.Request);
        var name = input.RequireString("name", 200);
        var email = PlatformAccounts.Email(input.String("email"));
        var password = PlatformAccounts.Password(input.String("password"));
        var firstName = PlatformAccounts.OptionalString(input, "firstName", 100);
        var lastName = PlatformAccounts.OptionalString(input, "lastName", 100);
        var admin = PlatformAccounts.OptionalBool(input, "isAdmin") ?? false;
        var active = PlatformAccounts.OptionalBool(input, "isActive") ?? true;
        var user = await db.Transaction(async () =>
        {
            await RequireAdmin(actor);
            await accounts.EmailAvailable(email);
            var row = await accounts.CreateUser(name, firstName, lastName, email, password, admin, active);
            await access.Audit(actor, null, "user.created", row.Id);
            return row;
        });
        return HttpApi.Data(accounts.UserData(http.Request, user), 201);
    }

    public async Task<IResult> UpdateUser(HttpContext http, Guid user)
    {
        var actor = HttpApi.Actor(http);
        await RequireAdmin(actor);
        var input = await HttpApi.Body(http.Request);
        var values = new Dictionary<string, object?>();
        PlatformAccounts.AddNames(input, values);
        if (input.Has("email")) values["email"] = PlatformAccounts.Email(input.String("email"));
        if (input.Has("password")) values["password"] = accounts.HashPassword(PlatformAccounts.Password(input.String("password")));
        if (input.Has("isAdmin")) values["is_admin"] = PlatformAccounts.OptionalBool(input, "isAdmin");
        if (input.Has("isActive")) values["is_active"] = PlatformAccounts.OptionalBool(input, "isActive");
        var updated = await db.Transaction(async () =>
        {
            var admins = await db.Query("select id from users where is_admin and is_active order by id for update");
            await RequireAdmin(actor);
            var row = await accounts.UserForUpdate(user) ?? throw HttpApi.Missing();
            if (row.IsAdmin && row.IsActive && admins.Count <= 1 &&
                (values.GetValueOrDefault("is_admin") is false || values.GetValueOrDefault("is_active") is false))
                throw HttpApi.Error(409, "The final active system administrator cannot be disabled or demoted.");
            if (values.GetValueOrDefault("email") is string email)
            {
                await accounts.EmailAvailable(email, user);
                if (email != row.Email) values["email_verified_at"] = null;
            }
            var fields = values.Keys.ToArray();
            var result = await accounts.UpdateUser(row, values);
            if (!result.IsActive || values.ContainsKey("password")) await sessions.RevokeAll(user);
            await access.Audit(actor, null, "user.updated", user, new { fields });
            return result;
        });
        return HttpApi.Data(accounts.UserData(http.Request, updated));
    }

    public async Task<IResult> Permissions(HttpContext http)
    {
        var isAdmin = await access.IsAdmin(HttpApi.Actor(http));
        var rows = await db.Context.Permissions.OrderBy(permission => permission.Code)
            .Select(permission => new
            {
                permission.Code, permission.Description,
                Roles = isAdmin ? (int?)db.Context.RolePermissions.Count(role => role.PermissionCode == permission.Code) : null
            }).ToListAsync();
        return HttpApi.Data(rows.Select(row => new
        {
            code = row.Code, description = row.Description, institutionOnly = PermissionCatalog.InstitutionOnly(row.Code),
            activeRoles = row.Roles
        }));
    }

    public async Task<IResult> Audit(HttpContext http, Guid? institution = null)
    {
        var actor = HttpApi.Actor(http);
        var options = Index(http);
        if (institution is Guid id)
        {
            await Institution(id);
            await access.Authorize(actor, "audit.view", id);
        }
        else await RequireAdmin(actor);

        var logs = db.Context.AccessAuditLogs.Where(log => !institution.HasValue || log.InstitutionId == institution);
        var rows = await logs.OrderByDescending(log => log.CreatedAt).ThenBy(log => log.Id)
            .Skip(options.Offset).Take(options.PerPage).ToListAsync();
        var total = await logs.CountAsync();
        return HttpApi.Json(new
        {
            data = rows.Select(row => new
            {
                id = row.Id, institutionId = row.InstitutionId, actorId = row.ActorId, action = row.Action,
                subjectId = row.SubjectId, metadata = JsonSerializer.Deserialize<JsonElement>(row.Metadata),
                createdAt = row.CreatedAt.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:sszzz", System.Globalization.CultureInfo.InvariantCulture)
            }),
            meta = CompactMeta(options, total)
        });
    }

    public async Task<IResult> Roles(HttpContext http, Guid institution)
    {
        var actor = HttpApi.Actor(http);
        var options = Index(http);
        await Institution(institution);
        await access.Authorize(actor, "role.view", institution);
        var pattern = options.Search is null ? null : Db.ContainsPattern(options.Search);
        var roles = db.Context.Roles.Where(role => role.InstitutionId == institution);
        if (pattern is not null) roles = roles.Where(role => EF.Functions.ILike(role.RoleCode, pattern, "\\")
            || EF.Functions.ILike(role.RoleName, pattern, "\\"));
        var rows = await RolesWithCounts(roles.OrderBy(role => role.RoleCode).Skip(options.Offset).Take(options.PerPage)).ToListAsync();
        var data = new List<object>();
        foreach (var row in rows) data.Add(await RoleData(row.Role, row.Assignments, row.Requests));
        return HttpApi.Page(data, options.Page, options.PerPage, await roles.CountAsync());
    }

    private sealed record RoleCounts(AccessRole Role, int Assignments, int Requests);

    private IQueryable<RoleCounts> RolesWithCounts(IQueryable<AccessRole> roles) => roles.Select(role => new RoleCounts(role,
        db.Context.RoleAssignments.Count(assignment => assignment.RoleId == role.Id && assignment.RevokedAt == null),
        db.Context.RoleRequests.Count(request => request.RoleId == role.Id)));

    public async Task<IResult> ShowRole(HttpContext http, Guid institution, Guid role)
    {
        await Institution(institution);
        var row = await RolesWithCounts(db.Context.Roles.Where(row => row.Id == role && row.InstitutionId == institution))
            .SingleOrDefaultAsync() ?? throw HttpApi.Missing();
        await access.Authorize(HttpApi.Actor(http), "role.view", institution);
        return HttpApi.Data(await RoleData(row.Role, row.Assignments, row.Requests));
    }

    public async Task<IResult> SaveRole(HttpContext http, Guid institution, Guid? role)
    {
        var actor = HttpApi.Actor(http);
        var input = await HttpApi.Body(http.Request);
        var requireFields = role is null || HttpMethods.IsPut(http.Request.Method);
        var roleCode = requireFields || input.Has("roleCode") ? input.RequireString("roleCode", 100) : null;
        if (roleCode is not null && !RoleCodePattern().IsMatch(roleCode)) throw HttpApi.Invalid("roleCode", "The roleCode field format is invalid.");
        var roleName = requireFields || input.Has("roleName") ? input.RequireString("roleName", 200) : null;
        var scopeType = requireFields || input.Has("scopeType") ? Choice(input, "scopeType", ["INSTITUTION", "OFFERING"]) : null;
        var requestMode = input.Has("requestMode") ? Choice(input, "requestMode", ["DISABLED", "PUBLIC", "CONDITIONAL"]) : null;
        var regex = PlatformAccounts.OptionalString(input, "autoGrantEmailRegex", 500);
        if (regex is not null)
        {
            try { _ = EnrollmentPattern(regex).IsMatch(ReadOnlySpan<byte>.Empty); }
            catch (PcreException) { throw HttpApi.Invalid("autoGrantEmailRegex", "This email regular expression is invalid."); }
        }
        var permissions = input.Has("permissions") ? PermissionList(input) : null;
        var included = input.Has("includedRoleIds") ? IdList(input, "includedRoleIds") : null;
        var required = input.Has("requiredRoleIds") ? IdList(input, "requiredRoleIds") : null;

        var saved = await InInstitution(institution, async () =>
        {
            var existing = role is Guid existingId ? await Role(institution, existingId, tracking: true) : null;
            await access.Authorize(actor, existing is null ? "role.create" : "role.update", institution);
            var code = roleCode ?? existing!.RoleCode;
            var scope = scopeType ?? existing!.ScopeType;
            if (!code.StartsWith(scope.ToLowerInvariant() + ":", StringComparison.Ordinal)) throw HttpApi.Invalid("roleCode", "The role code prefix must match scopeType.");
            if (await db.Context.Roles.AnyAsync(row => row.InstitutionId == institution && row.RoleCode == code && (!role.HasValue || row.Id != role)))
                throw HttpApi.Invalid("roleCode", "This role code is already in use.");
            if (existing is not null && scope != existing.ScopeType) throw HttpApi.Invalid("scopeType", "A role scope cannot change. Create a new role instead.");
            var direct = permissions ?? (existing is null ? [] : await DirectPermissions(existing.Id));
            if (scope == "OFFERING" && direct.Any(PermissionCatalog.InstitutionOnly)) throw HttpApi.Invalid("permissions", "An offering role cannot grant institution-only permissions.");

            var children = included ?? (existing is null ? [] : await IncludedRoles(existing.Id));
            var validChildren = await db.Context.Roles.CountAsync(row => row.InstitutionId == institution && row.ScopeType == scope && children.Contains(row.Id));
            if (validChildren != children.Length) throw HttpApi.Invalid("includedRoleIds", "Included roles must belong to the same institution and scope type.");
            var effective = new List<string>(direct);
            foreach (var child in children)
            {
                if (role is Guid parent && (child == parent || await Reaches(child, parent)))
                    throw HttpApi.Invalid("includedRoleIds", "Role inheritance cannot contain a cycle.");
                effective.AddRange(await access.RolePermissions(child));
            }
            if (!await access.IsAdmin(actor))
            {
                foreach (var permission in PermissionCatalog.Expand(effective))
                    if (!await access.Can(actor, permission, institution)) throw HttpApi.Error(403, "You may only delegate permissions you hold at institution scope.");
                if (existing is not null)
                    foreach (var permission in await access.RolePermissions(existing.Id))
                        if (!await access.Can(actor, permission, institution)) throw HttpApi.Error(403, "You cannot edit a role with permissions above your own.");
            }
            var prerequisites = required ?? (existing is null ? [] : await RequiredRoles(existing.Id));
            if (await db.Context.Roles.CountAsync(row => row.InstitutionId == institution && prerequisites.Contains(row.Id)) != prerequisites.Length)
                throw HttpApi.Invalid("requiredRoleIds", "Required roles must belong to this institution.");

            var now = DateTime.UtcNow;
            var row = existing ?? new AccessRole
            {
                Id = Guid.NewGuid(), InstitutionId = institution, RoleCode = code, RoleName = roleName!,
                ScopeType = scope, CreatedAt = now
            };
            var id = row.Id;
            row.RoleCode = code;
            row.UpdatedAt = now;
            if (roleName is not null) row.RoleName = roleName;
            if (requestMode is not null) row.RequestMode = requestMode;
            if (input.Has("autoGrantEmailRegex")) row.AutoGrantEmailRegex = regex;
            if (existing is null) await db.Add(row);
            else await db.SaveChanges();

            if (permissions is not null)
            {
                await db.Context.RolePermissions.Where(permission => permission.RoleId == id).ExecuteDeleteAsync();
                db.Context.RolePermissions.AddRange(permissions.Select(permission => new RolePermission { RoleId = id, PermissionCode = permission }));
            }
            if (included is not null)
            {
                await db.Context.RoleInclusions.Where(inclusion => inclusion.IncludingRoleId == id).ExecuteDeleteAsync();
                db.Context.RoleInclusions.AddRange(included.Select(child => new RoleInclusion { IncludingRoleId = id, IncludedRoleId = child }));
            }
            if (required is not null)
            {
                await db.Context.RoleRequestVisibilities.Where(visibility => visibility.RequestableRoleId == id).ExecuteDeleteAsync();
                db.Context.RoleRequestVisibilities.AddRange(required.Select(prerequisite =>
                    new RoleRequestVisibility { RequestableRoleId = id, RequiredRoleId = prerequisite }));
            }
            await db.SaveChanges();
            string[] fieldNames = ["roleCode", "roleName", "scopeType", "requestMode", "autoGrantEmailRegex", "permissions", "includedRoleIds", "requiredRoleIds"];
            await access.Audit(actor, institution, "role.saved", id, new { fields = fieldNames.Where(input.Has) });
            return await RoleData(await Role(institution, id));
        });
        return HttpApi.Data(saved, role is null ? 201 : 200);
    }

    public async Task<IResult> DeleteRole(HttpContext http, Guid institution, Guid role)
    {
        var actor = HttpApi.Actor(http);
        await InInstitution(institution, async () =>
        {
            await Role(institution, role);
            await access.Authorize(actor, "role.delete", institution);
            await Delegate(actor, role, institution);
            try { await db.Context.Roles.Where(row => row.Id == role).ExecuteDeleteAsync(); }
            catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.ForeignKeyViolation)
            { throw HttpApi.Error(409, "This role is referenced by assignments, requests or another role."); }
            await access.Audit(actor, institution, "role.deleted", role);
        });
        return Results.NoContent();
    }

    public async Task<IResult> RequestableRoles(HttpContext http, Guid institution)
    {
        await Institution(institution);
        var actor = HttpApi.Actor(http);
        var eligibleRoles = PrerequisiteRoles(actor);
        var rows = await db.Context.Roles.Where(role => role.InstitutionId == institution
                && (role.RequestMode == "PUBLIC" || (role.RequestMode == "CONDITIONAL" && eligibleRoles.Contains(role.Id))))
            .OrderBy(role => role.RoleName)
            .Select(role => new { id = role.Id, institutionId = institution, roleCode = role.RoleCode, roleName = role.RoleName,
                scopeType = role.ScopeType, requestMode = role.RequestMode })
            .ToListAsync();
        return HttpApi.Data(rows);
    }

    private IQueryable<Guid> PrerequisiteRoles(Guid actor) =>
        from visibility in db.Context.RoleRequestVisibilities
        join assignment in db.Context.RoleAssignments on visibility.RequiredRoleId equals assignment.RoleId
        where assignment.UserId == actor && assignment.RevokedAt == null
        select visibility.RequestableRoleId;

    public async Task<IResult> Join(HttpContext http, Guid institution)
    {
        var actor = HttpApi.Actor(http);
        var user = await accounts.User(actor);
        if (user.EmailVerifiedAt is null) throw HttpApi.Error(403, "Verify your email before using automatic institution enrollment.");
        await InInstitution(institution, async () =>
        {
            foreach (var role in await db.Context.Roles.Where(role => role.InstitutionId == institution && role.AutoGrantEmailRegex != null).ToListAsync())
            {
                try
                {
                    if (EnrollmentPattern(role.AutoGrantEmailRegex!).IsMatch(Encoding.UTF8.GetBytes(user.Email)))
                        await GrantRole(null, user.Id, role, []);
                }
                catch (PcreException) { }
            }
        });
        return HttpApi.Data(new { contexts = await access.Contexts(actor) });
    }

    public async Task<IResult> RequestableOfferings(HttpContext http, Guid institution)
    {
        await Institution(institution);
        await access.Authorize(HttpApi.Actor(http), "institution.view", institution);
        var options = Index(http, requestableOfferings: true);
        var pattern = options.Search is null ? null : Db.ContainsPattern(options.Search);
        var query =
            from offering in db.Context.Offerings
            join subject in db.Context.Subjects on offering.SubjectId equals subject.Id
            join term in db.Context.StudyTerms on offering.TermId equals term.Id
            where offering.InstitutionId == institution && (pattern == null || EF.Functions.ILike(subject.SubjectCode, pattern, "\\")
                || EF.Functions.ILike(subject.SubjectName, pattern, "\\"))
            select new
            {
                id = offering.Id, institutionId = institution, subjectId = offering.SubjectId, termId = offering.TermId,
                subject = new { subjectCode = subject.SubjectCode, subjectName = subject.SubjectName },
                term = new { year = term.Year, session = term.Session }
            };
        var rows = await query.OrderBy(row => row.id).Skip(options.Offset).Take(options.PerPage).ToListAsync();
        return HttpApi.Page(rows, options.Page, options.PerPage, await query.CountAsync());
    }

    private async Task<object> RoleData(AccessRole role, int? assignmentCount = null, int? requestCount = null)
    {
        var id = role.Id;
        var result = new Dictionary<string, object?>
        {
            ["id"] = id, ["institutionId"] = role.InstitutionId, ["roleCode"] = role.RoleCode, ["roleName"] = role.RoleName,
            ["scopeType"] = role.ScopeType, ["requestMode"] = role.RequestMode, ["autoGrantEmailRegex"] = role.AutoGrantEmailRegex,
            ["permissions"] = await DirectPermissions(id), ["effectivePermissions"] = await access.RolePermissions(id),
            ["includedRoleIds"] = await IncludedRoles(id), ["requiredRoleIds"] = await RequiredRoles(id),
            ["createdAt"] = HttpApi.Iso(role.CreatedAt), ["updatedAt"] = HttpApi.Iso(role.UpdatedAt)
        };
        if (assignmentCount is not null) result["counts"] = new { assignments = assignmentCount, requests = requestCount };
        return result;
    }

    private Task<string[]> DirectPermissions(Guid id) => db.Context.RolePermissions.Where(row => row.RoleId == id)
        .Select(row => row.PermissionCode).ToArrayAsync();
    private Task<Guid[]> IncludedRoles(Guid id) => db.Context.RoleInclusions.Where(row => row.IncludingRoleId == id)
        .Select(row => row.IncludedRoleId).ToArrayAsync();
    private Task<Guid[]> RequiredRoles(Guid id) => db.Context.RoleRequestVisibilities.Where(row => row.RequestableRoleId == id)
        .Select(row => row.RequiredRoleId).ToArrayAsync();

    private Task<bool> Reaches(Guid role, Guid target) => db.Scalar<bool>("""
        with recursive links(id) as (
            select included_role_id from role_inclusions where including_role_id=@role
            union select r.included_role_id from role_inclusions r join links l on l.id=r.including_role_id
        ) select exists(select 1 from links where id=@target)
        """, new { role, target });

    private async Task Delegate(Guid actor, Guid role, Guid institution, Guid? offering = null)
    {
        if (await access.IsAdmin(actor)) return;
        foreach (var permission in await access.RolePermissions(role))
            if (!await access.Can(actor, permission, institution, offering)) throw HttpApi.Error(403, "You may only grant role permissions you hold in this scope.");
    }

    private async Task RequireAdmin(Guid actor)
    {
        if (!await access.IsAdmin(actor)) throw HttpApi.Error(403, "Forbidden");
    }

    private Task<T> InInstitution<T>(Guid id, Func<Task<T>> action) => db.Transaction(async () =>
    {
        if (await db.One("select id from institutions where id=@id for update", new { id }) is null) throw HttpApi.Missing();
        return await action();
    });

    private Task InInstitution(Guid id, Func<Task> action) => InInstitution(id, async () => { await action(); return true; });

    private async Task Institution(Guid id)
    {
        if (!await db.Context.Institutions.AnyAsync(row => row.Id == id)) throw HttpApi.Missing();
    }

    private async Task<AccessRole> Role(Guid institution, Guid id, bool tracking = false)
    {
        var query = tracking ? db.Context.Roles.AsTracking() : db.Context.Roles;
        return await query.SingleOrDefaultAsync(row => row.InstitutionId == institution && row.Id == id) ?? throw HttpApi.Missing();
    }

    private async Task<Offering> Offering(Guid institution, Guid id) =>
        await db.Context.Offerings.SingleOrDefaultAsync(row => row.InstitutionId == institution && row.Id == id) ?? throw HttpApi.Missing();

    private static string Choice(Input input, string key, string[] options)
    {
        var value = input.String(key);
        return value is not null && options.Contains(value) ? value : throw HttpApi.Invalid(key, $"The selected {key} is invalid.");
    }

    private static Guid[] IdList(Input input, string key)
    {
        var valid = new HashSet<Guid>();
        var array = ValidArray(input, key);
        var index = 0;
        foreach (var value in array.EnumerateArray())
        {
            if (value.ValueKind != JsonValueKind.String || !Guid.TryParseExact(value.GetString()?.Trim(), "D", out var id))
                throw HttpApi.Invalid($"{key}.{index}", "The value must be a valid UUID.");
            if (!valid.Add(id)) throw HttpApi.Invalid($"{key}.{index}", "The field has a duplicate value.");
            index++;
        }
        return valid.ToArray();
    }

    private static string[] PermissionList(Input input)
    {
        var valid = new HashSet<string>(StringComparer.Ordinal);
        var index = 0;
        foreach (var value in ValidArray(input, "permissions").EnumerateArray())
        {
            var code = value.ValueKind == JsonValueKind.String ? value.GetString()?.Trim() : null;
            if (code is null || !PermissionCatalog.Codes.Contains(code)) throw HttpApi.Invalid($"permissions.{index}", "The selected permission is invalid.");
            if (!valid.Add(code)) throw HttpApi.Invalid($"permissions.{index}", "The field has a duplicate value.");
            index++;
        }
        return valid.ToArray();
    }

    private static JsonElement ValidArray(Input input, string key)
    {
        var array = input.Raw(key);
        if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() > 100) throw HttpApi.Invalid(key, $"The {key} field must be an array with at most 100 items.");
        return array;
    }

    private static ListOptions Index(HttpContext http, bool requestableOfferings = false)
    {
        var query = http.Request.Query;
        string? Value(string key) => query.TryGetValue(key, out var item) ? item.ToString().Trim() : null;
        int Number(string key, int fallback, int maximum) => Value(key) is not { } text ? fallback :
            int.TryParse(text, out var value) && value >= 1 && value <= maximum ? value : throw HttpApi.Invalid(key, $"The {key} field is invalid.");
        Guid? Id(string key) => Value(key) is not { } text ? null : Guid.TryParseExact(text, "D", out var value) ? value : throw HttpApi.Invalid(key, $"The {key} field must be a valid UUID.");
        var page = Number("page", 1, int.MaxValue);
        var perPage = Number("perPage", 20, 100);
        var search = Value("search");
        if (search?.Length > 200 || (search?.Length == 0 && !requestableOfferings)) throw HttpApi.Invalid("search", "The search field must be a string of at most 200 characters.");
        if (requestableOfferings) return new ListOptions(page, perPage, search, null, null, null, null, false);
        var status = Value("status");
        if (status is not null && !Statuses.Contains(status)) throw HttpApi.Invalid("status", "The selected status is invalid.");
        var revoked = Value("includeRevoked") switch { null or "0" => false, "1" => true, _ => throw HttpApi.Invalid("includeRevoked", "The includeRevoked field must be true or false.") };
        return new ListOptions(page, perPage, search, Id("userId"), Id("roleId"), Id("offeringId"), status, revoked);
    }

    private static object CompactMeta(ListOptions options, int total) => new
    {
        currentPage = options.Page, lastPage = Math.Max(1, (int)Math.Ceiling(total / (double)options.PerPage)), perPage = options.PerPage, total
    };

    private static PcreRegex8Bit EnrollmentPattern(string expression) => new(
        Encoding.UTF8.GetBytes("(*LIMIT_MATCH=10000)(*LIMIT_DEPTH=100)" + expression.Replace("~", "\\~", StringComparison.Ordinal)),
        Encoding.UTF8, PcreOptions.Caseless | PcreOptions.DollarEndOnly);

    [GeneratedRegex(@"\A(institution|offering):[a-z0-9][a-z0-9._-]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex RoleCodePattern();
}
