namespace Lernumi.Api.Workspaces;

public sealed class Workspace
{
    public Guid Id { get; set; }
    public string Name { get; set; } = null!;
    public DateTime? LastOpenedAt { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

public sealed class PersonalWorkspace
{
    public Guid WorkspaceId { get; set; }
    public Guid UserId { get; set; }
}

public sealed class AssignmentWorkspace
{
    public Guid WorkspaceId { get; set; }
    public Guid AttemptId { get; set; }
}

public sealed class Document
{
    public Guid Id { get; set; }
    public Guid WorkspaceId { get; set; }
    public string Name { get; set; } = null!;
    public Guid? ParentFolderId { get; set; }
    public string EntryKind { get; set; } = null!;
    public string? ContentHash { get; set; }
    public string? ContentKey { get; set; }
    public string? MimeType { get; set; }
    public int? SizeBytes { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}
