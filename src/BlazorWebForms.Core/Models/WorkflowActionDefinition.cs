namespace BlazorWebForms.Core.Models;

/// <summary>Names workflow events supported by the action dispatcher.</summary>
public static class WorkflowActionTriggers
{
    public const string Finalized = "Finalized";
}

/// <summary>An ordered action invoked when its trigger and optional condition match.</summary>
public sealed class WorkflowActionDefinition
{
    public string Id { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;
    public string Trigger { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public VisibilityConditionDefinition? Condition { get; set; }
    public Dictionary<string, string> Settings { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>Published form and persisted entry supplied to an action handler.</summary>
public sealed record WorkflowActionContext(FormAggregate Form, FormDefinition Definition, EntryRecord Entry);
