using System.Text.Json;
using BlazorWebForms.Core.Abstractions;
using BlazorWebForms.Core.Models;
using BlazorWebForms.Core.Services;
using Microsoft.Extensions.DependencyInjection;

internal static class WorkflowActionRegressionTests
{
    public static async Task RunAsync()
    {
        var services = new ServiceCollection();
        services.AddBlazorWebFormsCore();
        await using var provider = services.BuildServiceProvider();
        var evaluator = provider.GetRequiredService<IConditionEvaluator>();
        var handler = new RecordingActionHandler();
        var dispatcher = new WorkflowActionDispatcher(evaluator, [handler]);
        var definition = new FormDefinition
        {
            Sections = [new FormSectionDefinition { Fields = [new FormFieldDefinition { Id = "department" }] }]
        };
        var entry = new EntryRecord { Answers = new() { ["department"] = "finance" } };
        var context = new WorkflowActionContext(new FormAggregate(), definition, entry);
        var actions = new List<WorkflowActionDefinition>
        {
            Action("first"),
            Action("disabled", enabled: false),
            Action("skipped", conditionValue: "legal"),
            Action("second", conditionValue: "finance")
        };
        var json = JsonSerializer.Serialize(actions);
        var reloaded = JsonSerializer.Deserialize<List<WorkflowActionDefinition>>(json)!;
        await dispatcher.ExecuteAsync(WorkflowActionTriggers.Finalized, reloaded, context);
        Check(handler.Executed.SequenceEqual(["first", "second"]), "Actions execute in order and honor conditions and enabled state after JSON round-trip.");

        handler.Executed.Clear();
        reloaded.Add(new WorkflowActionDefinition { Id = "unknown", Type = "not-registered", Trigger = WorkflowActionTriggers.Finalized });
        await ThrowsAsync(() => dispatcher.ExecuteAsync(WorkflowActionTriggers.Finalized, reloaded, context), "Unknown handlers must be rejected.");
        Check(handler.Executed.Count == 0, "All actions are validated before any action runs.");
        reloaded.RemoveAt(reloaded.Count - 1);
        reloaded.Add(Action("first"));
        await ThrowsAsync(() => dispatcher.ExecuteAsync(WorkflowActionTriggers.Finalized, reloaded, context), "Duplicate action IDs must be rejected.");
        reloaded.RemoveAt(reloaded.Count - 1);
        reloaded[0].Trigger = "Submitted";
        await ThrowsAsync(() => dispatcher.ExecuteAsync(WorkflowActionTriggers.Finalized, reloaded, context), "Unsupported triggers must be rejected.");
        reloaded[0].Trigger = WorkflowActionTriggers.Finalized;
        reloaded[0].Condition = new VisibilityConditionDefinition { Rules = [new VisibilityRuleDefinition { FieldId = "missing" }] };
        await ThrowsAsync(() => dispatcher.ExecuteAsync(WorkflowActionTriggers.Finalized, reloaded, context), "Unknown condition fields must be rejected.");
        reloaded[0].Condition = null;
        handler.FailValidation = true;
        await ThrowsAsync(() => dispatcher.ExecuteAsync(WorkflowActionTriggers.Finalized, reloaded, context), "Handler settings validation must be enforced.");
        handler.FailValidation = false;
        handler.FailExecution = true;
        await ThrowsAsync(() => dispatcher.ExecuteAsync(WorkflowActionTriggers.Finalized, reloaded, context), "Handler execution errors must propagate.");
        Check(handler.Executed.SequenceEqual(["first"]), "An action failure stops subsequent actions.");
        handler.FailExecution = false;
        handler.Executed.Clear();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try
        {
            await dispatcher.ExecuteAsync(WorkflowActionTriggers.Finalized, reloaded, context, cancelled.Token);
            throw new InvalidOperationException("Cancellation was not propagated.");
        }
        catch (OperationCanceledException) { }
        Check(handler.Executed.Count == 0, "A cancelled dispatch executes no action.");
        TestConfigurationValidation();
        await TestPublicationAsync();
        Console.WriteLine("Workflow action regression tests passed.");
    }

    private static void TestConfigurationValidation()
    {
        var definition = new FormDefinition();
        Check(WorkflowActionConfiguration.Read(definition).Count == 0, "Legacy definitions have no configured actions.");
        foreach (var json in new[]
        {
            "{\"workflowActions\":null}",
            "{\"WorkflowActions\":[]}",
            "{\"workflowActions\":[],\"workflowActions\":[]}",
            "{\"workflowActions\":[{\"id\":\"__legacy_finalized_notification\"}]}"
        })
        {
            definition.Metadata["form.settings"] = json;
            try
            {
                WorkflowActionConfiguration.Read(definition);
                throw new Exception("Invalid action configuration was accepted.");
            }
            catch (InvalidOperationException) { }
        }
    }

    private static async Task TestPublicationAsync()
    {
        var services = new ServiceCollection();
        services.AddBlazorWebFormsCore();
        var handler = new RecordingActionHandler();
        services.AddSingleton<IWorkflowActionHandler>(handler);
        services.AddSingleton<IFormsRepository, FakeRepository>();
        services.AddSingleton<ICurrentUserContext, FakeCurrentUserContext>();
        services.AddSingleton<IEmailNotifier, FakeEmailNotifier>();
        services.AddSingleton<IFileStorage, FakeFileStorage>();
        services.AddSingleton<IPdfExporter, FakePdfExporter>();
        services.AddSingleton<IAntiAbuseGuard, FakeAntiAbuseGuard>();
        services.AddSingleton<IOperationalTelemetry, FakeOperationalTelemetry>();
        services.AddScoped<IEntryFinalizationHandler, TestFinalizationHandler>();
        await using var provider = services.BuildServiceProvider();
        var app = provider.GetRequiredService<FormsApplicationService>();
        var definition = new FormDefinition
        {
            Title = "Action test",
            Sections = [new FormSectionDefinition { Id = "section", Title = "Section", Fields = [new FormFieldDefinition { Id = "department", Label = "Department" }] }]
        };
        var actions = new List<WorkflowActionDefinition> { Action("configured", conditionValue: "finance") };
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        void SetActions() => definition.Metadata["form.settings"] = JsonSerializer.Serialize(new { workflowActions = actions }, options);
        actions[0].Type = "not-registered";
        SetActions();
        var form = await app.SaveDraftAsync(new() { Name = "Action test", Slug = $"action-{Guid.NewGuid():N}", Definition = definition });
        await ThrowsAsync(() => app.PublishAsync(form.Id), "Unknown action handlers must prevent publication.");
        Check(form.Versions.Count == 0, "An invalid workflow is not published.");
        actions[0].Type = "record";
        SetActions();
        var published = await app.PublishAsync(form.Id);
        var publishedDefinition = provider.GetRequiredService<IFormDefinitionSerializer>().Deserialize(published.DefinitionJson);
        Check(WorkflowActionConfiguration.Read(publishedDefinition).Single().Id == "configured", "Action configuration survives publication.");
        await app.SubmitEntryAsync(form.Id, new() { Answers = new() { ["department"] = "finance" } });
        Check(handler.Executed.SequenceEqual(["configured"]), "Finalization dispatches the action from the published form version.");
    }

    private static WorkflowActionDefinition Action(string id, bool enabled = true, string? conditionValue = null) => new()
    {
        Id = id,
        Type = "record",
        Trigger = WorkflowActionTriggers.Finalized,
        Enabled = enabled,
        Condition = conditionValue is null ? null : new VisibilityConditionDefinition
        {
            Rules = [new VisibilityRuleDefinition { FieldId = "department", Operator = VisibilityRuleOperator.Equals, Value = conditionValue }]
        },
        Settings = { ["example"] = "value" }
    };

    private static void Check(bool success, string message)
    {
        if (!success) throw new InvalidOperationException(message);
    }

    private static async Task ThrowsAsync(Func<Task> action, string message)
    {
        try { await action(); }
        catch (InvalidOperationException) { return; }
        throw new InvalidOperationException(message);
    }

    private sealed class TestFinalizationHandler(WorkflowActionDispatcher dispatcher) : IEntryFinalizationHandler
    {
        public Task HandleAsync(FormAggregate form, FormDefinition definition, EntryRecord entry, CancellationToken cancellationToken = default) =>
            dispatcher.ExecuteAsync(WorkflowActionTriggers.Finalized, WorkflowActionConfiguration.Read(definition), new WorkflowActionContext(form, definition, entry), cancellationToken);
    }

    private sealed class RecordingActionHandler : IWorkflowActionHandler
    {
        public string Type => "record";
        public List<string> Executed { get; } = [];
        public bool FailValidation { get; set; }
        public bool FailExecution { get; set; }
        public void Validate(WorkflowActionDefinition action, FormDefinition definition)
        {
            if (FailValidation || !action.Settings.ContainsKey("example")) throw new InvalidOperationException("Invalid settings.");
        }
        public Task ExecuteAsync(WorkflowActionDefinition action, WorkflowActionContext context, CancellationToken cancellationToken = default)
        {
            Executed.Add(action.Id);
            if (FailExecution) throw new InvalidOperationException("Action failed.");
            return Task.CompletedTask;
        }
    }
}
