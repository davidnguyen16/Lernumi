namespace Lernumi.Api.Tools;

public sealed class Tool
{
    public Guid Id { get; set; }
    public string Code { get; set; } = null!;
    public string Name { get; set; } = null!;
    public string? Description { get; set; }
    public string? CodeBaseLocation { get; set; }
    public Guid? ActiveVersionId { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

public sealed class ToolVersion
{
    public Guid Id { get; set; }
    public Guid ToolId { get; set; }
    public Guid CreatedById { get; set; }
    public string Version { get; set; } = null!;
    public string EntryPath { get; set; } = null!;
    public string Manifest { get; set; } = null!;
    public string ArchiveKey { get; set; } = null!;
    public string StoragePrefix { get; set; } = null!;
    public string Sha256 { get; set; } = null!;
    public int CompressedSize { get; set; }
    public int UnpackedSize { get; set; }
    public int FileCount { get; set; }
    public string? ReleaseNotes { get; set; }
    public DateTime CreatedAt { get; set; }
}

public sealed class AssignmentWorkSession
{
    public Guid Id { get; set; }
    public Guid AssignmentWorkspaceId { get; set; }
    public Guid ToolId { get; set; }
    public Guid ToolVersionId { get; set; }
    public Guid UserId { get; set; }
    public DateTime StartAt { get; set; }
    public DateTime? EndAt { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

public sealed class ToolRuntimeSession
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public string? LoginSessionId { get; set; }
    public Guid? RoleAssignmentId { get; set; }
    public Guid WorkspaceId { get; set; }
    public Guid ToolId { get; set; }
    public Guid ToolVersionId { get; set; }
    public Guid? WorkSessionId { get; set; }
    public string Mode { get; set; } = null!;
    public bool ReadOnly { get; set; }
    public string Capabilities { get; set; } = null!;
    public DateTime ExpiresAt { get; set; }
    public DateTime? RevokedAt { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

public sealed class EventBatch
{
    public Guid Id { get; set; }
    public Guid AssignmentWorkSessionId { get; set; }
    public Guid ClientBatchId { get; set; }
    public int SeqStart { get; set; }
    public int SeqEnd { get; set; }
    public DateTime ClientAt { get; set; }
    public DateTime ReceivedAt { get; set; }
    public string Events { get; set; } = null!;
    public string PayloadHash { get; set; } = null!;
    public string? PreviousChainHash { get; set; }
    public string ChainHash { get; set; } = null!;
}
