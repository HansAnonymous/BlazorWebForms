namespace BlazorWebForms.Core.Models;

/// <summary>A uniquely identified workflow event and its immutable execution snapshot.</summary>
public sealed class WorkflowEventRecord
{
    public Guid Id { get; set; }
    public Guid EntryId { get; set; }
    public string Trigger { get; set; } = string.Empty;
    public DateTimeOffset OccurredUtc { get; set; }
    public string SnapshotJson { get; set; } = string.Empty;
}
