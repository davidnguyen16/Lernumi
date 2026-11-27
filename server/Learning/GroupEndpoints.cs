using System.Net.Mail;
using System.Text.Json;
using Lernumi.Api.Academic;
using Lernumi.Api.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Lernumi.Api.Learning;

internal sealed partial class LearningEndpoints
{
    internal async Task<IResult> Groups(Guid assessmentId)
    {
        var assessment = await FindAssessment(assessmentId);
        var (_, manager) = await GroupAccess(assessment);
        var actor = Actor;
        var rows = await db.Context.AssessmentGroups.Where(row => row.AssessmentId == assessmentId && (manager ||
            db.Context.AssessmentGroupMembers.Any(member => member.GroupId == row.Id && member.UserId == actor)))
            .OrderBy(row => row.Name).ThenBy(row => row.Id).ToListAsync();
        var groups = new List<object>(rows.Count);
        foreach (var group in rows) groups.Add(await GroupData(group));
        return HttpApi.Json(new { groups });
    }

    internal async Task<IResult> Group(Guid assessmentId, Guid groupId)
    {
        var assessment = await FindAssessment(assessmentId);
        var group = await FindGroup(groupId);
        var (_, manager) = await GroupAccess(assessment);
        EnsureGroupAssessment(group, assessmentId);
        if (!manager && !await GroupHasMember(groupId, Actor)) throw HttpApi.Error(404, "Group not found.");
        return HttpApi.Json(new { group = await GroupData(group) });
    }

    internal async Task<IResult> WriteGroup(Guid assessmentId, Guid? groupId = null)
    {
        await FindAssessment(assessmentId);
        if (groupId.HasValue) await FindGroup(groupId.Value);
        var input = await Body();
        var update = groupId.HasValue;
        var name = input.Text("name", 120, required: !HttpMethods.IsPatch(Request.Method));
        var ids = input.IdArray("memberIds", 1, 100);
        var emails = ReadMemberEmails(input);
        if (input.Has("memberIds") && input.Has("memberEmails"))
        {
            input.Reject("memberIds", "The member ids field is prohibited.");
            input.Reject("memberEmails", "The member emails field is prohibited.");
        }
        input.Complete();
        var actor = Actor;
        try
        {
            var row = await db.Transaction(async () =>
            {
                var assessment = await FindAssessment(assessmentId, writeLock: true);
                var (offering, manager) = await GroupAccess(assessment);
                var group = groupId.HasValue ? await FindGroup(groupId.Value, writeLock: true) : null;
                if (group != null) await EnsureEditable(group, assessmentId, manager);

                var now = DateTime.UtcNow;
                if (group == null || input.Has("memberIds") || input.Has("memberEmails"))
                {
                    var members = input.Has("memberEmails") ? await ResolveMemberEmails(emails, offering) : ids;
                    if (group == null && (!manager || members.Length == 0)) members = [.. members, actor];
                    if (group != null && !manager)
                    {
                        var creator = group.CreatedById;
                        if (input.Has("memberEmails")) members = [.. members, creator];
                        if (!members.Contains(creator))
                            throw HttpApi.Invalid("memberIds", "The group creator must remain a member.");
                    }
                    members = members.Distinct().ToArray();
                    await ValidateGroupMembers(members, offering);
                    if (group == null)
                    {
                        group = new AssessmentGroup
                        {
                            Id = Guid.CreateVersion7(), AssessmentId = assessmentId, Name = name!, CreatedById = actor,
                            CreatedAt = now, UpdatedAt = now
                        };
                        await db.Add(group);
                    }
                    var id = group.Id;
                    await db.Context.AssessmentGroupMembers.Where(row => row.GroupId == id && !members.Contains(row.UserId)).ExecuteDeleteAsync();
                    foreach (var member in members) await db.Execute("""
                        insert into assessment_group_members (id, group_id, assessment_id, user_id, created_at, updated_at)
                        values (@memberId, @id, @assessmentId, @member, @now, @now) on conflict (group_id, user_id) do nothing
                        """, new { id, assessmentId, member, now, memberId = Guid.CreateVersion7() });
                }
                if (update && input.Has("name"))
                    await db.Context.AssessmentGroups.Where(row => row.Id == groupId).ExecuteUpdateAsync(setters => setters
                        .SetProperty(row => row.Name, name!).SetProperty(row => row.UpdatedAt, now));
                return await FindGroup((group ?? throw HttpApi.Missing()).Id);
            });
            return HttpApi.Json(new { group = await GroupData(row) }, update ? 200 : 201);
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw HttpApi.Invalid("memberIds", "A member already belongs to a group for this assessment.");
        }
    }

    internal async Task<IResult> DeleteGroup(Guid assessmentId, Guid groupId)
    {
        await Body();
        await db.Transaction(async () =>
        {
            var assessment = await FindAssessment(assessmentId, writeLock: true);
            var group = await FindGroup(groupId, writeLock: true);
            var (_, manager) = await GroupAccess(assessment);
            await EnsureEditable(group, assessmentId, manager);
            await db.Context.AssessmentGroups.Where(row => row.Id == groupId).ExecuteDeleteAsync();
        });
        return Results.NoContent();
    }

    private async Task<AssessmentGroup> FindGroup(Guid id, bool writeLock = false)
    {
        var query = db.Context.AssessmentGroups;
        return (writeLock
            ? await query.FromSqlInterpolated($"select * from assessment_groups where id = {id} for update").FirstOrDefaultAsync()
            : await query.FirstOrDefaultAsync(row => row.Id == id)) ?? throw HttpApi.Missing();
    }

    private static void EnsureGroupAssessment(AssessmentGroup group, Guid assessmentId)
    {
        if (group.AssessmentId != assessmentId) throw HttpApi.Error(404, "Group not found.");
    }

    private Task<bool> LockedGroup(Guid id) => db.Context.AssessmentAttempts.AnyAsync(row => row.GroupId == id);

    private Task<bool> GroupHasMember(Guid group, Guid actor) =>
        db.Context.AssessmentGroupMembers.AnyAsync(row => row.GroupId == group && row.UserId == actor);

    private Task<List<MemberSummary>> GroupMembers(Guid groupId) => (from member in db.Context.AssessmentGroupMembers
        join user in db.Context.Users on member.UserId equals user.Id
        where member.GroupId == groupId
        select new MemberSummary(member.Id, member.UserId, user.Name, user.Email)).ToListAsync();

    private async Task<object> GroupData(AssessmentGroup group)
    {
        var id = group.Id;
        var members = await GroupMembers(id);
        return new
        {
            id, assessmentId = group.AssessmentId, name = group.Name, createdById = group.CreatedById,
            locked = await LockedGroup(id),
            members = members.Select(member => new { id = member.Id, userId = member.UserId, displayName = member.Name, email = member.Email }),
            createdAt = HttpApi.Iso(group.CreatedAt), updatedAt = HttpApi.Iso(group.UpdatedAt)
        };
    }

    private async Task<(OfferingSummary Offering, bool Manager)> GroupAccess(Assessment assessment)
    {
        if (!assessment.IsGroup) throw HttpApi.Error(409, "This assessment uses individual attempts.");
        var offering = await FindOffering(assessment.OfferingId);
        var manager = await Can("assessment.update", offering);
        if (!manager)
        {
            await RequirePublished(assessment, offering);
            await Authorize("attempt.start", offering);
        }
        return (offering, manager);
    }

    private async Task EnsureEditable(AssessmentGroup group, Guid assessment, bool manager)
    {
        EnsureGroupAssessment(group, assessment);
        if (!manager && group.CreatedById != Actor)
            throw HttpApi.Error(403, "Only the group creator or an assessment manager can change the group.");
        if (await LockedGroup(group.Id))
            throw HttpApi.Error(409, "Group membership is fixed after the first attempt starts.");
    }

    private async Task<bool> EligibleMember(Guid user, OfferingSummary offering) =>
        await Can("offering.view", offering, user) &&
        await Can("assessment.view_published", offering, user) &&
        await Can("attempt.start", offering, user) &&
        await Can("attempt.view_own", offering, user);

    private async Task ValidateGroupMembers(Guid[] members, OfferingSummary offering)
    {
        var count = await db.Context.Users.CountAsync(user => members.Contains(user.Id));
        if (count != members.Length) throw HttpApi.Invalid("memberIds", "Every member must be an existing user.");
        foreach (var user in members)
            if (!await EligibleMember(user, offering)) throw HttpApi.Invalid("memberIds", "Every member needs active access to this assessment.");
    }

    private async Task<Guid[]> ResolveMemberEmails(string[] emails, OfferingSummary offering)
    {
        const string error = "Every member must have active access to this assessment.";
        var users = await db.Context.Users.Where(user => user.IsActive && emails.Contains(user.Email)).Select(user => user.Id).ToArrayAsync();
        if (users.Length != emails.Length) throw HttpApi.Invalid("memberEmails", error);
        foreach (var user in users)
            if (!await EligibleMember(user, offering)) throw HttpApi.Invalid("memberEmails", error);
        return users;
    }

    private sealed record MemberSummary(Guid Id, Guid UserId, string Name, string Email);

    private static string[] ReadMemberEmails(DomainInput input)
    {
        var values = new List<string>();
        var emails = input.Array("memberEmails", 0, 100);
        for (var i = 0; i < emails.Length; i++)
        {
            var email = emails[i].ValueKind == JsonValueKind.String ? emails[i].GetString()?.Trim().ToLowerInvariant() : null;
            if (email == null || email.Length > 254 || !MailAddress.TryCreate(email, out var address) || address.Address != email)
                input.Reject($"memberEmails.{i}", $"The memberEmails.{i} field must be a valid email address.");
            else if (values.Contains(email)) input.Reject($"memberEmails.{i}", $"The memberEmails.{i} field has a duplicate value.");
            else values.Add(email);
        }
        return values.ToArray();
    }
}
