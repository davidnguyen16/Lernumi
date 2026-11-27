using System.Security.Cryptography;
using System.Text.Json;
using Lernumi.Api.Academic;
using Lernumi.Api.Access;
using Lernumi.Api.Infrastructure;
using Lernumi.Api.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Lernumi.Api.Persistence;

internal sealed class E2eFixture(Db db, AccessService access, LocalStorage storage)
{
    private sealed record Manifest(Guid RunId, Guid AssessmentId, string AssessmentName, Guid InstitutionId, Guid OfferingId, Guid StudentId, Guid TeacherId);

    public async Task<object> Create(Guid runId)
    {
        var key = Key(runId);
        var assessmentName = Name(runId);
        var written = false;
        try
        {
            var manifest = await db.Transaction(async () =>
            {
                await Lock(runId);
                Check(!File.Exists(storage.FilePath(key)) && !await db.Context.Assessments.AnyAsync(row => row.Name == assessmentName), "This fixture run already exists.");
                var student = await DemoUser("student");
                var teacher = await DemoUser("teacher");
                var year = (short)DateTime.UtcNow.Year;
                var offerings = await (from offering in db.Context.Offerings
                    join institution in db.Context.Institutions on offering.InstitutionId equals institution.Id
                    join subject in db.Context.Subjects on offering.SubjectId equals subject.Id
                    join term in db.Context.StudyTerms on offering.TermId equals term.Id
                    where institution.Name == "Lernumi Demo" && subject.SubjectCode == "COMP1000" && term.Year == year && term.Session == 1
                    select new { offering.Id, offering.InstitutionId }).ToListAsync();
                Check(offerings.Count == 1, "Exactly one seeded COMP1000 offering is required.");
                var offeringId = offerings[0].Id;
                var institutionId = offerings[0].InstitutionId;
                foreach (var permission in new[] { "offering.view", "assessment.view_published", "attempt.start", "attempt.submit", "attempt.view_own" })
                    Check(await access.Can(student, permission, institutionId, offeringId), "The demo student lacks assessment access.");
                foreach (var permission in new[] { "offering.view", "assessment.view", "attempt.mark", "attempt.result.finalize" })
                    Check(await access.Can(teacher, permission, institutionId, offeringId), "The demo teacher lacks marking access.");

                var id = Guid.CreateVersion7();
                var now = DateTime.UtcNow;
                await db.Add(new Assessment
                {
                    Id = id, OfferingId = offeringId, Name = assessmentName,
                    Description = "Temporary browser-test submission. Removed by its owning E2E run.",
                    PublishAt = now.AddMinutes(-1), DueAt = now.AddDays(1), CreatedAt = now, UpdatedAt = now
                });
                var record = new Manifest(runId, id, assessmentName, institutionId, offeringId, student, teacher);
                await storage.WriteAsync(key, JsonSerializer.SerializeToUtf8Bytes(record, JsonSerializerOptions.Web));
                written = true;
                return record;
            });
            return new { runId, assessmentId = manifest.AssessmentId, assessmentName, institutionId = manifest.InstitutionId, offeringId = manifest.OfferingId };
        }
        catch
        {
            if (written) storage.Delete(key);
            throw;
        }
    }

    public async Task<object> Cleanup(Guid runId)
    {
        var key = Key(runId);
        var blobs = await db.Transaction(async () =>
        {
            await Lock(runId);
            var manifestPath = storage.FilePath(key);
            if (!File.Exists(manifestPath)) return Array.Empty<string>();
            var manifest = JsonSerializer.Deserialize<Manifest>(await File.ReadAllTextAsync(manifestPath), JsonSerializerOptions.Web);
            Check(manifest is not null && manifest.RunId == runId && manifest.AssessmentName == Name(runId)
                && manifest.AssessmentId != Guid.Empty && manifest.InstitutionId != Guid.Empty && manifest.OfferingId != Guid.Empty
                && manifest.StudentId != Guid.Empty && manifest.TeacherId != Guid.Empty, "Fixture ownership manifest mismatch.");
            var assessmentId = manifest!.AssessmentId;
            var assessment = await db.One("""
                SELECT a.*, o.institution_id, i.name institution_name, s.subject_code
                FROM assessments a JOIN offerings o ON o.id = a.offering_id
                JOIN institutions i ON i.id = o.institution_id JOIN subjects s ON s.id = o.subject_id
                WHERE a.id = @assessmentId FOR UPDATE OF a
                """, new { assessmentId });
            if (assessment is null) return Array.Empty<string>();
            Check(assessment.Str("name") == manifest.AssessmentName && assessment.Id("offering_id") == manifest.OfferingId
                && assessment.Get<decimal>("weight") == 0 && !assessment.Get<bool>("is_group")
                && assessment.Id("institution_id") == manifest.InstitutionId && assessment.Str("institution_name") == "Lernumi Demo"
                && assessment.Str("subject_code") == "COMP1000", "Fixture assessment or offering ownership mismatch.");
            Check(await DemoUser("student") == manifest.StudentId && await DemoUser("teacher") == manifest.TeacherId, "Fixture demo account ownership mismatch.");
            var attempts = await db.Query("SELECT id, user_id, group_id FROM assessment_attempts WHERE assessment_id = @assessmentId FOR UPDATE", new { assessmentId });
            Check(attempts.All(row => row.Id("user_id") == manifest.StudentId && row.GuidOrNull("group_id") is null)
                && !await db.Context.AssessmentGroups.AnyAsync(row => row.AssessmentId == assessmentId),
                "Unexpected participants used the temporary assessment.");
            var attemptIds = attempts.Select(row => row.Id()).ToArray();
            var teacher = manifest.TeacherId;
            var marks = db.Context.AssessmentAttemptMarks.Where(row => attemptIds.Contains(row.AttemptId));
            var results = db.Context.AssessmentAttemptResults.Where(row => attemptIds.Contains(row.AttemptId));
            Check(!await marks.AnyAsync(row => row.MarkedById != teacher) && !await results.AnyAsync(row => row.FinalisedById != teacher),
                "Unexpected markers used the fixture.");
            var workspaceIds = await db.Context.AssignmentWorkspaces.Where(row => attemptIds.Contains(row.AttemptId))
                .Select(row => row.WorkspaceId).ToArrayAsync();
            Check(!await db.Context.PersonalWorkspaces.AnyAsync(row => workspaceIds.Contains(row.WorkspaceId)),
                "Fixture workspace is unexpectedly shared with personal data.");
            var ownedBlobs = workspaceIds.SelectMany(id => FindBlobs(storage, id)).ToArray();

            await results.ExecuteDeleteAsync();
            await marks.ExecuteUpdateAsync(set => set.SetProperty(row => row.SupersedesMarkId, (Guid?)null));
            await marks.ExecuteDeleteAsync();
            await db.Context.Workspaces.Where(row => workspaceIds.Contains(row.Id)).ExecuteDeleteAsync();
            await db.Context.AssessmentAttempts.Where(row => row.AssessmentId == assessmentId).ExecuteDeleteAsync();
            await db.Context.Assessments.Where(row => row.Id == assessmentId).ExecuteDeleteAsync();
            return ownedBlobs;
        });
        foreach (var blob in blobs) storage.Delete(blob);
        storage.Delete(key);
        return new { runId, cleaned = true };
    }

    internal static IEnumerable<string> FindBlobs(LocalStorage storage, Guid workspace)
    {
        var prefix = $"documents/{workspace}";
        var directory = storage.FilePath(prefix);
        if (!Directory.Exists(directory)) return [];
        return Directory.EnumerateFiles(directory, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint })
            .Select(file => Path.GetRelativePath(directory, file).Split(Path.DirectorySeparatorChar))
            .Select(parts =>
            {
                Check(parts.Length == 2 && Guid.TryParseExact(parts[0], "D", out _) && parts[1].Length == SHA256.HashSizeInBytes * 2
                    && parts[1].All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f'), "Unexpected fixture content path.");
                return $"{prefix}/{parts[0]}/{parts[1]}";
            });
    }

    private async Task<Guid> DemoUser(string account)
    {
        var email = $"{account}@lernumi.test";
        var user = await db.Context.Users.Where(row => row.Email == email && row.IsActive && !row.IsAdmin)
            .Select(row => (Guid?)row.Id).SingleOrDefaultAsync();
        return user ?? throw new InvalidOperationException("Seed the local demo student and teacher before running browser tests.");
    }

    private Task<int> Lock(Guid runId) => db.Execute("SELECT pg_advisory_xact_lock(hashtextextended(@key, 0))", new { key = Key(runId) });
    private static string Key(Guid runId) => $"e2e-fixtures/{runId}.json";
    private static string Name(Guid runId) => $"E2E assessment {runId}";
    private static void Check(bool valid, string message)
    {
        if (!valid) throw new InvalidOperationException(message);
    }
}
