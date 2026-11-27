using Lernumi.Api.Learning;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Lernumi.Api.Persistence;

public sealed partial class LernumiDbContext
{
    public DbSet<AssessmentGroup> AssessmentGroups => Set<AssessmentGroup>();
    public DbSet<AssessmentGroupMember> AssessmentGroupMembers => Set<AssessmentGroupMember>();
    public DbSet<AssessmentAttempt> AssessmentAttempts => Set<AssessmentAttempt>();
    public DbSet<AssessmentAttemptMark> AssessmentAttemptMarks => Set<AssessmentAttemptMark>();
    public DbSet<AssessmentAttemptResult> AssessmentAttemptResults => Set<AssessmentAttemptResult>();
    public DbSet<AssessmentPlan> AssessmentPlans => Set<AssessmentPlan>();
    public DbSet<CalendarEvent> CalendarEvents => Set<CalendarEvent>();

    static partial void ConfigureLearning(ModelBuilder model)
    {
        MapLearningRecord<AssessmentGroup>(model, "assessment_groups").Property(row => row.Name).HasMaxLength(120);
        MapLearningRecord<AssessmentGroupMember>(model, "assessment_group_members");
        var attempts = MapLearningRecord<AssessmentAttempt>(model, "assessment_attempts");
        attempts.Property(row => row.StartAt).HasPrecision(0);
        attempts.Property(row => row.SubmitAt).HasPrecision(0);

        var marks = MapLearningRecord<AssessmentAttemptMark>(model, "assessment_attempt_marks");
        marks.Property(row => row.Score).HasPrecision(10, 2);
        marks.Property(row => row.OutOf).HasPrecision(10, 2);
        marks.Property(row => row.Status).HasMaxLength(20);
        marks.Property(row => row.SubmittedAt).HasPrecision(0);

        var results = MapLearningRecord<AssessmentAttemptResult>(model, "assessment_attempt_results", nameof(AssessmentAttemptResult.AttemptId));
        results.Property(row => row.FinalisedAt).HasPrecision(0);

        MapLearningRecord<AssessmentPlan>(model, "assessment_plans");
        var events = MapLearningRecord<CalendarEvent>(model, "calendar_events");
        events.Property(row => row.Title).HasMaxLength(120);
        events.Property(row => row.StartAt).HasPrecision(0);
        events.Property(row => row.EndAt).HasPrecision(0);
    }

    private static EntityTypeBuilder<T> MapLearningRecord<T>(ModelBuilder model, string table, string key = "Id") where T : class
    {
        var entity = model.Entity<T>().ToTable(table);
        entity.HasKey(key);
        entity.Property<Guid>(key).ValueGeneratedNever();
        entity.Property<DateTime?>("CreatedAt").HasPrecision(0);
        entity.Property<DateTime?>("UpdatedAt").HasPrecision(0);
        return entity;
    }
}
