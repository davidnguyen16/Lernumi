using Lernumi.Api.Academic;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Lernumi.Api.Persistence;

public sealed partial class LernumiDbContext
{
    public DbSet<Institution> Institutions => Set<Institution>();
    public DbSet<Subject> Subjects => Set<Subject>();
    public DbSet<StudyTerm> StudyTerms => Set<StudyTerm>();
    public DbSet<StudyTermPeriod> StudyTermPeriods => Set<StudyTermPeriod>();
    public DbSet<Offering> Offerings => Set<Offering>();
    public DbSet<Assessment> Assessments => Set<Assessment>();
    public DbSet<AssessmentAllowedTool> AssessmentAllowedTools => Set<AssessmentAllowedTool>();

    static partial void ConfigureAcademic(ModelBuilder model)
    {
        var institutions = MapAcademicRecord<Institution>(model, "institutions");
        institutions.Property(row => row.Name).HasMaxLength(200);
        institutions.Property(row => row.Website).HasMaxLength(2048);
        institutions.Property(row => row.LogoKey).HasMaxLength(2048);

        var subjects = MapAcademicRecord<Subject>(model, "subjects");
        subjects.Property(row => row.SubjectCode).HasMaxLength(20);
        subjects.Property(row => row.SubjectName).HasMaxLength(200);
        subjects.Property(row => row.SubjectDescription).HasMaxLength(1000);

        MapAcademicRecord<StudyTerm>(model, "study_terms");
        var periods = MapAcademicRecord<StudyTermPeriod>(model, "study_term_periods");
        periods.Property(row => row.Name).HasMaxLength(120);
        periods.Property(row => row.Type).HasMaxLength(20);
        periods.Property(row => row.StartAt).HasPrecision(0);
        periods.Property(row => row.EndAt).HasPrecision(0);

        MapAcademicRecord<Offering>(model, "offerings");
        var assessments = MapAcademicRecord<Assessment>(model, "assessments");
        assessments.Property(row => row.Name).HasMaxLength(200);
        assessments.Property(row => row.Weight).HasPrecision(5, 2);
        assessments.Property(row => row.PublishAt).HasPrecision(0);
        assessments.Property(row => row.DueAt).HasPrecision(0);
        assessments.Property(row => row.ExpectedDue).HasMaxLength(500);

        model.Entity<AssessmentAllowedTool>().ToTable("assessment_allow_tools").HasKey(row => new { row.AssessmentId, row.ToolId });
    }

    private static EntityTypeBuilder<T> MapAcademicRecord<T>(ModelBuilder model, string table) where T : class, IAcademicRecord
    {
        var entity = model.Entity<T>().ToTable(table);
        entity.HasKey(nameof(IAcademicRecord.Id));
        entity.Property<Guid>(nameof(IAcademicRecord.Id)).ValueGeneratedNever();
        entity.Property<DateTime?>(nameof(IAcademicRecord.CreatedAt)).HasPrecision(0);
        entity.Property<DateTime?>(nameof(IAcademicRecord.UpdatedAt)).HasPrecision(0);
        return entity;
    }
}
