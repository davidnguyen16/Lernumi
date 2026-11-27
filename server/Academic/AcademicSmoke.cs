using System.Net.Http.Json;
using System.Text.Json;
using Lernumi.Api.Infrastructure;

namespace Lernumi.Api.Academic;

internal static class AcademicSmoke
{
    public static async Task Run(SmokeTest.Browser admin, SmokeTest.Browser teacher, SmokeTest.Browser student,
        Guid demoInstitution, Guid demoOffering)
    {
        await AcademicResources(admin, demoInstitution);
        await CalendarEvent(student, teacher, demoOffering);
        Console.WriteLine("OK academic parent scoping, assessment weight validation and calendar ownership");
    }

    private static async Task AcademicResources(SmokeTest.Browser browser, Guid otherInstitution)
    {
        var cleanup = new Stack<string>();
        async Task<JsonElement> Create(string path, object body)
        {
            var created = (await browser.Send("POST", path, 201, JsonContent.Create(body))).Json.GetProperty("data");
            cleanup.Push($"{path}/{created.GetProperty("id").GetGuid()}");
            return created;
        }

        try
        {
            var institution = (await Create("/api/v1/admin/institutions", new { name = $"HTTP smoke {Guid.CreateVersion7()}" }))
                .GetProperty("id").GetGuid();
            var scoped = $"/api/v1/institutions/{institution}";
            var subjects = scoped + "/subjects";
            var subject = await Create(subjects, new { subjectCode = " check-100 ", subjectName = "Verification" });
            var subjectId = subject.GetProperty("id").GetGuid();
            if (subject.GetProperty("subjectCode").GetString() != "CHECK-100") throw new InvalidOperationException("Subject code was not normalized.");
            await browser.Send("GET", $"/api/v1/institutions/{otherInstitution}/subjects/{subjectId}", 404);

            var term = await Create(scoped + "/terms", new
            {
                year = 2026, session = 1,
                periods = new[] { new { name = "Teaching", type = "TEACHING", startAt = "2026-02-01", endAt = "2026-03-01" } }
            });
            var termId = term.GetProperty("id").GetGuid();
            var period = term.GetProperty("periods")[0].GetProperty("id").GetGuid();
            var invalidPeriod = await browser.Send("PATCH", $"{scoped}/terms/{termId}/periods/{period}", 422,
                JsonContent.Create(new { endAt = "2026-01-01" }));
            ValidationField(invalidPeriod, "endAt");
            var offering = (await Create(scoped + "/offerings", new { subjectId, termId })).GetProperty("id").GetGuid();
            var assessments = $"{scoped}/offerings/{offering}/assessments";
            await Create(assessments, new { name = "Verification assessment", weight = 75.05m });
            var overflow = await browser.Send("POST", assessments, 422, JsonContent.Create(new { name = "Overflow", weight = 24.96m }));
            ValidationField(overflow, "weight");
            var list = (await browser.Send("GET", assessments + "?perPage=1", 200)).Json;
            if (list.GetProperty("meta").GetProperty("total").GetInt32() != 1)
                throw new InvalidOperationException("Rejected assessment changed the offering.");
        }
        finally
        {
            foreach (var path in cleanup) await browser.Send("DELETE", path, 204);
        }
    }

    private static async Task CalendarEvent(SmokeTest.Browser owner, SmokeTest.Browser other, Guid offeringId)
    {
        const string events = "/api/v1/me/calendar-events";
        var created = await owner.Send("POST", events, 201, JsonContent.Create(new
        {
            offeringId, title = $"HTTP smoke {Guid.CreateVersion7()}",
            startAt = "2026-11-01T10:00:00+11:00", endAt = "2026-11-01T11:00:00+11:00"
        }));
        var item = created.Json.GetProperty("event");
        var path = $"{events}/{item.GetProperty("id").GetGuid()}";
        try
        {
            if (item.GetProperty("startAt").GetString() != "2026-10-31T23:00:00.000000Z")
                throw new InvalidOperationException("Calendar event did not preserve the supplied timezone offset.");
            await other.Send("DELETE", path, 404);
            var invalidDuration = await owner.Send("PATCH", path, 422, JsonContent.Create(new { endAt = "2026-11-03T11:00:00+11:00" }));
            ValidationField(invalidDuration, "endAt");
            await owner.Send("PATCH", path, 200, JsonContent.Create(new { note = "Verified" }));
        }
        finally
        {
            await owner.Send("DELETE", path, 204);
        }
    }

    private static void ValidationField(SmokeTest.Response response, string field)
    {
        if (!response.Json.GetProperty("errors").TryGetProperty(field, out _))
            throw new InvalidOperationException($"Expected validation for {field}.");
    }
}
