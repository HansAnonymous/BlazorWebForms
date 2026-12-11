using System.Text.Json;
using BlazorWebForms.Core.Models;

namespace BlazorWebForms.Core.Services;

/// <summary>Reads configured actions from form settings without interpreting host-specific settings.</summary>
public static class WorkflowActionConfiguration
{
    public const string LegacyNotificationId = "__legacy_finalized_notification";
    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static IReadOnlyList<WorkflowActionDefinition> Read(FormDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (!definition.Metadata.TryGetValue("form.settings", out var json) || string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException("Invalid form settings configuration.");
            var properties = document.RootElement.EnumerateObject()
                .Where(property => string.Equals(property.Name, "workflowActions", StringComparison.OrdinalIgnoreCase)).ToList();
            if (properties.Count == 0) return [];
            if (properties.Count != 1 || properties[0].Name != "workflowActions" || properties[0].Value.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("Invalid workflow actions configuration.");
            var actions = properties[0].Value.Deserialize<List<WorkflowActionDefinition>>(Options)
                ?? throw new InvalidOperationException("Invalid workflow actions configuration.");
            if (actions.Any(action => action is not null && action.Id == LegacyNotificationId))
                throw new InvalidOperationException("The legacy notification action ID is reserved.");
            return actions;
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("Invalid workflow actions configuration.", ex);
        }
    }
}
