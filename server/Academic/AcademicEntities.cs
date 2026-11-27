namespace Lernumi.Api.Academic;

public interface IAcademicRecord
{
    Guid Id { get; set; }
    DateTime? CreatedAt { get; set; }
    DateTime? UpdatedAt { get; set; }
}

public sealed class Institution : IAcademicRecord
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public string? Website { get; set; }
    public string? LogoKey { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

public sealed class Subject : IAcademicRecord
{
    public Guid Id { get; set; }
    public Guid InstitutionId { get; set; }
    public string SubjectCode { get; set; } = "";
    public string SubjectName { get; set; } = "";
    public string? SubjectDescription { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

public sealed class StudyTerm : IAcademicRecord
{
    public Guid Id { get; set; }
    public Guid InstitutionId { get; set; }
    public short Year { get; set; }
    public short Session { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

public sealed class StudyTermPeriod : IAcademicRecord
{
    public Guid Id { get; set; }
    public Guid StudyTermId { get; set; }
    public string Name { get; set; } = "";
    public string Type { get; set; } = "";
    public DateTime StartAt { get; set; }
    public DateTime EndAt { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

public sealed class Offering : IAcademicRecord
{
    public Guid Id { get; set; }
    public Guid InstitutionId { get; set; }
    public Guid SubjectId { get; set; }
    public Guid TermId { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

public sealed class Assessment : IAcademicRecord
{
    public Guid Id { get; set; }
    public Guid OfferingId { get; set; }
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public decimal Weight { get; set; }
    public bool Hurdle { get; set; }
    public bool IsGroup { get; set; }
    public DateTime? PublishAt { get; set; }
    public DateTime? DueAt { get; set; }
    public string? ExpectedDue { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

public sealed class AssessmentAllowedTool
{
    public Guid AssessmentId { get; set; }
    public Guid ToolId { get; set; }
}
