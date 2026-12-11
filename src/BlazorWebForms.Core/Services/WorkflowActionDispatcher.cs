using BlazorWebForms.Core.Abstractions;
using BlazorWebForms.Core.Models;

namespace BlazorWebForms.Core.Services;

/// <summary>Validates and executes registered actions in definition order for a supported workflow event.</summary>
public sealed class WorkflowActionDispatcher
{
    private readonly IConditionEvaluator conditionEvaluator;
    private readonly Dictionary<string, IWorkflowActionHandler> handlers;

    public WorkflowActionDispatcher(IConditionEvaluator conditionEvaluator, IEnumerable<IWorkflowActionHandler> handlers)
    {
        this.conditionEvaluator = conditionEvaluator;
        this.handlers = new Dictionary<string, IWorkflowActionHandler>(StringComparer.Ordinal);
        foreach (var handler in handlers)
        {
            if (string.IsNullOrWhiteSpace(handler.Type) || handler.Type != handler.Type.Trim() || !this.handlers.TryAdd(handler.Type, handler))
                throw new InvalidOperationException($"Invalid or duplicate workflow action handler type '{handler.Type}'.");
        }
    }

    public void Validate(IReadOnlyList<WorkflowActionDefinition> actions, FormDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(actions);
        ArgumentNullException.ThrowIfNull(definition);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var fields = definition.Sections.SelectMany(section => section.Fields).Select(field => field.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var action in actions)
        {
            if (action is null || string.IsNullOrWhiteSpace(action.Id) || action.Id != action.Id.Trim() || !ids.Add(action.Id))
                throw new InvalidOperationException("Workflow action IDs must be unique and nonempty without surrounding whitespace.");
            if (action.Trigger != WorkflowActionTriggers.Finalized)
                throw new InvalidOperationException($"Workflow action '{action.Id}' has unsupported trigger '{action.Trigger}'.");
            if (string.IsNullOrWhiteSpace(action.Type) || !handlers.TryGetValue(action.Type, out var handler))
                throw new InvalidOperationException($"Workflow action '{action.Id}' has unknown type '{action.Type}'.");
            if (action.Settings is null)
                throw new InvalidOperationException($"Workflow action '{action.Id}' must have settings.");
            if (action.Condition is { } condition &&
                (condition.Rules is null || !Enum.IsDefined(condition.Join) || condition.Rules.Any(rule =>
                    rule is null || string.IsNullOrWhiteSpace(rule.FieldId) || !fields.Contains(rule.FieldId) || !Enum.IsDefined(rule.Operator))))
                throw new InvalidOperationException($"Workflow action '{action.Id}' has an invalid condition.");
            handler.Validate(action, definition);
        }
    }

    public async Task ExecuteAsync(string trigger, IReadOnlyList<WorkflowActionDefinition> actions, WorkflowActionContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (trigger != WorkflowActionTriggers.Finalized)
            throw new InvalidOperationException($"Unsupported workflow action trigger '{trigger}'.");
        Validate(actions, context.Definition);
        foreach (var action in actions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (action.Enabled && action.Trigger == trigger && conditionEvaluator.IsVisible(action.Condition, context.Entry.Answers))
                await handlers[action.Type].ExecuteAsync(action, context, cancellationToken);
        }
    }
}
