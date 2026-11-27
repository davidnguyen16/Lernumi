namespace Lernumi.Api.Learning;

public sealed class AssessmentGroup
{
    public Guid Id { get; set; }
    public Guid AssessmentId { get; set; }
    public string Name { get; set; } = "";
    public Guid CreatedById { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

public sealed class AssessmentGroupMember
{
    public Guid Id { get; set; }
    public Guid GroupId { get; set; }
    public Guid AssessmentId { get; set; }
    public Guid UserId { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

public sealed class AssessmentAttempt
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public Guid AssessmentId { get; set; }
    public Guid? GroupId { get; set; }
    public DateTime StartAt { get; set; }
    public DateTime? SubmitAt { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

public sealed class AssessmentAttemptMark
{
    public Guid Id { get; set; }
    public Guid AttemptId { get; set; }
    public Guid MarkedById { get; set; }
    public decimal? Score { get; set; }
    public decimal OutOf { get; set; }
    public string? Feedback { get; set; }
    public string Status { get; set; } = "DRAFT";
    public Guid? SupersedesMarkId { get; set; }
    public DateTime? SubmittedAt { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

public sealed class AssessmentAttemptResult
{
    public Guid AttemptId { get; set; }
    public Guid MarkId { get; set; }
    public Guid FinalisedById { get; set; }
    public DateTime FinalisedAt { get; set; }
    public string? Note { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

public sealed class AssessmentPlan
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public Guid AssessmentId { get; set; }
    public DateOnly StartDate { get; set; }
    public DateOnly EndDate { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

public sealed class CalendarEvent
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public Guid? OfferingId { get; set; }
    public string Title { get; set; } = "";
    public string? Note { get; set; }
    public DateTime StartAt { get; set; }
    public DateTime EndAt { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}
