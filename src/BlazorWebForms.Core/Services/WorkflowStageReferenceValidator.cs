using System.Text.Json;
using BlazorWebForms.Core.Models;

namespace BlazorWebForms.Core.Services;

/// <summary>Validates approver references in a configured ordered workflow.</summary>
public static class WorkflowStageReferenceValidator
{
    public static void Validate(FormDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (!definition.Metadata.TryGetValue("form.settings", out var settings) || string.IsNullOrWhiteSpace(settings)) return;

        try
        {
            using var document = JsonDocument.Parse(settings);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException("Invalid form settings configuration.");
            if (!document.RootElement.TryGetProperty("handoffSteps", out var stages)) return;
            if (stages.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("Invalid handoff steps configuration.");

            var approverStages = stages.EnumerateArray().Where(stage =>
                stage.ValueKind == JsonValueKind.Object && stage.EnumerateObject().Any(property =>
                    string.Equals(property.Name, "type", StringComparison.OrdinalIgnoreCase) &&
                    property.Value.ValueKind == JsonValueKind.String &&
                    string.Equals(property.Value.GetString(), nameof(WorkflowStageType.Approver), StringComparison.OrdinalIgnoreCase))).ToList();
            if (approverStages.Count == 0) return;

            if (!definition.Metadata.TryGetValue("approvers", out var json) || string.IsNullOrWhiteSpace(json))
                throw new InvalidOperationException("Approver stages require configured approvers.");
            using var approverDocument = JsonDocument.Parse(json);
            if (approverDocument.RootElement.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("Invalid approver configuration.");
            var approvers = new HashSet<string>(StringComparer.Ordinal);
            var uniqueApprovers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var approver in approverDocument.RootElement.EnumerateArray())
            {
                if (approver.ValueKind != JsonValueKind.Object || !approver.TryGetProperty("id", out var id) ||
                    id.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(id.GetString()) ||
                    id.GetString() != id.GetString()!.Trim() || !uniqueApprovers.Add(id.GetString()!))
                    throw new InvalidOperationException("Invalid or duplicate approver identifier.");
                approvers.Add(id.GetString()!);
            }

            var assignments = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var mappings = document.RootElement.EnumerateObject().Where(property =>
                string.Equals(property.Name, "approverAssignmentStageIds", StringComparison.OrdinalIgnoreCase)).ToList();
            if (mappings.Count > 1 || (mappings.Count == 1 && mappings[0].Value.ValueKind != JsonValueKind.Object))
                throw new InvalidOperationException("Invalid approver assignment configuration.");
            if (mappings.Count == 1)
            {
                foreach (var mapping in mappings[0].Value.EnumerateObject())
                {
                    if (mapping.Value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(mapping.Value.GetString()) ||
                        !assignments.TryAdd(mapping.Name, mapping.Value.GetString()!))
                        throw new InvalidOperationException("Invalid approver assignment configuration.");
                }
            }

            var priorHandoffs = new HashSet<string>(StringComparer.Ordinal);
            var usedApprovers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var stage in stages.EnumerateArray())
            {
                if (stage.ValueKind != JsonValueKind.Object) throw new InvalidOperationException("Invalid workflow stage configuration.");
                var types = stage.EnumerateObject().Where(property => string.Equals(property.Name, "type", StringComparison.OrdinalIgnoreCase)).ToList();
                if (types.Count > 1 || (types.Count == 1 && (types[0].Value.ValueKind != JsonValueKind.String ||
                    !(string.Equals(types[0].Value.GetString(), nameof(WorkflowStageType.Handoff), StringComparison.OrdinalIgnoreCase) ||
                      string.Equals(types[0].Value.GetString(), nameof(WorkflowStageType.Approver), StringComparison.OrdinalIgnoreCase)))))
                    throw new InvalidOperationException("Invalid workflow stage type.");
                var isApprover = types.Count == 1 && string.Equals(types[0].Value.GetString(), nameof(WorkflowStageType.Approver), StringComparison.OrdinalIgnoreCase);
                if (!isApprover)
                {
                    if (stage.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(id.GetString()))
                        priorHandoffs.Add(id.GetString()!);
                    continue;
                }

                var references = stage.EnumerateObject().Where(property => string.Equals(property.Name, "approverId", StringComparison.OrdinalIgnoreCase)).ToList();
                if (references.Count != 1 || references[0].Value.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(references[0].Value.GetString()) || references[0].Value.GetString() != references[0].Value.GetString()!.Trim())
                    throw new InvalidOperationException("Each approver stage must reference a configured approver.");
                var approverId = references[0].Value.GetString()!;
                if (!approvers.Contains(approverId)) throw new InvalidOperationException($"Approver stage references unknown approver '{approverId}'.");
                if (!usedApprovers.Add(approverId)) throw new InvalidOperationException($"Approver '{approverId}' is referenced by more than one stage.");
                if (assignments.TryGetValue(approverId, out var assignment) && !priorHandoffs.Contains(assignment))
                    throw new InvalidOperationException($"Approver '{approverId}' must reference a prior handoff stage.");
            }
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("Invalid workflow stage or approver configuration.", ex);
        }
    }
}
