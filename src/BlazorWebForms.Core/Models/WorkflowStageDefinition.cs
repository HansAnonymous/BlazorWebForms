using System.Text.Json;
using System.Text.Json.Serialization;

namespace BlazorWebForms.Core.Models;

/// <summary>Identifies how a workflow stage is handled.</summary>
[JsonConverter(typeof(WorkflowStageTypeJsonConverter))]
public enum WorkflowStageType
{
    Handoff,
    Approver
}

/// <summary>Shared metadata for an ordered workflow stage.</summary>
public class WorkflowStageDefinition
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public WorkflowStageType Type { get; set; } = WorkflowStageType.Handoff;
    /// <summary>Approver definition referenced by an approver stage; stage IDs remain independent of approver IDs.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ApproverId { get; set; }
    public VisibilityConditionDefinition? Condition { get; set; }
    /// <summary>Allows the currently assigned participant to access this stage's conversation.</summary>
    public bool ConversationEnabled { get; set; }
}

/// <summary>Serializes stage types by name and rejects unknown values.</summary>
public sealed class WorkflowStageTypeJsonConverter : JsonConverter<WorkflowStageType>
{
    public override WorkflowStageType Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            var value = reader.GetString();
            if (string.Equals(value, nameof(WorkflowStageType.Handoff), StringComparison.OrdinalIgnoreCase)) return WorkflowStageType.Handoff;
            if (string.Equals(value, nameof(WorkflowStageType.Approver), StringComparison.OrdinalIgnoreCase)) return WorkflowStageType.Approver;
        }
        throw new JsonException("Invalid workflow stage type.");
    }

    public override void Write(Utf8JsonWriter writer, WorkflowStageType value, JsonSerializerOptions options)
    {
        if (!Enum.IsDefined(value)) throw new JsonException("Invalid workflow stage type.");
        writer.WriteStringValue(value.ToString());
    }
}
