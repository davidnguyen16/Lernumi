using System.IO.Compression;
using Lernumi.Api.Academic;
using Lernumi.Api.Access;
using Lernumi.Api.Infrastructure;
using Lernumi.Api.Learning;
using Lernumi.Api.Tools;
using Lernumi.Api.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Lernumi.Api.Persistence;

internal sealed class DemoSeeder(Db db, PlatformAccounts accounts, ToolPackageService packages, WorkspaceService workspaces, IConfiguration config, IWebHostEnvironment environment)
{
    public static readonly Guid InstitutionId = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly string[] StudentPermissions = ["offering.view", "assessment.view_published", "assessment.attempt", "attempt.view_own", "tool.launch", "tool_session.replay_own"];
    private static readonly string[] TeacherPermissions = ["offering.view", "offering.update", "assessment.manage", "assessment.view_published", "attempt.view_all", "attempt.mark", "attempt.result.finalize", "tool.launch", "tool_session.replay_all"];

    public Task Seed() => db.Transaction(async () =>
    {
        await db.Execute("SELECT pg_advisory_xact_lock(2672814605194510)");
        foreach (var code in PermissionCatalog.Codes)
        {
            var label = char.ToUpperInvariant(code[0]) + code[1..].Replace('.', ' ').Replace('_', ' ') + ".";
            await db.Execute("""
                INSERT INTO permissions (code, description) VALUES (@code, @label)
                ON CONFLICT (code) DO UPDATE SET description = excluded.description
                """, new { code, label });
        }
        if (!Configuration.IsDemo(config)) return;

        var now = DateTime.UtcNow;
        var institution = InstitutionId;
        await db.Execute("""
            INSERT INTO institutions (id, name, website, created_at, updated_at)
            VALUES (@institution, 'Lernumi Demo', 'https://example.com', now(), now()) ON CONFLICT (id) DO NOTHING
            """, new { institution });
        await CreateSubject(institution, "COMP1000", "Introduction to Computer Programming");
        await CreateSubject(institution, "COMP1010", "Fundamentals of Computer Science");
        var admin = await CreateUser("admin", "Demo Administrator", true);
        var teacher = await CreateUser("teacher", "Demo Teacher", false);
        var student = await CreateUser("student", "Demo Student", false);
        var year = (short)now.Year;
        var term = await db.Context.StudyTerms.SingleOrDefaultAsync(row => row.InstitutionId == institution && row.Year == year && row.Session == 1);
        if (term is null)
        {
            term = new StudyTerm { Id = Guid.CreateVersion7(), InstitutionId = institution, Year = year, Session = 1, CreatedAt = now, UpdatedAt = now };
            await db.Add(term);
        }
        var termId = term.Id;
        var start = new DateTime(year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(-1);
        const string teachingPeriod = "Demo teaching period";
        if (!await db.Context.StudyTermPeriods.AnyAsync(row => row.StudyTermId == termId && row.Name == teachingPeriod))
            await db.Add(new StudyTermPeriod { Id = Guid.CreateVersion7(), StudyTermId = termId, Name = teachingPeriod, Type = "TEACHING",
                StartAt = start, EndAt = start.AddMonths(3), CreatedAt = now, UpdatedAt = now });
        var subjectId = await db.Context.Subjects.Where(row => row.InstitutionId == institution && row.SubjectCode == "COMP1000")
            .Select(row => row.Id).SingleAsync();
        var offering = await db.Context.Offerings.SingleOrDefaultAsync(row => row.SubjectId == subjectId && row.TermId == termId);
        if (offering is null)
        {
            offering = new Offering { Id = Guid.CreateVersion7(), InstitutionId = institution, SubjectId = subjectId, TermId = termId, CreatedAt = now, UpdatedAt = now };
            await db.Add(offering);
        }
        var offeringId = offering.Id;
        await Grant("student", "Student", "PUBLIC", StudentPermissions, student, admin, offeringId);
        await Grant("teacher", "Teacher", "DISABLED", TeacherPermissions, teacher, admin, offeringId);
        await CreateAssessment(offeringId, "Demo programming assignment", "Create a workspace, work on your submission, then submit it for marking.", 100, now.AddDays(14), "Demo deadline");
        if (!await db.Context.PersonalWorkspaces.AnyAsync(row => row.UserId == student))
            await workspaces.CreatePersonal(student, "Personal notes");
        var calendarStart = new DateTime(year, now.Month, now.Day, now.Hour, 0, 0, DateTimeKind.Utc).AddDays(1);
        const string eventTitle = "Demo study session";
        if (!await db.Context.CalendarEvents.AnyAsync(row => row.UserId == student && row.Title == eventTitle))
            await db.Add(new CalendarEvent { Id = Guid.CreateVersion7(), UserId = student, OfferingId = offeringId, Title = eventTitle,
                Note = "Example event for API integration.", StartAt = calendarStart, EndAt = calendarStart.AddHours(1), CreatedAt = now, UpdatedAt = now });
        await CreateTool(admin, offeringId);
    });

    private Task<int> CreateSubject(Guid institution, string code, string name) => db.Execute("""
        INSERT INTO subjects (id, institution_id, subject_code, subject_name, created_at, updated_at)
        VALUES (@id, @institution, @code, @name, now(), now()) ON CONFLICT (institution_id, subject_code) DO NOTHING
        """, new { id = Guid.CreateVersion7(), institution, code, name });

    private async Task<Guid> CreateUser(string code, string name, bool admin)
    {
        var email = $"{code}@lernumi.test";
        var existingId = await db.Context.Users.Where(row => row.Email == email).Select(row => (Guid?)row.Id).SingleOrDefaultAsync();
        if (existingId is { } existing) return existing;

        var now = DateTime.UtcNow;
        var hash = accounts.HashPassword(config["DEMO_PASSWORD"] ?? "LernumiDemo123!");
        var user = new UserAccount { Id = Guid.CreateVersion7(), Email = email, Name = name, Password = hash, IsAdmin = admin,
            IsActive = true, EmailVerifiedAt = now, CreatedAt = now, UpdatedAt = now };
        await db.Add(user);
        return user.Id;
    }

    private async Task Grant(string code, string name, string mode, string[] permissions, Guid user, Guid admin, Guid offering)
    {
        var canonical = $"offering:{code}";
        var institution = InstitutionId;
        var now = DateTime.UtcNow;
        var roleId = await db.Context.Roles.Where(row => row.InstitutionId == institution && row.RoleCode == canonical)
            .Select(row => (Guid?)row.Id).SingleOrDefaultAsync();
        if (roleId is null)
        {
            var legacyCode = code.ToUpperInvariant();
            roleId = await db.Context.Roles.Where(row => row.InstitutionId == institution && row.RoleCode == legacyCode && row.ScopeType == "OFFERING")
                .Select(row => (Guid?)row.Id).SingleOrDefaultAsync();
            if (roleId is { } legacyId)
                await db.Context.Roles.Where(row => row.Id == legacyId).ExecuteUpdateAsync(set => set.SetProperty(row => row.RoleCode, canonical).SetProperty(row => row.UpdatedAt, now));
            else
            {
                var role = new AccessRole { Id = Guid.CreateVersion7(), InstitutionId = institution, RoleCode = canonical, RoleName = name,
                    ScopeType = "OFFERING", RequestMode = mode, CreatedAt = now, UpdatedAt = now };
                await db.Add(role);
                roleId = role.Id;
            }
        }
        await db.Context.RolePermissions.Where(row => row.RoleId == roleId && !permissions.Contains(row.PermissionCode)).ExecuteDeleteAsync();
        await db.Execute("INSERT INTO role_permissions (role_id, permission_code) SELECT @roleId, unnest(@permissions) ON CONFLICT DO NOTHING", new { roleId, permissions });
        var assignmentId = await db.Context.RoleAssignments.Where(row => row.UserId == user && row.RoleId == roleId && row.RevokedAt == null)
            .Select(row => (Guid?)row.Id).SingleOrDefaultAsync();
        if (assignmentId is null)
        {
            var assignment = new RoleAssignment { Id = Guid.CreateVersion7(), UserId = user, RoleId = roleId.Value, GrantedById = admin,
                GrantedAt = now, CreatedAt = now, UpdatedAt = now };
            await db.Add(assignment);
            assignmentId = assignment.Id;
        }
        await db.Execute("""
            INSERT INTO scope_assignments (id, role_assignment_id, offering_id, granted_by_id, created_at, updated_at)
            VALUES (@id, @assignment, @offering, @admin, now(), now())
            ON CONFLICT (role_assignment_id, offering_id) WHERE revoked_at IS NULL DO NOTHING
            """, new { id = Guid.CreateVersion7(), assignment = assignmentId, offering, admin });
    }

    private async Task<Guid> CreateAssessment(Guid offering, string name, string description, int weight, DateTime? due, string expectedDue)
    {
        var existingId = await db.Context.Assessments.Where(row => row.OfferingId == offering && row.Name == name)
            .OrderBy(row => row.Id).Select(row => (Guid?)row.Id).FirstOrDefaultAsync();
        if (existingId is { } existing) return existing;

        var now = DateTime.UtcNow;
        var assessment = new Assessment { Id = Guid.CreateVersion7(), OfferingId = offering, Name = name, Description = description,
            Weight = weight, PublishAt = now.AddDays(-1), DueAt = due, ExpectedDue = expectedDue, CreatedAt = now, UpdatedAt = now };
        await db.Add(assessment);
        return assessment.Id;
    }

    private async Task CreateTool(Guid admin, Guid offering)
    {
        var now = DateTime.UtcNow;
        var tool = await db.Context.Tools.SingleOrDefaultAsync(row => row.Code == "demo-api-probe");
        if (tool is null)
        {
            tool = new Tool { Id = Guid.CreateVersion7(), Code = "demo-api-probe", Name = "Demo API probe",
                Description = "A small local tool that displays its authorized runtime context.", CreatedAt = now, UpdatedAt = now };
            await db.Add(tool);
        }
        var toolId = tool.Id;
        var assessment = await CreateAssessment(offering, "Demo tool practice", "Open the demo tool to inspect your workspace, mode and capabilities.", 0, null, "Local practice");
        await db.Execute("INSERT INTO assessment_allow_tools (assessment_id, tool_id) VALUES (@assessment, @toolId) ON CONFLICT DO NOTHING", new { assessment, toolId });
        if (!await db.Context.ToolVersions.AnyAsync(row => row.ToolId == toolId && row.Version == "1.0.0"))
        {
            using var bytes = new MemoryStream();
            using (var archive = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
            {
                var directory = Path.Combine(environment.ContentRootPath, "resources", "demo-tool");
                foreach (var name in new[] { "tool.json", "index.html", "app.js" })
                    archive.CreateEntryFromFile(Path.Combine(directory, name), name);
            }
            bytes.Position = 0;
            var zip = new FormFile(bytes, 0, bytes.Length, "file", "demo-api-probe-1.0.0.zip") { Headers = new HeaderDictionary(), ContentType = "application/zip" };
            await packages.Upload(admin, toolId, zip, "Local runtime connectivity fixture.", tool.ActiveVersionId is null);
        }
    }
}
