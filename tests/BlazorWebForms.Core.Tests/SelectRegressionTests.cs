using BlazorWebForms.Core.Tests;
using BlazorWebForms.Core.Abstractions;
using BlazorWebForms.Core.Models;
using BlazorWebForms.Core.Services;
using Microsoft.Extensions.DependencyInjection;

internal static class SelectRegressionTests
{
    public static async Task RunAsync()
    {
        void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        async Task Reject(Func<Task> action, string message)
        {
            try { await action(); }
            catch (InvalidOperationException ex) when (ex.Message.Contains("Required field")) { return; }
            throw new InvalidOperationException(message);
        }
        var services = new ServiceCollection();
        services.AddBlazorWebFormsCore();
        services.AddSingleton<IFormsRepository>(new FakeRepository { DetachedEntries = true });
        services.AddSingleton<ICurrentUserContext, TestAuthenticatedUserContext>();
        services.AddSingleton<IEmailNotifier, FakeEmailNotifier>();
        services.AddSingleton<IFileStorage, FakeFileStorage>();
        services.AddSingleton<IPdfExporter, FakePdfExporter>();
        services.AddSingleton<IAntiAbuseGuard, FakeAntiAbuseGuard>();
        services.AddSingleton<IOperationalTelemetry, FakeOperationalTelemetry>();
        await using var provider = services.BuildServiceProvider();
        var app = provider.GetRequiredService<FormsApplicationService>();
        var serializer = provider.GetRequiredService<IFormDefinitionSerializer>();
        var condition = provider.GetRequiredService<IConditionEvaluator>();
        var select = new FormFieldDefinition
        {
            Id = "selection", Label = "Selection", Kind = FormFieldKind.Select, Required = true, MultiSelect = true, AutoComplete = true,
            Options = [new() { Value = "a,b", Label = "A", Points = 2 }, new() { Value = "two", Label = "Two", Points = 3 }]
        };
        var dynamic = new FormFieldDefinition
        {
            Id = "employee", Label = "Employee", Kind = FormFieldKind.Select,
            Options = [new() { Value = "old", Label = "Old", LocalizedLabels = { ["en"] = "" } }],
            DefaultValue = "old",
            Prefill = new() { Source = PrefillSourceKind.Custom, ProviderKey = "employee", Key = SelectAnswer.EmployeeChoicesKey }
        };
        var definition = new FormDefinition { Title = "Select test", IsQuizMode = true, Sections = [new() { Fields = [select, dynamic] }] };
        var clone = serializer.Deserialize(serializer.Serialize(definition));
        Check(clone.Sections[0].Fields[0].MultiSelect && clone.Sections[0].Fields[0].AutoComplete && SelectAnswer.IsEmployeeChoices(clone.Sections[0].Fields[1]), "Select configuration must round-trip.");
        var oldField = serializer.Deserialize("{\"sections\":[{\"fields\":[{\"kind\":4}]}]}").Sections[0].Fields[0];
        Check(!oldField.MultiSelect && !oldField.AutoComplete, "Old fields remain single selects without autocomplete.");
        Check(ResponsePipeHelper.ApplyPiping(definition, new Dictionary<string, string?>()).Sections[0].Fields[0].AutoComplete, "Response piping preserves autocomplete.");
        var raw = SelectAnswer.Serialize(["a,b", "two"]);
        Check(SelectAnswer.Parse(raw).SequenceEqual(new[] { "a,b", "two" }), "Array preserves commas.");
        Check(SelectAnswer.Parse("a,b").SequenceEqual(new[] { "a,b" }), "Legacy scalar is not split.");
        Check(SelectAnswer.Parse("[Other]").SequenceEqual(new[] { "[Other]" }), "Legacy bracket-prefixed scalar remains selectable.");
        Check(SelectAnswer.Parse("[]").Count == 0 && SelectAnswer.Parse("[null,\"\"]").Count == 0, "Empty arrays do not satisfy required.");
        var rule = new VisibilityConditionDefinition { Rules = [new() { FieldId = "selection", Operator = VisibilityRuleOperator.Contains, Value = "a,b" }] };
        Check(condition.IsVisible(rule, new Dictionary<string, string?> { ["selection"] = raw }), "Contains evaluates array elements with commas.");
        rule.Rules[0].Value = "absent";
        Check(!condition.IsVisible(rule, new Dictionary<string, string?> { ["selection"] = raw }), "Contains excludes missing values.");
        rule.Rules[0].Operator = VisibilityRuleOperator.Empty;
        Check(condition.IsVisible(rule, new Dictionary<string, string?> { ["selection"] = "[]" }), "Empty recognizes a cleared array.");
        rule.Rules[0].Operator = VisibilityRuleOperator.Contains;
        Check(!condition.IsVisible(rule, new Dictionary<string, string?> { ["selection"] = "[null]" }), "Null elements do not crash Contains.");
        var form = await app.SaveDraftAsync(new() { Name = "Select test", Slug = $"select-{Guid.NewGuid():N}", AccessMode = FormAccessMode.Public, Definition = definition });
        await app.PublishAsync(form.Id);
        foreach (var invalid in new string?[] { null, "[]", "[null,\"\"]" })
            await Reject(() => app.SubmitEntryAsync(form.Id, new() { Answers = new() { [select.Id] = invalid } }), "Empty multiselect submitted.");
        var draft = await app.SaveDraftSubmissionAsync(form.Id, new() { Answers = new() { [select.Id] = "[]" } });
        await Reject(() => app.SubmitEntryAsync(form.Id, new() { DraftEntryId = draft.Id, Answers = draft.Answers }), "Empty draft submitted.");
        var historical = "Former Employee (former@example.invalid) [#123]";
        Check(SelectAnswer.TryParseEmployeeChoice(historical, out var employeeLabel, out var employeeId) &&
            employeeLabel == "Former Employee (former@example.invalid)" && employeeId == 123, "Employee display omits the identifier while retaining it for identity.");
        Check(!SelectAnswer.TryParseEmployeeChoice("Legacy employee [#abc]", out var legacyLabel, out _) &&
            legacyLabel == "Legacy employee [#abc]", "Non-identifier suffixes remain visible.");
        Check(!SelectAnswer.TryParseEmployeeChoice("Legacy employee", out var plainLabel, out _) &&
            plainLabel == "Legacy employee", "Legacy employee labels remain visible.");
        var entry = await app.SubmitEntryAsync(form.Id, new() { DraftEntryId = draft.Id, Answers = new() { [select.Id] = raw, [dynamic.Id] = historical } });
        Check(entry.Answers[dynamic.Id] == historical && entry.Answers[select.Id] == raw, "Selections persist as readable snapshots and arrays.");
        Check(entry.Score == 5m, "Multi-select sums per-option points without splitting commas.");
        await Reject(() => app.ReviseEntryAsync(entry.Id, new() { [select.Id] = "[]" }), "Empty revision accepted.");
        var singleDefinition = new FormDefinition { Title = "Single select", Sections = [new() { Fields = [new()
        {
            Id = "single", Label = "Single", Kind = FormFieldKind.Select, Required = true, Options = [new() { Value = "x", Label = "X" }]
        }] }] };
        var singleForm = await app.SaveDraftAsync(new() { Name = "Single", Slug = $"single-{Guid.NewGuid():N}", Definition = singleDefinition });
        await app.PublishAsync(singleForm.Id);
        var singleEntry = await app.SubmitEntryAsync(singleForm.Id, new());
        Check(singleEntry.Status == EntryStatus.Submitted, "Single-select server validation remains backward compatible.");
        var handoffDefinition = new FormDefinition
        {
            Title = "Select handoff",
            Metadata = { ["form.settings"] = "{\"templatedFormEnabled\":true,\"handoffSteps\":[{\"id\":\"one\",\"name\":\"First\"},{\"id\":\"two\",\"name\":\"Second\"}]}" },
            Sections = [new() { Fields = [new() { Id = "pick", Label = "Pick", Kind = FormFieldKind.Select, MultiSelect = true, Required = true,
                Options = [new() { Value = "x", Label = "X" }], Metadata = { ["field.settings"] = "{\"editableBy\":\"Step:one\"}" } }] }]
        };
        var handoff = await app.SaveDraftAsync(new() { Name = "Select handoff", Slug = $"select-handoff-{Guid.NewGuid():N}", Definition = handoffDefinition });
        await app.PublishAsync(handoff.Id);
        var handoffDraft = await app.SaveDraftSubmissionAsync(handoff.Id, new() { Answers = new() { ["pick"] = "[]" } });
        await Reject(() => app.TransferDraftSubmissionAsync(handoff.Id, new() { DraftEntryId = handoffDraft.Id, RecipientEmail = "next@example.invalid" }), "Empty multiselect allowed handoff.");
        var invalidForm = await app.SaveDraftAsync(new() { Name = "No options", Slug = $"select-empty-{Guid.NewGuid():N}", Definition = new() { Sections = [new() { Fields = [new() { Label = "No options", Kind = FormFieldKind.Select }] }] } });
        try { await app.PublishAsync(invalidForm.Id); throw new Exception("Static select without options was published."); }
        catch (InvalidOperationException ex) when (ex.Message.Contains("at least one option")) { }
        Console.WriteLine("Select regression tests passed.");
    }
}
