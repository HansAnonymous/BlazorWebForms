using BlazorWebForms.Core.Abstractions;
using BlazorWebForms.Core.Models;

namespace BlazorWebForms.Core.Services;

/// <summary>Selects the next applicable stage without changing workflow state.</summary>
public static class WorkflowStageRouter
{
    public static WorkflowStageDefinition? FindNext(
        IReadOnlyList<WorkflowStageDefinition> stages,
        string currentStageId,
        IReadOnlyDictionary<string, string?> answers,
        IConditionEvaluator evaluator)
    {
        ArgumentNullException.ThrowIfNull(stages);
        ArgumentNullException.ThrowIfNull(answers);
        ArgumentNullException.ThrowIfNull(evaluator);

        var currentIndex = -1;
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < stages.Count; index++)
        {
            var stage = stages[index];
            if (stage is null || string.IsNullOrWhiteSpace(stage.Id) || stage.Id != stage.Id.Trim() ||
                !Enum.IsDefined(stage.Type) || !ids.Add(stage.Id))
                throw new InvalidOperationException("Invalid workflow stage configuration.");
            if (string.Equals(stage.Id, currentStageId, StringComparison.Ordinal)) currentIndex = index;
        }
        if (currentIndex < 0) throw new InvalidOperationException("The draft has an invalid workflow stage.");

        for (var index = currentIndex + 1; index < stages.Count; index++)
        {
            var stage = stages[index];
            if (stage.Condition is null || evaluator.IsVisible(stage.Condition, answers)) return stage;
        }
        return null;
    }
}
