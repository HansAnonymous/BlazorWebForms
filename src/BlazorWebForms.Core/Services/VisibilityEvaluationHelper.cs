using BlazorWebForms.Core.Abstractions;
using BlazorWebForms.Core.Models;

namespace BlazorWebForms.Core.Services;

public static class VisibilityEvaluationHelper
{
    public const string CurrentHandoffStageFieldId = "__handoff.stepId";

    public static IReadOnlyDictionary<string, string?> WithHandoffStage(IReadOnlyDictionary<string, string?> answers, string? stageId)
    {
        var result = new Dictionary<string, string?>(answers, StringComparer.OrdinalIgnoreCase);
        if (stageId is null) result.Remove(CurrentHandoffStageFieldId);
        else result[CurrentHandoffStageFieldId] = stageId;
        return result;
    }

    public static bool IsVisibleForAnyHandoffStage(IConditionEvaluator evaluator, VisibilityConditionDefinition? condition,
        IReadOnlyDictionary<string, string?> answers, IReadOnlyList<string> stageIds) =>
        stageIds.Count == 0 ? evaluator.IsVisible(condition, answers) :
            stageIds.Any(stageId => evaluator.IsVisible(condition, WithHandoffStage(answers, stageId)));

    public static bool IsFieldVisibleForAnyHandoffStage(IConditionEvaluator evaluator, VisibilityConditionDefinition? sectionCondition,
        VisibilityConditionDefinition? fieldCondition, IReadOnlyDictionary<string, string?> answers, IReadOnlyList<string> stageIds)
    {
        bool IsVisible(IReadOnlyDictionary<string, string?> values) =>
            evaluator.IsVisible(sectionCondition, values) && evaluator.IsVisible(fieldCondition, values);
        return stageIds.Count == 0 ? IsVisible(answers) : stageIds.Any(stageId => IsVisible(WithHandoffStage(answers, stageId)));
    }

    public static bool IsSectionVisible(
        IConditionEvaluator evaluator,
        FormSectionDefinition section,
        IReadOnlyDictionary<string, string?> answers)
    {
        if (section.VisibilityRules is not null && section.VisibilityRules.Rules.Count > 0)
        {
            return evaluator.IsVisible(section.VisibilityRules, answers);
        }

        return evaluator.IsVisible(section.VisibilityCondition, answers);
    }

    public static bool IsFieldVisible(
        IConditionEvaluator evaluator,
        FormFieldDefinition field,
        IReadOnlyDictionary<string, string?> answers)
    {
        if (field.VisibilityRules is not null && field.VisibilityRules.Rules.Count > 0)
        {
            return evaluator.IsVisible(field.VisibilityRules, answers);
        }

        return evaluator.IsVisible(field.VisibilityCondition, answers);
    }

    public static IEnumerable<FormFieldDefinition> EnumerateVisibleFields(
        IConditionEvaluator evaluator,
        FormSectionDefinition section,
        IReadOnlyDictionary<string, string?> answers)
    {
        if (!IsSectionVisible(evaluator, section, answers))
        {
            yield break;
        }

        foreach (var field in section.Fields)
        {
            foreach (var item in EnumerateVisibleFields(evaluator, field, answers))
            {
                yield return item;
            }
        }
    }

    public static IEnumerable<FormFieldDefinition> EnumerateVisibleFields(
        IConditionEvaluator evaluator,
        FormFieldDefinition field,
        IReadOnlyDictionary<string, string?> answers)
    {
        if (!IsFieldVisible(evaluator, field, answers))
        {
            yield break;
        }

        yield return field;
        foreach (var child in field.Fields)
        {
            foreach (var item in EnumerateVisibleFields(evaluator, child, answers))
            {
                yield return item;
            }
        }
    }
}
