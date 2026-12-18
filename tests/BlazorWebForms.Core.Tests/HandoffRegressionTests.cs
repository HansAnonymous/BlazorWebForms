using BlazorWebForms.Core.Abstractions;
using BlazorWebForms.Core.Models;
using BlazorWebForms.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;
using System.Text.Json.Nodes;

internal static class HandoffRegressionTests
{
    public static async Task RunAsync()
    {
        var repo = new FakeRepository { DetachedEntries = true };
        var users = new MutableUserContext();
        var notifier = new FakeEmailNotifier();
        var finalizations = new RecordingFinalizationHandler();
        var services = new ServiceCollection();
        services.AddBlazorWebFormsCore();
        services.AddSingleton<IEntryFinalizationHandler>(finalizations);
        services.AddSingleton<IFormsRepository>(repo);
        services.AddSingleton<ICurrentUserContext>(users);
        services.AddSingleton<IEmailNotifier>(notifier);
        services.AddSingleton<IFileStorage, FakeFileStorage>();
        services.AddSingleton<IPdfExporter, FakePdfExporter>();
        services.AddSingleton<IAntiAbuseGuard, FakeAntiAbuseGuard>();
        services.AddSingleton<IOperationalTelemetry, FakeOperationalTelemetry>();
        await using var provider = services.BuildServiceProvider();
        var app = provider.GetRequiredService<FormsApplicationService>();
        var serializer = provider.GetRequiredService<IFormDefinitionSerializer>();
        TestOrderedStageSelection(provider.GetRequiredService<IConditionEvaluator>());
        var definition = new FormDefinition
        {
            Title = "Handoff",
            Metadata = { ["form.settings"] = "{\"templatedFormEnabled\":true,\"handoffSteps\":[{\"id\":\"one\",\"name\":\"First\"},{\"id\":\"two\",\"name\":\"Second\"},{\"id\":\"three\",\"name\":\"Third\"}]}" },
            Sections = [new FormSectionDefinition { Fields = [Field("first", "Initiator"), Field("middle", "Step:two"), Field("last", "Recipient"), Field("attachment", "Step:one"), Field("any", "Any")] }]
        };
        definition.Sections[0].Fields.Single(f => f.Id == "middle").Required = true;
        definition.Sections[0].Fields.Single(f => f.Id == "last").Required = true;
        var hidden = Field("hiddenRequired", "Step:two");
        hidden.Required = true;
        hidden.VisibilityCondition = "any=show";
        definition.Sections[0].Fields.Add(hidden);
        var requiredCheckbox = Field("checkbox", "Step:one");
        requiredCheckbox.Kind = FormFieldKind.Checkbox;
        requiredCheckbox.Required = true;
        definition.Sections[0].Fields.Add(requiredCheckbox);
        var readonlyRequired = Field("readonly", "Step:one");
        readonlyRequired.ReadOnly = true;
        readonlyRequired.Required = true;
        definition.Sections[0].Fields.Add(readonlyRequired);
        var information = Field("information", "Step:one");
        information.Kind = FormFieldKind.Custom;
        information.CustomKind = "information";
        information.Required = true;
        definition.Sections[0].Fields.Add(information);
        var calculated = Field("calculated", "Step:three");
        calculated.Kind = FormFieldKind.Calculated;
        calculated.FormulaExpression = "1+2";
        definition.Sections[0].Fields.Add(calculated);
        var stageOnly = Field("stageOnly", "Any");
        stageOnly.Required = true;
        stageOnly.VisibilityRules = new VisibilityConditionDefinition { Rules = [new VisibilityRuleDefinition
        {
            FieldId = VisibilityEvaluationHelper.CurrentHandoffStageFieldId, Operator = VisibilityRuleOperator.Equals, Value = "two"
        }] };
        definition.Sections[0].Fields.Add(stageOnly);
        var sectionOnlyField = Field("sectionOnly", "Any");
        sectionOnlyField.Required = true;
        definition.Sections.Add(new FormSectionDefinition { Title = "Stage two section", VisibilityRules = new VisibilityConditionDefinition
        {
            Rules = [new VisibilityRuleDefinition { FieldId = VisibilityEvaluationHelper.CurrentHandoffStageFieldId, Operator = VisibilityRuleOperator.Equals, Value = "two" }]
        }, Fields = [sectionOnlyField] });
        var evaluator = provider.GetRequiredService<IConditionEvaluator>();
        var stageAnswers = new Dictionary<string, string?> { ["__handoff.stepId"] = "one" };
        Check(!evaluator.IsVisible(stageOnly.VisibilityRules, stageAnswers) &&
              evaluator.IsVisible(stageOnly.VisibilityRules, VisibilityEvaluationHelper.WithHandoffStage(stageAnswers, "two")) &&
              stageAnswers["__handoff.stepId"] == "one", "Stage visibility uses the supplied stage without mutating answers");
        var firstOnly = new VisibilityConditionDefinition { Rules = [new VisibilityRuleDefinition
        {
            FieldId = VisibilityEvaluationHelper.CurrentHandoffStageFieldId, Operator = VisibilityRuleOperator.Equals, Value = "one"
        }] };
        Check(!VisibilityEvaluationHelper.IsFieldVisibleForAnyHandoffStage(evaluator, firstOnly, stageOnly.VisibilityRules, stageAnswers, ["one", "two"]),
            "Review excludes a field whose section and field conditions never match the same stage");
        users.Email = "builder@example.com";
        var publishable = await app.SaveDraftAsync(new() { Name = "Stage visibility", Slug = $"stage-visibility-{Guid.NewGuid():N}", Definition = definition });
        await app.PublishAsync(publishable.Id);
        var invalidVisibility = serializer.Deserialize(serializer.Serialize(definition));
        invalidVisibility.Sections[0].Fields.Single(field => field.Id == "stageOnly").VisibilityRules!.Rules[0].Value = "missing";
        var invalidVisibilityForm = await app.SaveDraftAsync(new() { Name = "Bad stage visibility", Slug = $"stage-visibility-{Guid.NewGuid():N}", Definition = invalidVisibility });
        await Throws(() => app.PublishAsync(invalidVisibilityForm.Id), "Unknown visibility stage blocks publication");
        invalidVisibility.Sections[0].Fields.Single(field => field.Id == "stageOnly").VisibilityRules!.Rules[0].Value = "two";
        invalidVisibility.Sections[0].Fields.Single(field => field.Id == "stageOnly").VisibilityRules!.Rules[0].Operator = VisibilityRuleOperator.Contains;
        invalidVisibilityForm = await app.SaveDraftAsync(new() { Name = "Bad stage operator", Slug = $"stage-visibility-{Guid.NewGuid():N}", Definition = invalidVisibility });
        await Throws(() => app.PublishAsync(invalidVisibilityForm.Id), "Invalid stage visibility operator blocks publication");
        var form = new FormAggregate { Name = "Handoff", Publication = { AccessMode = FormAccessMode.Authenticated } };
        form.Versions.Add(new FormVersionRecord { VersionNumber = 1, DefinitionJson = serializer.Serialize(definition) });
        await repo.SaveFormAsync(form);
        users.Email = "first@example.com";
        await Throws(() => app.SaveDraftSubmissionAsync(form.Id, new() { Answers = new() { ["last"] = "prefill" } }), "Non-current prefill rejected");
        var file = new SubmittedFileInput { FieldId = "attachment", File = new StoredFile { FileName = "one.txt", RelativePath = "one.txt", Sha256 = "hash" } };
        var draft = await app.SaveDraftSubmissionAsync(form.Id, new()
        {
            Answers = new() { ["first"] = "original", ["__handoff.stepId"] = "three", ["__templated.recipientEmail"] = "first@example.com", ["__handoff.extra"] = "evil", ["calculated"] = "spoof" },
            Files = [file]
        });
        var id = draft.Id;
        Check(draft.Answers["__handoff.stepId"] == "one" && !draft.Answers.ContainsKey("__handoff.extra") && !draft.Answers.ContainsKey("__templated.recipientEmail") && draft.Answers["calculated"] == "3", "Spoofed metadata and calculated values ignored");
        await Throws(() => app.SubmitEntryAsync(form.Id, new() { DraftEntryId = id, Answers = new() { ["__handoff.stepId"] = "three" } }), "First step cannot submit");
        await Throws(() => app.ReviseEntryAsync(id, new() { ["__handoff.stepId"] = "three" }), "Draft revision bypass blocked");
        var firstTransfer = await app.TransferDraftSubmissionWithResultAsync(form.Id, new() { DraftEntryId = id, RecipientEmail = "second@example.com" });
        Check(firstTransfer.NotificationOutcome == HandoffNotificationOutcome.Sent && notifier.HandoffRecipients.SequenceEqual(["second@example.com"]), "Transfer reports successful notification");
        await Throws(() => app.SaveDraftSubmissionAsync(form.Id, new() { DraftEntryId = id }), "Former owner cannot save");
        Check(await app.GetDraftSubmissionAsync(form.Id, id) is null, "Former owner cannot retrieve by id");
        users.Email = "second@example.com";
        Check((await app.GetDraftSubmissionAsync(form.Id, id))?.Id == id, "Recipient can retrieve by id");
        await Throws(() => app.TransferDraftSubmissionAsync(form.Id, new() { DraftEntryId = id, RecipientEmail = "third@example.com" }), "Required current-step answer blocks transfer");
        await Throws(() => app.TransferDraftSubmissionAsync(form.Id, new() { DraftEntryId = id, RecipientEmail = "third@example.com", TargetStageId = "three" }), "A return cannot skip forward");
        await Throws(() => app.TransferDraftSubmissionAsync(form.Id, new() { DraftEntryId = id, RecipientEmail = "third@example.com", TargetStageId = "two" }), "A return cannot target the current stage");
        await Throws(() => app.TransferDraftSubmissionAsync(form.Id, new() { DraftEntryId = id, RecipientEmail = "third@example.com", TargetStageId = "missing" }), "A return cannot target an unknown stage");
        var returned = await app.TransferDraftSubmissionAsync(form.Id, new() { DraftEntryId = id, RecipientEmail = "first@example.com", TargetStageId = "one" });
        Check(returned.Answers["__handoff.stepId"] == "one" && returned.SubmittedByEmail == "first@example.com" && returned.Answers["first"] == "original" && returned.Files.Count == 1, "Incomplete stage returns to a prior participant without losing answers or files");
        await Throws(() => app.SaveDraftSubmissionAsync(form.Id, new() { DraftEntryId = id }), "Returning participant loses access after transfer");
        users.Email = "first@example.com";
        await app.TransferDraftSubmissionAsync(form.Id, new() { DraftEntryId = id, RecipientEmail = "second@example.com" });
        users.Email = "second@example.com";
        await Throws(() => app.SaveDraftSubmissionAsync(form.Id, new() { DraftEntryId = id, Answers = new() { ["first"] = "tamper" } }), "Protected answer blocked");
        await Throws(() => app.SaveDraftSubmissionAsync(form.Id, new() { DraftEntryId = id, Files = [file] }), "Protected file blocked");
        await Throws(() => app.SaveDraftSubmissionAsync(form.Id, new() { DraftEntryId = id, Answers = new() { ["ATTACHMENT"] = null } }), "Case-insensitive protected file removal blocked");
        draft = await app.SaveDraftSubmissionAsync(form.Id, new() { DraftEntryId = id, Answers = new() { ["middle"] = "middle value", ["__handoff.stepId"] = "three", ["__templated.initiatorEmail"] = "evil@example.com" } });
        Check(draft.Answers["__handoff.stepId"] == "two" && draft.Answers["__templated.initiatorEmail"] == "first@example.com" && draft.Answers["first"] == "original" && draft.Files.Count == 1, "Stored metadata answers and files survive save");
        await Throws(() => app.SubmitEntryAsync(form.Id, new() { DraftEntryId = id }), "Middle step cannot submit");
        await Throws(() => app.TransferDraftSubmissionAsync(form.Id, new() { DraftEntryId = id, RecipientEmail = "third@example.com" }), "Required field visible only to stage two blocks advancement despite spoofed metadata");
        draft = await app.SaveDraftSubmissionAsync(form.Id, new() { DraftEntryId = id, Answers = new() { ["stageOnly"] = "stage two answer" } });
        await Throws(() => app.TransferDraftSubmissionAsync(form.Id, new() { DraftEntryId = id, RecipientEmail = "third@example.com" }), "Required field in a stage-two-only section blocks advancement");
        draft = await app.SaveDraftSubmissionAsync(form.Id, new() { DraftEntryId = id, Answers = new() { ["sectionOnly"] = "section answer" } });
        notifier.FailHandoff = true;
        var transferResult = await app.TransferDraftSubmissionWithResultAsync(form.Id, new() { DraftEntryId = id, RecipientEmail = "third@example.com" });
        Check(transferResult.NotificationOutcome == HandoffNotificationOutcome.Failed, "Notification failure is exposed separately from successful transfer");
        notifier.FailHandoff = false;
        Check((await repo.GetEntryAsync(id))!.SubmittedByEmail == "third@example.com", "Notification failure does not undo or report failure for persisted transfer");
        users.Email = "third@example.com";
        await Throws(() => app.TransferDraftSubmissionAsync(form.Id, new() { DraftEntryId = id, RecipientEmail = "fourth@example.com" }), "Final step cannot transfer");
        await Throws(() => app.SaveDraftSubmissionAsync(form.Id, new() { DraftEntryId = id, Answers = new() { ["middle"] = "tamper" } }), "Middle step locked for final actor");
        var finalReturn = await app.TransferDraftSubmissionAsync(form.Id, new() { DraftEntryId = id, RecipientEmail = "first@example.com", TargetStageId = "one" });
        Check(finalReturn.Answers["__handoff.stepId"] == "one" && finalReturn.SubmittedByEmail == "first@example.com", "Final stage can return directly to an earlier stage");
        users.Email = "first@example.com";
        await app.TransferDraftSubmissionAsync(form.Id, new() { DraftEntryId = id, RecipientEmail = "second@example.com" });
        users.Email = "second@example.com";
        await app.TransferDraftSubmissionAsync(form.Id, new() { DraftEntryId = id, RecipientEmail = "third@example.com" });
        users.Email = "third@example.com";
        await Throws(() => app.SubmitEntryAsync(form.Id, new() { DraftEntryId = id }), "Required final answer blocks submit");
        var submitted = await app.SubmitEntryAsync(form.Id, new() { DraftEntryId = id, Answers = new() { ["last"] = "final", ["__handoff.stepId"] = "one" } });
        Check(submitted.Status == EntryStatus.Submitted && submitted.Answers["__handoff.stepId"] == "three" && submitted.Answers["middle"] == "middle value" && submitted.Files.Single().FileName == "one.txt", "Final submit preserves answers files and trusted step");
        Check(finalizations.Events.Count(e => e.EntryId == id && e.Status == EntryStatus.Submitted && e.Title == "Handoff") == 1,
            "Submission without pending approvals raises one finalization event with its published definition");
        await Throws(() => app.ReviseEntryAsync(id, new() { ["first"] = "tamper" }), "Submitted revision enforces step permissions");

        users.Email = "first@example.com";
        var removable = await app.SaveDraftSubmissionAsync(form.Id, new() { Answers = new() { ["first"] = "remove file" }, Files = [file] });
        removable = await app.SaveDraftSubmissionAsync(form.Id, new() { DraftEntryId = removable.Id, Answers = new() { ["first"] = "still present" } });
        Check(removable.Files.Count == 1, "Omitted file field preserves file");
        removable = await app.SaveDraftSubmissionAsync(form.Id, new() { DraftEntryId = removable.Id, Answers = new() { ["attachment"] = null } });
        Check(removable.Files.Count == 0 && removable.Answers["attachment"] is null, "Explicitly clearing editable file removes file metadata");

        var raceDraft = await app.SaveDraftSubmissionAsync(form.Id, new() { DraftEntryId = removable.Id, Answers = new() { ["first"] = "race" } });
        repo.WriteBarrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool> Race(Func<Task> action) { try { await action(); return true; } catch (InvalidOperationException) { return false; } }
        var races = await Task.WhenAll(
            Race(() => app.SaveDraftSubmissionAsync(form.Id, new() { DraftEntryId = raceDraft.Id, Answers = new() { ["first"] = "stale save" } })),
            Race(() => app.TransferDraftSubmissionAsync(form.Id, new() { DraftEntryId = raceDraft.Id, RecipientEmail = "race@example.com" })));
        repo.WriteBarrier = null;
        Check(races.Count(x => x) == 1, "Simultaneous save and transfer have exactly one winner");
        var persistedRace = await repo.GetEntryAsync(raceDraft.Id);
        Check(persistedRace is not null && (races[1] ? persistedRace.SubmittedByEmail == "race@example.com" && persistedRace.Answers["__handoff.stepId"] == "two" : persistedRace.SubmittedByEmail == "first@example.com" && persistedRace.Answers["first"] == "stale save"), "Stale loser cannot overwrite winning ownership or answers");
        users.Email = "third@example.com";
        var finalRace = new EntryRecord { FormId = form.Id, FormVersionId = form.Versions[0].Id, Status = EntryStatus.Draft, SubmittedByEmail = users.Email, Answers = new(StringComparer.OrdinalIgnoreCase) { ["__handoff.stepId"] = "three", ["__templated.initiatorEmail"] = "first@example.com", ["middle"] = "done", ["stageOnly"] = "done", ["sectionOnly"] = "done", ["last"] = "ready" } };
        await repo.SaveEntryAsync(finalRace);
        repo.WriteBarrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finalRaces = await Task.WhenAll(
            Race(() => app.SaveDraftSubmissionAsync(form.Id, new() { DraftEntryId = finalRace.Id, Answers = new() { ["last"] = "edited" } })),
            Race(() => app.SubmitEntryAsync(form.Id, new() { DraftEntryId = finalRace.Id })));
        repo.WriteBarrier = null;
        Check(finalRaces.Count(x => x) == 1, "Simultaneous final save and submit have exactly one winner");
        var finalPersisted = (await repo.GetEntryAsync(finalRace.Id))!;
        Check(finalRaces[1] ? finalPersisted.Status == EntryStatus.Submitted && finalPersisted.Answers["last"] == "ready" : finalPersisted.Status == EntryStatus.Draft && finalPersisted.Answers["last"] == "edited", "Stale save cannot reopen submitted draft");
        users.Email = "first@example.com";
        var versionDraft = await app.SaveDraftSubmissionAsync(form.Id, new());
        form.Versions.Add(new FormVersionRecord { VersionNumber = 2, DefinitionJson = serializer.Serialize(definition) });
        await Throws(() => app.SaveDraftSubmissionAsync(form.Id, new() { DraftEntryId = versionDraft.Id }), "Version change blocks save");
        await Throws(() => app.TransferDraftSubmissionAsync(form.Id, new() { DraftEntryId = versionDraft.Id, RecipientEmail = "second@example.com" }), "Version change blocks transfer");
        await Throws(() => app.SubmitEntryAsync(form.Id, new() { DraftEntryId = versionDraft.Id }), "Version change blocks submit");

        var secondOwnedDraft = new EntryRecord { FormId = form.Id, FormVersionId = form.Versions[1].Id, Status = EntryStatus.Draft, SubmittedByEmail = users.Email, Answers = new() { ["__handoff.stepId"] = "one" } };
        await repo.SaveEntryAsync(secondOwnedDraft);
        Check((await app.GetDraftSubmissionAsync(form.Id, versionDraft.Id))?.Id == versionDraft.Id && (await app.GetDraftSubmissionAsync(form.Id, secondOwnedDraft.Id))?.Id == secondOwnedDraft.Id, "Multiple owned drafts can be selected by id");
        users.Email = "intruder@example.com";
        Check(await app.GetDraftSubmissionAsync(form.Id, secondOwnedDraft.Id) is null, "Another user cannot retrieve draft by id");
        await Throws(() => app.SaveDraftSubmissionAsync(form.Id, new() { DraftEntryId = secondOwnedDraft.Id }), "Another user cannot save draft by id");
        users.Email = "first@example.com";

        var bad = new FormDefinition { Metadata = { ["form.settings"] = "{\"templatedFormEnabled\":true,\"handoffSteps\":[{\"id\":\"a\",\"name\":\"A\"}]}" } };
        var badForm = new FormAggregate { Publication = { AccessMode = FormAccessMode.Authenticated } };
        badForm.Versions.Add(new FormVersionRecord { VersionNumber = 1, DefinitionJson = serializer.Serialize(bad) });
        await repo.SaveFormAsync(badForm);
        await Throws(() => app.SaveDraftSubmissionAsync(badForm.Id, new()), "Invalid step configuration rejected");

        var plainForm = new FormAggregate { Publication = { AccessMode = FormAccessMode.Authenticated } };
        plainForm.Versions.Add(new FormVersionRecord { VersionNumber = 1, DefinitionJson = serializer.Serialize(new FormDefinition { Title = "Original version", Sections = [new FormSectionDefinition { Fields = [Field("a", "Any"), Field("b", "Any"), Field("attachment", "Any")] }] }) });
        await repo.SaveFormAsync(plainForm);
        var plain = await app.SaveDraftSubmissionAsync(plainForm.Id, new() { Answers = new() { ["a"] = "one", ["b"] = "two" }, Files = [file] });
        plain = await app.SaveDraftSubmissionAsync(plainForm.Id, new() { DraftEntryId = plain.Id, Answers = new() { ["a"] = "changed" } });
        Check(plain.Answers["b"] == "two" && plain.Files.Count == 1, "Ordinary drafts preserve omitted answers and files");
        Check(!finalizations.Events.Any(e => e.EntryId == plain.Id), "Saving a draft does not finalize it");
        var rejected = new EntryRecord { FormId = plainForm.Id, FormVersionId = plainForm.Versions[0].Id, Status = EntryStatus.Rejected, SubmittedByEmail = users.Email };
        await repo.SaveEntryAsync(rejected);
        plainForm.Versions.Add(new FormVersionRecord { VersionNumber = 2, DefinitionJson = serializer.Serialize(new FormDefinition { Title = "New version" }) });
        var resubmittedWithoutApproval = await app.ResubmitEntryAsync(rejected.Id, new());
        Check(resubmittedWithoutApproval.Status == EntryStatus.Submitted && finalizations.Events.Count(e => e.EntryId == rejected.Id && e.Title == "Original version") == 1,
            "Resubmission without approvals finalizes using the entry's published version");

        var legacy = new FormDefinition { Metadata = { ["form.settings"] = "{\"templatedFormEnabled\":true}" }, Sections = [new FormSectionDefinition { Fields = [Field("from", "Initiator"), Field("to", "Recipient")] }] };
        var legacyForm = new FormAggregate { Publication = { AccessMode = FormAccessMode.Authenticated } };
        legacyForm.Versions.Add(new FormVersionRecord { VersionNumber = 1, DefinitionJson = serializer.Serialize(legacy) });
        await repo.SaveFormAsync(legacyForm);
        var legacyDraft = await app.SaveDraftSubmissionAsync(legacyForm.Id, new() { Answers = new() { ["from"] = "first" } });
        await Throws(() => app.SubmitEntryAsync(legacyForm.Id, new() { DraftEntryId = legacyDraft.Id, Answers = new() { ["__templated.recipientEmail"] = "first@example.com" } }), "Legacy recipient metadata cannot be spoofed");
        await app.TransferDraftSubmissionAsync(legacyForm.Id, new() { DraftEntryId = legacyDraft.Id, RecipientEmail = "second@example.com" });
        users.Email = "second@example.com";
        var legacyVersion = new FormVersionRecord { VersionNumber = 2, DefinitionJson = serializer.Serialize(legacy) };
        legacyForm.Versions.Add(legacyVersion);
        var legacyUpgrade = await app.UpgradeHandoffDraftAsync(legacyForm.Id, legacyDraft.Id, legacyVersion.Id);
        Check(legacyUpgrade.Draft?.FormVersionId == legacyVersion.Id && legacyUpgrade.Draft.Answers["__templated.recipientEmail"] == users.Email, "Legacy recipient draft upgrades without changing ownership");
        var legacySubmitted = await app.SubmitEntryAsync(legacyForm.Id, new() { DraftEntryId = legacyDraft.Id, Answers = new() { ["to"] = "second" } });
        Check(legacySubmitted.Answers["from"] == "first" && legacySubmitted.Answers["to"] == "second", "Upgraded legacy handoff remains functional");
        await TestDraftUpgradeAsync(app, repo, users, serializer);
        await TestDraftUpgradeEditsAsync(app, repo, users, serializer);
        await TestDraftUpgradeRoutingAsync(app, repo, users, serializer);
        await TestDraftRouteRecoveryAsync(app, repo, users, serializer);
        await TestNewRequiredEarlierStageAsync(app, repo, users, serializer);
        await TestUnifiedWorkflowAsync(app, repo, users, serializer, finalizations);
        await TestStageApproverAssignmentAsync(app, repo, users, serializer);
        await TestConditionalHandoffAsync(app, repo, users, serializer);
        await TestStageTypesAsync(app, repo, users, serializer);
        await TestApprovalReturnOrderAsync(app, repo, users, serializer);
        Console.WriteLine("Handoff regression tests passed.");
    }

    private static async Task TestUnifiedWorkflowAsync(FormsApplicationService app, FakeRepository repo, MutableUserContext users, IFormDefinitionSerializer serializer, RecordingFinalizationHandler finalizations)
    {
        var condition = JsonSerializer.Serialize(new VisibilityConditionDefinition
        {
            Rules = [new VisibilityRuleDefinition { FieldId = "category", Operator = VisibilityRuleOperator.Equals, Value = "yes" }]
        });
        var definition = new FormDefinition
        {
            Title = "Unified workflow",
            Metadata =
            {
                ["approvers"] = JsonSerializer.Serialize(new[]
                {
                    new { id = "pre", label = "Draft reviewer", employeeId = "10", approverDisplayName = "Draft Reviewer", approverEmail = "reviewer@example.com", requireSignature = true, approvalTiming = "BeforeSubmission" },
                    new { id = "legal", label = "Legal", employeeId = "11", approverDisplayName = "Legal Reviewer", approverEmail = "legal@example.com", requireSignature = false, approvalTiming = "AfterSubmission" },
                    new { id = "conditional", label = "Conditional", employeeId = "12", approverDisplayName = "Conditional Reviewer", approverEmail = "conditional@example.com", requireSignature = false, approvalTiming = "AfterSubmission" }
                }),
                ["form.settings"] = JsonSerializer.Serialize(new
                {
                    templatedFormEnabled = true,
                    handoffSteps = new[] { new { id = "start", name = "Initiator" }, new { id = "final", name = "Submitter" } },
                    approverConditionsJson = new Dictionary<string, string> { ["conditional"] = condition }
                })
            },
            Sections = [new FormSectionDefinition { Fields = [Field("category", "Any"), Field("answer", "Any"), Field("attachment", "Any")] }]
        };
        var form = new FormAggregate { Name = "Unified workflow", Publication = { AccessMode = FormAccessMode.Authenticated } };
        form.Versions.Add(new FormVersionRecord { VersionNumber = 1, DefinitionJson = serializer.Serialize(definition) });
        await repo.SaveFormAsync(form);

        users.Email = "origin@example.com";
        var file = new SubmittedFileInput { FieldId = "attachment", File = new StoredFile { FileName = "same.txt", RelativePath = "one.txt", Sha256 = "hash-one" } };
        var draft = await app.SaveDraftSubmissionAsync(form.Id, new()
        {
            Answers = new() { ["category"] = "yes", ["answer"] = "initial" },
            Files = [file],
            Approvers = [new() { Id = "pre", Email = "spoof@example.com" }]
        });
        await app.TransferDraftSubmissionAsync(form.Id, new() { DraftEntryId = draft.Id, RecipientEmail = "final@example.com" });
        users.Email = "final@example.com";
        draft = await app.SaveDraftSubmissionAsync(form.Id, new()
        {
            DraftEntryId = draft.Id,
            Answers = new() { ["answer"] = "ready" },
            Approvers = [new() { Id = "pre", Email = "spoof@example.com" }, new() { Id = "legal", Email = "spoof@example.com" }]
        });
        var submitRequest = new SubmitEntryRequest
        {
            DraftEntryId = draft.Id,
            Answers = new() { ["answer"] = "ready" },
            Approvers = [new() { Id = "pre", Email = "spoof@example.com" }, new() { Id = "legal", Email = "spoof@example.com" }]
        };
        var waitingForDraftApproval = await app.SubmitEntryAsync(form.Id, submitRequest);
        Check(waitingForDraftApproval.Status == EntryStatus.NeedsApproval && waitingForDraftApproval.ApprovalSteps.Count == 1 &&
              waitingForDraftApproval.ApprovalSteps[0].IsPreSubmission && waitingForDraftApproval.ApprovalSteps[0].ApproverEmail == "reviewer@example.com" &&
              waitingForDraftApproval.ApprovalSteps[0].RequireSignature,
            "Configured pre-submission approver is enforced from server configuration, not caller assignments");

        users.Email = "reviewer@example.com";
        await Throws(() => app.RejectDraftApprovalAsync(draft.Id, waitingForDraftApproval.ApprovalSteps[0].Id, new()
        {
            Reason = "Return for correction", TargetStageId = "invalid", RecipientEmail = "return@example.com"
        }), "Invalid draft return stage is rejected");
        var returned = await app.RejectDraftApprovalAsync(draft.Id, waitingForDraftApproval.ApprovalSteps[0].Id, new()
        {
            Reason = "Return for correction", TargetStageId = "start", RecipientEmail = "return@example.com", RecipientDisplayName = "Return Owner"
        });
        var storedRejection = await repo.GetEntryAsync(draft.Id);
        Check(returned.Status == EntryStatus.Draft && returned.SubmittedByEmail == "return@example.com" && returned.Answers["__handoff.stepId"] == "start" &&
              storedRejection!.ApprovalAuditTrail.Any(audit => audit.Action == ApprovalAuditAction.StepRejected && audit.Reason == "Return for correction") &&
              returned.ApprovalAuditTrail.All(audit => audit.Action != ApprovalAuditAction.StepRejected || audit.Reason is null),
            "Draft rejection records the decision and assigns the explicitly selected recipient and stage without disclosing protected reasons");

        users.Email = "return@example.com";
        draft = await app.SaveDraftSubmissionAsync(form.Id, new() { DraftEntryId = draft.Id, Answers = new() { ["answer"] = "ready" } });
        await app.TransferDraftSubmissionAsync(form.Id, new() { DraftEntryId = draft.Id, RecipientEmail = "final@example.com" });
        users.Email = "final@example.com";
        draft = await app.SaveDraftSubmissionAsync(form.Id, new() { DraftEntryId = draft.Id, Answers = new() { ["answer"] = "ready" } });
        waitingForDraftApproval = await app.SubmitEntryAsync(form.Id, new()
        {
            DraftEntryId = draft.Id,
            Answers = new() { ["answer"] = "ready" },
            Approvers = [new() { Id = "pre", Email = "spoof@example.com" }]
        });
        Check(waitingForDraftApproval.Status == EntryStatus.NeedsApproval && waitingForDraftApproval.ApprovalSteps.Single().ApproverEmail == "reviewer@example.com",
            "Returning to a previous stage cannot skip the required pre-submission approval");
        await Throws(() => app.SubmitEntryAsync(form.Id, new() { DraftEntryId = draft.Id }), "Pending draft approval cannot be resubmitted or bypassed");

        users.Email = "reviewer@example.com";
        await Throws(() => app.ApproveStepAsync(draft.Id, waitingForDraftApproval.ApprovalSteps.Single().Id, string.Empty),
            "Required approval signature is enforced server-side");
        var approvedDraft = await app.ApproveStepAsync(draft.Id, waitingForDraftApproval.ApprovalSteps.Single().Id, "signed-draft-v1");
        Check(approvedDraft.Status == EntryStatus.Draft && approvedDraft.ApprovalAuditTrail.Any(audit => audit.Signature == "signed-draft-v1"),
            "Completing all pre-submission approvals returns the editable draft with signature history");
        Check(!finalizations.Events.Any(e => e.EntryId == draft.Id), "Pending and approved drafts do not trigger finalization");

        users.Email = "final@example.com";
        var approvedStepId = approvedDraft.ApprovalSteps.Single().Id;
        var delegatedUtc = DateTimeOffset.UtcNow;
        approvedDraft.ApprovalSteps.Single().DelegatedToEmail = "delegate@example.com";
        approvedDraft.ApprovalSteps.Single().DelegatedToName = "Delegate";
        approvedDraft.ApprovalSteps.Single().DelegatedUtc = delegatedUtc;
        await repo.SaveEntryAsync(approvedDraft);
        var unchanged = await app.SaveDraftSubmissionAsync(form.Id, new() { DraftEntryId = draft.Id, Answers = new() { ["answer"] = "ready", ["__handoff.stepId"] = "start" } });
        var reloadedApproval = (await repo.GetEntryAsync(draft.Id))!;
        var reloadedStep = reloadedApproval.ApprovalSteps.Single();
        Check(unchanged.Answers["__handoff.stepId"] == "final" && reloadedApproval.Answers["__handoff.stepId"] == "final" &&
              reloadedStep.Id == approvedStepId && reloadedStep.Status == ApprovalStepStatus.Approved && reloadedStep.Signature == "signed-draft-v1" &&
              reloadedStep.DelegatedToEmail == "delegate@example.com" && reloadedStep.DelegatedToName == "Delegate" && reloadedStep.DelegatedUtc == delegatedUtc,
            "An unchanged draft save preserves the trusted stage, signed approval and delegation through repository reload");
        var changedFile = new SubmittedFileInput { FieldId = "attachment", File = new StoredFile { FileName = "same.txt", RelativePath = "two.txt", Sha256 = "hash-two" } };
        var editedDraft = await app.SaveDraftSubmissionAsync(form.Id, new()
        {
            DraftEntryId = draft.Id,
            Answers = new() { ["answer"] = "ready" },
            Files = [changedFile]
        });
        Check(editedDraft.ApprovalSteps.Single().Status == ApprovalStepStatus.Pending &&
              editedDraft.ApprovalSteps.Single().DelegatedToEmail is null &&
              editedDraft.ApprovalAuditTrail.Any(audit => audit.Signature == "signed-draft-v1") && editedDraft.Files.Single().Sha256 == "hash-two",
            "A file-only edit resets prior draft approval and delegation while retaining its signed audit history");
        waitingForDraftApproval = await app.SubmitEntryAsync(form.Id, new()
        {
            DraftEntryId = editedDraft.Id,
            Answers = new() { ["answer"] = "ready" },
            Approvers = [new() { Id = "pre", Email = "spoof@example.com" }]
        });
        Check(waitingForDraftApproval.Status == EntryStatus.NeedsApproval && waitingForDraftApproval.ApprovalSteps.Count == 1 &&
              waitingForDraftApproval.ApprovalSteps.Single().Status == ApprovalStepStatus.Pending,
            "Edits made after draft approval require approval again before submission");

        users.Email = "reviewer@example.com";
        approvedDraft = await app.ApproveStepAsync(editedDraft.Id, waitingForDraftApproval.ApprovalSteps.Single().Id, "signed-draft-v2");
        Check(approvedDraft.Status == EntryStatus.Draft, "Repeated draft approval returns the draft to its submitter");
        users.Email = "final@example.com";
        var submittedForPostApproval = await app.SubmitEntryAsync(form.Id, new()
        {
            DraftEntryId = approvedDraft.Id,
            Answers = new() { ["answer"] = "ready" },
            Approvers = [new() { Id = "pre", Email = "spoof@example.com" }]
        });
        Check(submittedForPostApproval.Status == EntryStatus.NeedsApproval && submittedForPostApproval.ApprovalSteps.Count == 3 &&
              submittedForPostApproval.ApprovalSteps.Single(step => step.ApproverId == "pre").Status == ApprovalStepStatus.Approved &&
              submittedForPostApproval.ApprovalSteps.Single(step => step.ApproverId == "legal").ApproverEmail == "legal@example.com" &&
              submittedForPostApproval.ApprovalSteps.Single(step => step.ApproverId == "conditional").ApproverEmail == "conditional@example.com",
            "Approved drafts proceed to assigned post-submission reviewers with conditional stages evaluated from answers");

        users.Email = "legal@example.com";
        var postApproval = await app.ApproveStepAsync(submittedForPostApproval.Id,
            submittedForPostApproval.ApprovalSteps.Single(step => step.ApproverId == "legal").Id, string.Empty);
        Check(!finalizations.Events.Any(e => e.EntryId == draft.Id), "Intermediate post-submission approval does not finalize");
        var approvalCopy = JsonSerializer.Deserialize<EntryRecord>(JsonSerializer.Serialize(postApproval))!;
        approvalCopy.Id = Guid.NewGuid();
        await repo.SaveEntryAsync(approvalCopy);

        users.Email = "conditional@example.com";
        var rejectedAfterSubmission = await app.RejectStepAsync(postApproval.Id,
            postApproval.ApprovalSteps.Single(step => step.ApproverId == "conditional").Id, "Update required");
        users.Email = "final@example.com";
        var resubmitted = await app.ResubmitEntryAsync(rejectedAfterSubmission.Id, new()
        {
            Answers = new() { ["category"] = "yes", ["answer"] = "ready" },
            Approvers = [new() { Id = "pre", Email = "spoof@example.com" }]
        });
        Check(resubmitted.Status == EntryStatus.NeedsApproval && resubmitted.ApprovalSteps.Count == 1 &&
              resubmitted.ApprovalSteps.Single().IsPreSubmission && resubmitted.ApprovalSteps.Single().RequireSignature &&
              resubmitted.ApprovalSteps.Single().ApproverEmail == "reviewer@example.com",
            "Resubmission after a post-approval rejection restarts assigned, signed pre-submission approval");
        users.Email = "reviewer@example.com";
        var reapproved = await app.ApproveStepAsync(resubmitted.Id, resubmitted.ApprovalSteps.Single().Id, "signed-resubmission");
        Check(reapproved.Status == EntryStatus.Draft, "Resubmission must complete pre-approval before it can be submitted again");
        var upgradeCandidate = JsonSerializer.Deserialize<EntryRecord>(JsonSerializer.Serialize(reapproved))!;
        upgradeCandidate.Id = Guid.NewGuid();
        await repo.SaveEntryAsync(upgradeCandidate);

        users.Email = "final@example.com";
        var secondSubmission = await app.SubmitEntryAsync(form.Id, new()
        {
            DraftEntryId = reapproved.Id,
            Answers = new() { ["category"] = "yes", ["answer"] = "ready" },
            Approvers = [new() { Id = "pre", Email = "spoof@example.com" }]
        });
        users.Email = "legal@example.com";
        var secondPostApproval = await app.ApproveStepAsync(secondSubmission.Id,
            secondSubmission.ApprovalSteps.Single(step => step.ApproverId == "legal").Id, string.Empty);
        users.Email = "conditional@example.com";
        var fullyApproved = await app.ApproveStepAsync(secondPostApproval.Id,
            secondPostApproval.ApprovalSteps.Single(step => step.ApproverId == "conditional").Id, string.Empty);
        Check(fullyApproved.Status == EntryStatus.Approved, "Post-submission approvals complete after pre-approval on resubmission");
        Check(finalizations.Events.Count(e => e.EntryId == draft.Id && e.Status == EntryStatus.Approved && e.Title == "Unified workflow") == 1,
            "Only the final post-submission approval triggers finalization");

        var changedApprovalDefinition = serializer.Deserialize(form.Versions[0].DefinitionJson);
        var approverConfiguration = JsonNode.Parse(changedApprovalDefinition.Metadata["approvers"])!.AsArray();
        approverConfiguration[0]!["approverEmail"] = "replacement-reviewer@example.com";
        changedApprovalDefinition.Metadata["approvers"] = approverConfiguration.ToJsonString();
        form.Versions.Add(new FormVersionRecord { VersionNumber = 2, DefinitionJson = serializer.Serialize(changedApprovalDefinition) });
        await repo.SaveFormAsync(form);
        users.Email = "final@example.com";
        var incompatibleApprovalUpgrade = await app.UpgradeHandoffDraftAsync(form.Id, upgradeCandidate.Id, form.Versions[1].Id);
        Check(incompatibleApprovalUpgrade.Draft is null && incompatibleApprovalUpgrade.IncompatibilityReason?.Contains("Approval routing changed", StringComparison.Ordinal) == true,
            "Published approver changes cannot carry forward an earlier signed draft approval");
    }

    private static async Task TestStageTypesAsync(FormsApplicationService app, FakeRepository repo, MutableUserContext users, IFormDefinitionSerializer serializer)
    {
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        var legacy = JsonSerializer.Deserialize<WorkflowStageDefinition>("{\"id\":\"a\",\"name\":\"A\"}", options)!;
        Check(legacy.Type == WorkflowStageType.Handoff, "An untyped legacy stage defaults to handoff");
        var approver = new WorkflowStageDefinition { Id = "review-stage", Name = "Review", Type = WorkflowStageType.Approver, ApproverId = "reviewer",
            Condition = new VisibilityConditionDefinition { Rules = [new VisibilityRuleDefinition { FieldId = "field", Value = "yes" }] } };
        var json = JsonSerializer.Serialize(approver, options);
        var roundTrip = JsonSerializer.Deserialize<WorkflowStageDefinition>(json, options)!;
        Check(json.Contains("\"type\":\"Approver\"", StringComparison.Ordinal) && roundTrip.Type == WorkflowStageType.Approver &&
              roundTrip.Id == "review-stage" && roundTrip.ApproverId == "reviewer" && roundTrip.Condition?.Rules.Single().FieldId == "field",
            "Stage type, separate approver reference and conditions round-trip by name");
        Check(!JsonSerializer.Serialize(legacy, options).Contains("approverId", StringComparison.Ordinal), "Legacy handoff stages omit the absent approver reference");
        foreach (var invalid in new[] { "\"unknown\"", "1", "null", "{}" })
        {
            var rejected = false;
            try { JsonSerializer.Deserialize<WorkflowStageDefinition>($"{{\"type\":{invalid}}}", options); }
            catch (JsonException) { rejected = true; }
            Check(rejected, "Invalid stage type is rejected by the serializer");
        }

        var stagedDefinition = new FormDefinition
        {
            Metadata =
            {
                ["approvers"] = "[{\"id\":\"reviewer\",\"label\":\"Reviewer\",\"approverEmail\":\"reviewer@example.com\"}]",
                ["form.settings"] = JsonSerializer.Serialize(new
                {
                    templatedFormEnabled = true,
                    handoffSteps = new WorkflowStageDefinition[]
                    {
                        new() { Id = "start", Name = "Start" }, approver, new() { Id = "finish", Name = "Finish" }
                    }
                }, options)
            },
            Sections = [new FormSectionDefinition { Fields = [Field("field", "Any")] }]
        };
        TestStageApproverReferences(serializer, stagedDefinition);
        users.Email = "typed@example.com";
        var savedDefinition = await app.SaveDraftAsync(new() { Name = "Ordered stages", Slug = $"ordered-{Guid.NewGuid():N}", Definition = stagedDefinition });
        var reloaded = (await repo.GetFormAsync(savedDefinition.Id))!.DraftDefinition;
        using (var savedSettings = JsonDocument.Parse(reloaded.Metadata["form.settings"]))
        {
            var stages = savedSettings.RootElement.GetProperty("handoffSteps").EnumerateArray().ToList();
            Check(stages.Count == 3 && stages[0].GetProperty("id").GetString() == "start" &&
                  stages[1].GetProperty("id").GetString() == "review-stage" && stages[1].GetProperty("approverId").GetString() == "reviewer" &&
                  stages[1].GetProperty("condition").GetProperty("rules")[0].GetProperty("fieldId").GetString() == "field" &&
                  stages[2].GetProperty("id").GetString() == "finish", "Saved definitions retain stage order, conditions and approver references");
        }
        await Throws(() => app.PublishAsync(savedDefinition.Id), "An ordered approval definition cannot be published before transitions are supported");
        var invalidReference = serializer.Deserialize(serializer.Serialize(stagedDefinition));
        var invalidSettings = JsonNode.Parse(invalidReference.Metadata["form.settings"])!;
        invalidSettings["handoffSteps"]![1]!["approverId"] = "missing";
        invalidReference.Metadata["form.settings"] = invalidSettings.ToJsonString();
        var invalidForm = await app.SaveDraftAsync(new() { Name = "Invalid ordered stages", Slug = $"ordered-{Guid.NewGuid():N}", Definition = invalidReference });
        try
        {
            await app.PublishAsync(invalidForm.Id);
            throw new Exception("An unknown approver reference was published.");
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("unknown approver", StringComparison.Ordinal)) { }
        invalidForm.Versions.Add(new FormVersionRecord { VersionNumber = 1, DefinitionJson = serializer.Serialize(invalidReference) });
        await repo.SaveFormAsync(invalidForm);
        try
        {
            await app.SaveDraftSubmissionAsync(invalidForm.Id, new() { StartNew = true });
            throw new Exception("An unknown approver reference was used at runtime.");
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("unknown approver", StringComparison.Ordinal)) { }

        foreach (var typeProperty in new[] { "\"type\":\"Approver\"", "\"Type\":\"Approver\"", "\"TYPE\":\"Approver\"", "\"type\":\"unknown\"", "\"type\":1", "\"type\":\"Handoff\",\"Type\":\"Approver\"" })
        {
            var definition = new FormDefinition
            {
                Metadata = { ["form.settings"] = $"{{\"templatedFormEnabled\":true,\"handoffSteps\":[{{\"id\":\"first\",\"name\":\"First\"}},{{\"id\":\"next\",\"name\":\"Next\",{typeProperty}}}]}}" },
                Sections = [new FormSectionDefinition { Fields = [Field("field", "Any")] }]
            };
            var form = new FormAggregate { Publication = { AccessMode = FormAccessMode.Authenticated } };
            form.Versions.Add(new FormVersionRecord { VersionNumber = 1, DefinitionJson = serializer.Serialize(definition) });
            await repo.SaveFormAsync(form);
            users.Email = "typed@example.com";
            await Throws(() => app.SaveDraftSubmissionAsync(form.Id, new() { StartNew = true }), "Unsupported or invalid stage type must not be routed as a handoff");
            var unpublished = await app.SaveDraftAsync(new() { Name = "Typed stage", Slug = $"typed-{Guid.NewGuid():N}", Definition = definition });
            await Throws(() => app.PublishAsync(unpublished.Id), "Unsupported or invalid stage type must not be published");
        }

        var supported = new FormDefinition
        {
            Metadata = { ["form.settings"] = "{\"templatedFormEnabled\":true,\"handoffSteps\":[{\"id\":\"a\",\"name\":\"A\",\"type\":\"Handoff\"},{\"id\":\"b\",\"name\":\"B\",\"Type\":\"handoff\"}]}" },
            Sections = [new FormSectionDefinition { Fields = [Field("field", "Any")] }]
        };
        var valid = await app.SaveDraftAsync(new() { Name = "Handoffs", Slug = $"typed-{Guid.NewGuid():N}", Definition = supported });
        await app.PublishAsync(valid.Id);
        var draft = await app.SaveDraftSubmissionAsync(valid.Id, new() { StartNew = true });
        var transferred = await app.TransferDraftSubmissionAsync(valid.Id, new() { DraftEntryId = draft.Id, RecipientEmail = "next@example.com" });
        Check(transferred.Answers["__handoff.stepId"] == "b", "Explicit handoff types retain normal routing");
    }

    private static void TestStageApproverReferences(IFormDefinitionSerializer serializer, FormDefinition source)
    {
        var valid = serializer.Deserialize(serializer.Serialize(source));
        WorkflowStageReferenceValidator.Validate(valid);
        var settings = JsonNode.Parse(valid.Metadata["form.settings"])!;
        settings["approverAssignmentStageIds"] = new JsonObject { ["reviewer"] = "start" };
        valid.Metadata["form.settings"] = settings.ToJsonString();
        WorkflowStageReferenceValidator.Validate(valid);

        void Reject(FormDefinition definition, string expected)
        {
            try { WorkflowStageReferenceValidator.Validate(definition); }
            catch (InvalidOperationException ex) when (ex.Message.Contains(expected, StringComparison.Ordinal)) { return; }
            throw new InvalidOperationException($"Expected reference validation error: {expected}");
        }
        FormDefinition Copy() => serializer.Deserialize(serializer.Serialize(valid));
        var missing = Copy();
        var missingSettings = JsonNode.Parse(missing.Metadata["form.settings"])!;
        missingSettings["handoffSteps"]![1]!.AsObject().Remove("approverId");
        missing.Metadata["form.settings"] = missingSettings.ToJsonString();
        Reject(missing, "must reference a configured approver");
        var unknown = Copy();
        var unknownSettings = JsonNode.Parse(unknown.Metadata["form.settings"])!;
        unknownSettings["handoffSteps"]![1]!["approverId"] = "unknown";
        unknown.Metadata["form.settings"] = unknownSettings.ToJsonString();
        Reject(unknown, "unknown approver");
        var wrongCase = Copy();
        var wrongCaseSettings = JsonNode.Parse(wrongCase.Metadata["form.settings"])!;
        wrongCaseSettings["handoffSteps"]![1]!["approverId"] = "REVIEWER";
        wrongCase.Metadata["form.settings"] = wrongCaseSettings.ToJsonString();
        Reject(wrongCase, "unknown approver");
        var future = Copy();
        var futureSettings = JsonNode.Parse(future.Metadata["form.settings"])!;
        futureSettings["approverAssignmentStageIds"]!["reviewer"] = "finish";
        future.Metadata["form.settings"] = futureSettings.ToJsonString();
        Reject(future, "prior handoff stage");
        var duplicate = Copy();
        var duplicateSettings = JsonNode.Parse(duplicate.Metadata["form.settings"])!;
        var repeated = duplicateSettings["handoffSteps"]![1]!.DeepClone();
        repeated["id"] = "second-review";
        duplicateSettings["handoffSteps"]!.AsArray().Add(repeated);
        duplicate.Metadata["form.settings"] = duplicateSettings.ToJsonString();
        Reject(duplicate, "more than one stage");
        var duplicateDefinitions = Copy();
        duplicateDefinitions.Metadata["approvers"] = "[{\"id\":\"reviewer\"},{\"id\":\"REVIEWER\"}]";
        Reject(duplicateDefinitions, "duplicate approver identifier");
        var absent = Copy();
        absent.Metadata.Remove("approvers");
        Reject(absent, "require configured approvers");
        var duplicateReference = Copy();
        var duplicateReferenceSettings = JsonNode.Parse(duplicateReference.Metadata["form.settings"])!;
        duplicateReferenceSettings["handoffSteps"]![1]!["ApproverId"] = "reviewer";
        duplicateReference.Metadata["form.settings"] = duplicateReferenceSettings.ToJsonString();
        Reject(duplicateReference, "must reference a configured approver");
    }

    private static async Task TestConditionalHandoffAsync(FormsApplicationService app, FakeRepository repo, MutableUserContext users, IFormDefinitionSerializer serializer)
    {
        var settings = JsonSerializer.Serialize(new
        {
            templatedFormEnabled = true,
            handoffSteps = new object[]
            {
                new { id = "start", name = "Start" },
                new { id = "middle", name = "Middle", condition = new { join = 0, rules = new[] { new { fieldId = "category", @operator = 0, value = "yes" } } } },
                new { id = "end", name = "End", condition = new { join = 0, rules = new[] { new { fieldId = "category", @operator = 0, value = "yes" } } } }
            }
        });
        var middle = Field("middleAnswer", "Step:middle");
        middle.Required = true;
        var middleDuration = Field("middleDuration", "Step:middle");
        middleDuration.Kind = FormFieldKind.Duration;
        middleDuration.Required = true;
        var definition = new FormDefinition
        {
            Metadata = { ["form.settings"] = settings },
            Sections = [new FormSectionDefinition { Fields = [Field("category", "Any"), middle, middleDuration] }]
        };
        var form = new FormAggregate { Publication = { AccessMode = FormAccessMode.Authenticated } };
        form.Versions.Add(new FormVersionRecord { VersionNumber = 1, DefinitionJson = serializer.Serialize(definition) });
        await repo.SaveFormAsync(form);
        users.Email = "origin@example.com";
        var skipped = await app.SaveDraftSubmissionAsync(form.Id, new() { StartNew = true, Answers = new() { ["category"] = "no" } });
        await Throws(() => app.TransferDraftSubmissionAsync(form.Id, new() { DraftEntryId = skipped.Id, RecipientEmail = "other@example.com" }), "No transfer is allowed when all later stages are skipped");
        var submitted = await app.SubmitEntryAsync(form.Id, new() { DraftEntryId = skipped.Id });
        Check(submitted.Status == EntryStatus.Submitted && submitted.Answers["__handoff.stepId"] == "start", "The last active stage submits without answers belonging to skipped stages");

        var included = await app.SaveDraftSubmissionAsync(form.Id, new() { StartNew = true, Answers = new() { ["category"] = "yes" } });
        await Throws(() => app.SubmitEntryAsync(form.Id, new() { DraftEntryId = included.Id }), "Submission cannot bypass an active stage");
        var transferred = await app.TransferDraftSubmissionAsync(form.Id, new() { DraftEntryId = included.Id, RecipientEmail = "middle@example.com" });
        Check(transferred.Answers["__handoff.stepId"] == "middle", "A matching condition routes to its stage");
        users.Email = "middle@example.com";
        await Throws(() => app.TransferDraftSubmissionAsync(form.Id, new() { DraftEntryId = included.Id, RecipientEmail = "end@example.com" }), "An active stage's required fields remain enforced");
        await app.SaveDraftSubmissionAsync(form.Id, new() { DraftEntryId = included.Id, Answers = new() { ["middleAnswer"] = "complete", ["middleDuration"] = "{\"start\":\"2020-01-01\",\"end\":\"2020-02-01\"}" } });
        transferred = await app.TransferDraftSubmissionAsync(form.Id, new() { DraftEntryId = included.Id, RecipientEmail = "end@example.com" });
        Check(transferred.Answers["__handoff.stepId"] == "end", "The next matching stage is reached after completion");
        users.Email = "end@example.com";
        submitted = await app.SubmitEntryAsync(form.Id, new() { DraftEntryId = included.Id });
        Check(submitted.Status == EntryStatus.Submitted && submitted.Answers["middleAnswer"] == "complete", "An included route submits after all active stages");

        var changed = serializer.Deserialize(form.Versions[0].DefinitionJson);
        var changedSettings = JsonNode.Parse(changed.Metadata["form.settings"])!;
        changedSettings["handoffSteps"]![2]!["condition"] = null;
        changed.Metadata["form.settings"] = changedSettings.ToJsonString();
        form.Versions.Add(new FormVersionRecord { VersionNumber = 2, DefinitionJson = serializer.Serialize(changed) });
        await repo.SaveFormAsync(form);
        users.Email = "origin@example.com";
        var branch = await app.SaveDraftSubmissionAsync(form.Id, new() { StartNew = true, Answers = new() { ["category"] = "no" } });
        transferred = await app.TransferDraftSubmissionAsync(form.Id, new() { DraftEntryId = branch.Id, RecipientEmail = "end@example.com" });
        Check(transferred.Answers["__handoff.stepId"] == "end" && !transferred.Answers.ContainsKey("__handoff.assignment.middle.email"), "Nonmatching intermediate stage is skipped while the next active stage is assigned");
        users.Email = "end@example.com";
        await app.SaveDraftSubmissionAsync(form.Id, new() { DraftEntryId = branch.Id, Answers = new() { ["category"] = "yes" } });
        await Throws(() => app.SubmitEntryAsync(form.Id, new() { DraftEntryId = branch.Id }), "Submission cannot bypass an earlier stage that became active");
        Check((await repo.GetEntryAsync(branch.Id))!.Status == EntryStatus.Draft, "Blocked submission preserves the draft");
        var advancingDefinition = serializer.Deserialize(form.Versions[1].DefinitionJson);
        var advancingSettings = JsonNode.Parse(advancingDefinition.Metadata["form.settings"])!;
        advancingSettings["handoffSteps"]!.AsArray().Add(JsonNode.Parse("{\"id\":\"tail\",\"name\":\"Tail\"}"));
        advancingDefinition.Metadata["form.settings"] = advancingSettings.ToJsonString();
        var advancingForm = new FormAggregate { Publication = { AccessMode = FormAccessMode.Authenticated } };
        advancingForm.Versions.Add(new FormVersionRecord { VersionNumber = 1, DefinitionJson = serializer.Serialize(advancingDefinition) });
        await repo.SaveFormAsync(advancingForm);
        users.Email = "origin@example.com";
        var advancingDraft = await app.SaveDraftSubmissionAsync(advancingForm.Id, new() { StartNew = true, Answers = new() { ["category"] = "no" } });
        await app.TransferDraftSubmissionAsync(advancingForm.Id, new() { DraftEntryId = advancingDraft.Id, RecipientEmail = "end@example.com" });
        users.Email = "end@example.com";
        await app.SaveDraftSubmissionAsync(advancingForm.Id, new() { DraftEntryId = advancingDraft.Id, Answers = new() { ["category"] = "yes" } });
        await Throws(() => app.TransferDraftSubmissionAsync(advancingForm.Id, new() { DraftEntryId = advancingDraft.Id, RecipientEmail = "tail@example.com" }), "Forward transfer cannot bypass an earlier stage that became active");
        Check((await repo.GetEntryAsync(advancingDraft.Id))!.SubmittedByEmail == "end@example.com", "Blocked advance preserves draft ownership");
        var returned = await app.TransferDraftSubmissionAsync(form.Id, new() { DraftEntryId = branch.Id, TargetStageId = "start", RecipientEmail = "origin@example.com" });
        Check(!returned.Answers.ContainsKey("__handoff.assignment.end.email"), "Returning clears later stage assignments");
        users.Email = "origin@example.com";
        await app.SaveDraftSubmissionAsync(form.Id, new() { DraftEntryId = branch.Id, Answers = new() { ["category"] = "yes" } });
        transferred = await app.TransferDraftSubmissionAsync(form.Id, new() { DraftEntryId = branch.Id, RecipientEmail = "middle@example.com" });
        Check(transferred.Answers["__handoff.stepId"] == "middle", "Stage conditions are reevaluated after a return and answer change");
        users.Email = "middle@example.com";
        var nextDefinition = serializer.Deserialize(form.Versions[1].DefinitionJson);
        var nextSettings = JsonNode.Parse(nextDefinition.Metadata["form.settings"])!;
        nextSettings["handoffSteps"]![1]!["condition"]!["rules"]![0]!["value"] = "different";
        nextDefinition.Metadata["form.settings"] = nextSettings.ToJsonString();
        form.Versions.Add(new FormVersionRecord { VersionNumber = 3, DefinitionJson = serializer.Serialize(nextDefinition) });
        await repo.SaveFormAsync(form);
        var upgrade = await app.UpgradeHandoffDraftAsync(form.Id, branch.Id, form.Versions[2].Id);
        Check(upgrade.Draft is null && upgrade.IncompatibilityReason?.Contains("conditions", StringComparison.Ordinal) == true, "Changed conditions block upgrading a routed draft");

        var malformed = serializer.Deserialize(form.Versions[0].DefinitionJson);
        var node = JsonNode.Parse(malformed.Metadata["form.settings"])!;
        node["handoffSteps"]![1]!["condition"]!["rules"]![0]!["fieldId"] = "missing";
        malformed.Metadata["form.settings"] = node.ToJsonString();
        var badForm = new FormAggregate { Publication = { AccessMode = FormAccessMode.Authenticated } };
        badForm.Versions.Add(new FormVersionRecord { VersionNumber = 1, DefinitionJson = serializer.Serialize(malformed) });
        await repo.SaveFormAsync(badForm);
        users.Email = "origin@example.com";
        var badDraft = await app.SaveDraftSubmissionAsync(badForm.Id, new() { Answers = new() { ["category"] = "no" } });
        await Throws(() => app.SubmitEntryAsync(badForm.Id, new() { DraftEntryId = badDraft.Id }), "An invalid condition cannot silently skip a stage");
    }

    private static async Task TestStageApproverAssignmentAsync(FormsApplicationService app, FakeRepository repo, MutableUserContext users, IFormDefinitionSerializer serializer)
    {
        var definition = new FormDefinition
        {
            Metadata =
            {
                ["approvers"] = "[{\"id\":\"review\",\"label\":\"Review\",\"approverEmail\":\"fixed@example.com\",\"approvalTiming\":\"BeforeSubmission\"}]",
                ["form.settings"] = "{\"templatedFormEnabled\":true,\"handoffSteps\":[{\"id\":\"start\",\"name\":\"Start\"},{\"id\":\"end\",\"name\":\"End\"}],\"approverAssignmentStageIds\":{\"review\":\"start\"}}"
            },
            Sections = [new FormSectionDefinition { Fields = [Field("answer", "Any")] }]
        };
        var form = new FormAggregate { Publication = { AccessMode = FormAccessMode.Authenticated } };
        form.Versions.Add(new FormVersionRecord { VersionNumber = 1, DefinitionJson = serializer.Serialize(definition) });
        await repo.SaveFormAsync(form);
        users.Email = "origin@example.com";
        var draft = await app.SaveDraftSubmissionAsync(form.Id, new() { Answers = new() { ["__handoff.assignment.start.email"] = "spoof@example.com", ["answer"] = "one" } });
        Check(draft.Answers["__handoff.assignment.start.email"] == "origin@example.com", "Initial assignment is server controlled");
        var firstAssignment = HandoffAssignments.Find(draft.Answers, "start", "start");
        Check(firstAssignment?.Email == "origin@example.com" && firstAssignment?.Name == "origin@example.com", "The recorded stage participant can be suggested for returns");
        var legacyAnswers = new Dictionary<string, string?> { ["__templated.initiatorEmail"] = "legacy@example.com", ["__templated.initiatorName"] = "Legacy Owner" };
        var legacyAssignment = HandoffAssignments.Find(legacyAnswers, "start", "start");
        Check(legacyAssignment?.Email == "legacy@example.com" && legacyAssignment?.Name == "Legacy Owner" && HandoffAssignments.Find(legacyAnswers, "end", "start") is null, "Legacy initiator fallback applies only to the first stage");
        await app.TransferDraftSubmissionAsync(form.Id, new() { DraftEntryId = draft.Id, RecipientEmail = "final@example.com" });
        users.Email = "final@example.com";
        var pending = await app.SubmitEntryAsync(form.Id, new() { DraftEntryId = draft.Id, Answers = new() { ["__handoff.assignment.start.email"] = "spoof@example.com" }, Approvers = [new() { Id = "review", Email = "spoof@example.com" }] });
        Check(pending.ApprovalSteps.Single().ApproverEmail == "origin@example.com", "Approver uses the trusted earlier stage assignee rather than fixed or supplied email");
        users.Email = "fixed@example.com";
        await Throws(() => app.ApproveStepAsync(draft.Id, pending.ApprovalSteps.Single().Id, ""), "Fixed employee cannot act on a dynamically assigned approval");
        users.Email = "origin@example.com";
        var returned = await app.RejectDraftApprovalAsync(draft.Id, pending.ApprovalSteps.Single().Id, new() { Reason = "Revise", TargetStageId = "start", RecipientEmail = "replacement@example.com" });
        Check(returned.Answers["__handoff.assignment.start.email"] == "replacement@example.com", "Returning a draft updates the stage assignment");
        users.Email = "replacement@example.com";
        await app.TransferDraftSubmissionAsync(form.Id, new() { DraftEntryId = draft.Id, RecipientEmail = "final@example.com" });
        users.Email = "final@example.com";
        pending = await app.SubmitEntryAsync(form.Id, new() { DraftEntryId = draft.Id });
        Check(pending.ApprovalSteps.Single().ApproverEmail == "replacement@example.com", "Reapproval uses the replacement stage participant");
        users.Email = "origin@example.com";
        await Throws(() => app.ApproveStepAsync(draft.Id, pending.ApprovalSteps.Single().Id, ""), "Former stage participant cannot approve after reassignment");
        users.Email = "replacement@example.com";
        var approved = await app.ApproveStepAsync(draft.Id, pending.ApprovalSteps.Single().Id, "");
        Check(approved.Status == EntryStatus.Draft, "The assigned stage participant can approve");

        users.Email = "other-origin@example.com";
        var returnDraft = await app.SaveDraftSubmissionAsync(form.Id, new() { StartNew = true });
        await app.TransferDraftSubmissionAsync(form.Id, new() { DraftEntryId = returnDraft.Id, RecipientEmail = "other-final@example.com" });
        users.Email = "other-final@example.com";
        var returnPending = await app.SubmitEntryAsync(form.Id, new() { DraftEntryId = returnDraft.Id });
        users.Email = "other-origin@example.com";
        var returnApproved = await app.ApproveStepAsync(returnDraft.Id, returnPending.ApprovalSteps.Single().Id, "");
        users.Email = "other-final@example.com";
        var returnedAfterApproval = await app.TransferDraftSubmissionAsync(form.Id, new() { DraftEntryId = returnApproved.Id, TargetStageId = "start", RecipientEmail = "other-origin@example.com" });
        Check(returnedAfterApproval.ApprovalSteps.Single().Status == ApprovalStepStatus.Pending && returnedAfterApproval.ApprovalAuditTrail.Any(audit => audit.Action == ApprovalAuditAction.StepApproved), "Returning a draft invalidates completed approvals without losing audit history");

        var updatedDefinition = serializer.Deserialize(form.Versions[0].DefinitionJson);
        var settings = JsonNode.Parse(updatedDefinition.Metadata["form.settings"])!.AsObject();
        settings["approverAssignmentStageIds"]!["review"] = "end";
        updatedDefinition.Metadata["form.settings"] = settings.ToJsonString();
        form.Versions.Add(new FormVersionRecord { VersionNumber = 2, DefinitionJson = serializer.Serialize(updatedDefinition) });
        await repo.SaveFormAsync(form);
        users.Email = "final@example.com";
        var upgrade = await app.UpgradeHandoffDraftAsync(form.Id, approved.Id, form.Versions[1].Id);
        Check(upgrade.Draft is null && upgrade.IncompatibilityReason?.Contains("Approval routing changed", StringComparison.Ordinal) == true,
            "Changing the assignment source prevents carrying a signed approval into a newer version");

        users.Email = "new-origin@example.com";
        var futureDraft = await app.SaveDraftSubmissionAsync(form.Id, new() { StartNew = true });
        Check(futureDraft.ApprovalSteps.Count == 0, "A draft can be saved before its assigned future stage is reached");
        await app.TransferDraftSubmissionAsync(form.Id, new() { DraftEntryId = futureDraft.Id, RecipientEmail = "new-final@example.com" });
        users.Email = "new-final@example.com";
        var futurePending = await app.SubmitEntryAsync(form.Id, new() { DraftEntryId = futureDraft.Id });
        Check(futurePending.ApprovalSteps.Single().ApproverEmail == "new-final@example.com", "A later handoff participant is resolved when the draft reaches approval");

        var missing = new EntryRecord { FormId = form.Id, FormVersionId = form.Versions[1].Id, Status = EntryStatus.Draft, SubmittedByEmail = users.Email, Answers = new() { ["__handoff.stepId"] = "end" } };
        await repo.SaveEntryAsync(missing);
        await Throws(() => app.SubmitEntryAsync(form.Id, new() { DraftEntryId = missing.Id }), "Submission cannot skip an approval whose stage assignment is missing");
        Check((await repo.GetEntryAsync(missing.Id))!.Status == EntryStatus.Draft, "Missing stage assignment leaves the draft unchanged");
    }

    private static async Task TestDraftUpgradeAsync(FormsApplicationService app, FakeRepository repo, MutableUserContext users, IFormDefinitionSerializer serializer)
    {
        var original = new FormDefinition
        {
            Metadata = { ["form.settings"] = "{\"templatedFormEnabled\":true,\"handoffSteps\":[{\"id\":\"one\",\"name\":\"First\"},{\"id\":\"two\",\"name\":\"Second\"}]}" },
            Sections = [new FormSectionDefinition { Fields = [Field("first", "Initiator"), Field("second", "Recipient"), Field("attachment", "Initiator"), Field("earlierOptional", "Initiator")] }]
        };
        var form = new FormAggregate { Publication = { AccessMode = FormAccessMode.Authenticated } };
        var v1 = new FormVersionRecord { VersionNumber = 1, DefinitionJson = serializer.Serialize(original) };
        form.Versions.Add(v1);
        await repo.SaveFormAsync(form);
        users.Email = "first@example.com";
        var file = new SubmittedFileInput { FieldId = "attachment", File = new StoredFile { FileName = "one.txt", RelativePath = "one.txt", Sha256 = "hash" } };
        var draft = await app.SaveDraftSubmissionAsync(form.Id, new() { Answers = new() { ["first"] = "answer" }, Files = [file] });
        await app.TransferDraftSubmissionAsync(form.Id, new() { DraftEntryId = draft.Id, RecipientEmail = "second@example.com" });
        var updated = serializer.Deserialize(v1.DefinitionJson);
        updated.Title = "Updated title";
        updated.Sections[0].Fields.Add(Field("new", "Recipient"));
        var v2 = new FormVersionRecord { VersionNumber = 2, DefinitionJson = serializer.Serialize(updated) };
        form.Versions.Add(v2);
        await Throws(() => app.UpgradeHandoffDraftAsync(form.Id, draft.Id, v2.Id), "Former owner cannot upgrade transferred draft");
        users.Email = "second@example.com";
        await Throws(() => app.UpgradeHandoffDraftAsync(form.Id, draft.Id, v1.Id), "Upgrade rejects stale displayed version");
        var upgrade = await app.UpgradeHandoffDraftAsync(form.Id, draft.Id, v2.Id);
        Check(upgrade.IncompatibilityReason is null && upgrade.Draft is not null, "Compatible draft upgrades");
        var loaded = (await repo.GetEntryAsync(draft.Id))!;
        Check(loaded.FormVersionId == v2.Id && loaded.SubmittedByEmail == users.Email && loaded.Answers["first"] == "answer" && loaded.Answers["__handoff.stepId"] == "two" && loaded.Files.Single().FileName == "one.txt", "Upgrade preserves ownership, stage, answers and files");
        Check(loaded.Revisions.Count == 3, "Upgrade creates an audit revision");
        await app.SaveDraftSubmissionAsync(form.Id, new() { DraftEntryId = draft.Id, Answers = new() { ["second"] = "complete" } });

        var v3 = new FormVersionRecord { VersionNumber = 3, DefinitionJson = v2.DefinitionJson };
        form.Versions.Add(v3);
        repo.WriteBarrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool> UpgradeRace() { try { return (await app.UpgradeHandoffDraftAsync(form.Id, draft.Id, v3.Id)).Draft is not null; } catch (InvalidOperationException) { return false; } }
        var races = await Task.WhenAll(UpgradeRace(), UpgradeRace());
        repo.WriteBarrier = null;
        Check(races.Count(success => success) == 1, "Concurrent upgrades have one winner");
        loaded = (await repo.GetEntryAsync(draft.Id))!;
        Check(loaded.FormVersionId == v3.Id && loaded.Answers["second"] == "complete" && loaded.Files.Count == 1, "Concurrent upgrade preserves committed data");

        var changed = serializer.Deserialize(v3.DefinitionJson);
        changed.Sections[0].Fields.Single(f => f.Id == "first").Kind = FormFieldKind.Number;
        var v4 = new FormVersionRecord { VersionNumber = 4, DefinitionJson = serializer.Serialize(changed) };
        form.Versions.Add(v4);
        var incompatible = await app.UpgradeHandoffDraftAsync(form.Id, draft.Id, v4.Id);
        Check(incompatible.Draft is null && incompatible.IncompatibilityReason is not null, "Changed question blocks upgrade");
        Check((await repo.GetEntryAsync(draft.Id))!.FormVersionId == v3.Id, "Failed upgrade leaves old draft unchanged");

        var newRequired = serializer.Deserialize(v3.DefinitionJson);
        newRequired.Sections[0].Fields.Single(f => f.Id == "earlierOptional").Required = true;
        var v5 = new FormVersionRecord { VersionNumber = 5, DefinitionJson = serializer.Serialize(newRequired) };
        form.Versions.Add(v5);
        Check((await app.UpgradeHandoffDraftAsync(form.Id, draft.Id, v5.Id)).Draft is null, "New requirement on an existing earlier-stage question blocks upgrade");

        var reordered = serializer.Deserialize(v3.DefinitionJson);
        reordered.Metadata["form.settings"] = "{\"templatedFormEnabled\":true,\"handoffSteps\":[{\"id\":\"two\",\"name\":\"Second\"},{\"id\":\"one\",\"name\":\"First\"}]}";
        var v6 = new FormVersionRecord { VersionNumber = 6, DefinitionJson = serializer.Serialize(reordered) };
        form.Versions.Add(v6);
        Check((await app.UpgradeHandoffDraftAsync(form.Id, draft.Id, v6.Id)).Draft is null, "Reordered stages block upgrade");
        await Throws(() => app.SaveDraftSubmissionAsync(form.Id, new() { StartNew = true, ExpectedFormVersionId = v5.Id }), "Restart rejects stale version");
        await Throws(() => app.SaveDraftSubmissionAsync(form.Id, new() { StartNew = true, DraftEntryId = draft.Id }), "Restart cannot specify existing draft");
        var fresh = await app.SaveDraftSubmissionAsync(form.Id, new() { StartNew = true, ExpectedFormVersionId = v6.Id });
        Check(fresh.Id != draft.Id && fresh.FormVersionId == v6.Id && fresh.Answers["__handoff.stepId"] == "two" && !fresh.Answers.ContainsKey("first") && fresh.Files.Count == 0, "Restart creates a separate empty first-stage draft");
        loaded = (await repo.GetEntryAsync(draft.Id))!;
        Check(loaded.FormVersionId == v3.Id && loaded.Answers["first"] == "answer" && loaded.Files.Count == 1, "Restart leaves original draft intact");
    }

    private static async Task TestDraftUpgradeEditsAsync(FormsApplicationService app, FakeRepository repo, MutableUserContext users, IFormDefinitionSerializer serializer)
    {
        var form = new FormAggregate { Publication = { AccessMode = FormAccessMode.Authenticated } };
        var prefix = form.Id.ToString("N")[^6..];
        var oldId = $"{prefix}-old-label-abc123";
        var newId = $"{prefix}-new-label-abc123";
        var oldOption = $"{prefix}-old-label-old-choice-def456";
        var newOption = $"{prefix}-new-label-new-choice-def456";
        var oldFile = $"{prefix}-old-file-ghi789";
        var newFile = $"{prefix}-new-file-ghi789";
        var choice = Field(oldId, "Initiator");
        choice.Kind = FormFieldKind.Select;
        choice.Options = [new FormFieldOption { Value = oldOption, Label = "Old choice" }];
        var fileField = Field(oldFile, "Initiator");
        fileField.Kind = FormFieldKind.File;
        var removed = Field("removed", "Initiator");
        var information = Field("info", "Initiator");
        information.Kind = FormFieldKind.Custom;
        information.CustomKind = "information";
        var original = new FormDefinition
        {
            Title = "Original",
            Metadata = { ["form.settings"] = "{\"templatedFormEnabled\":true,\"handoffSteps\":[{\"id\":\"one\",\"name\":\"First\"},{\"id\":\"two\",\"name\":\"Second\"}]}" },
            Sections = [new FormSectionDefinition { Fields = [choice, fileField, Field("numeric", "Initiator"), information] }, new FormSectionDefinition { Fields = [removed, Field("removedFile", "Initiator")] }]
        };
        var v1 = new FormVersionRecord { VersionNumber = 1, DefinitionJson = serializer.Serialize(original) };
        form.Versions.Add(v1);
        await repo.SaveFormAsync(form);
        users.Email = "upgrade-first@example.com";
        var draft = await app.SaveDraftSubmissionAsync(form.Id, new()
        {
            Answers = new() { [oldId] = oldOption, ["removed"] = "retained", ["numeric"] = "42.5" },
            Files = [new SubmittedFileInput { FieldId = oldFile, File = new StoredFile { FileName = "preserved.txt", RelativePath = "preserved.txt", Sha256 = "hash" } },
                     new SubmittedFileInput { FieldId = "removedFile", File = new StoredFile { FileName = "archived.txt", RelativePath = "archived.txt", Sha256 = "hash2" } }]
        });
        await app.TransferDraftSubmissionAsync(form.Id, new() { DraftEntryId = draft.Id, RecipientEmail = "upgrade-next@example.com" });
        users.Email = "upgrade-next@example.com";
        var updated = serializer.Deserialize(v1.DefinitionJson);
        updated.Title = "Renamed form";
        updated.Description = "Revised description";
        var section = updated.Sections[0];
        section.Title = "New section title";
        section.Description = "New section description";
        section.Fields[0].Id = newId;
        section.Fields[0].Label = "New label";
        section.Fields[0].HelpText = "New hint";
        section.Fields[0].Placeholder = "New placeholder";
        section.Fields[0].MultiSelect = true;
        section.Fields[0].Options[0].Value = newOption;
        section.Fields[0].Options[0].Label = "New choice";
        section.Fields[1].Id = newFile;
        section.Fields.Single(f => f.Id == "numeric").Kind = FormFieldKind.Number;
        section.Fields.Single(f => f.Id == "info").CustomKind = "heading";
        section.Fields.Reverse();
        updated.Sections.RemoveAt(1);
        updated.Sections.Insert(0, new FormSectionDefinition { Title = "Added", Fields = [Field("added", "Recipient")] });
        var v2 = new FormVersionRecord { VersionNumber = 2, DefinitionJson = serializer.Serialize(updated) };
        form.Versions.Add(v2);
        var result = await app.UpgradeHandoffDraftAsync(form.Id, draft.Id, v2.Id);
        Check(result.Draft is not null, $"Presentation, reorder, addition/removal and unambiguous generated identifier changes upgrade: {result.IncompatibilityReason}");
        var loaded = (await repo.GetEntryAsync(draft.Id))!;
        Check(!loaded.Answers.ContainsKey(oldId) && loaded.Revisions.Any(r => r.Answers.TryGetValue(oldId, out var old) && old == oldOption) && loaded.Answers[newId] == JsonSerializer.Serialize(new[] { newOption }) && loaded.Answers["removed"] == "retained" && loaded.Answers["numeric"] == "42.5", "Upgrade archives renamed identifiers, safely converts types and retains removed answers");
        Check(loaded.Files.Any(f => f.FieldId == newFile && f.FileName == "preserved.txt") && loaded.Files.Any(f => f.FieldId == "removedFile" && f.FileName == "archived.txt") && loaded.Answers["__handoff.assignment.one.email"] == "upgrade-first@example.com", "Upgrade remaps file metadata and preserves removed attachments and assignment");
        await Throws(() => app.SaveDraftSubmissionAsync(form.Id, new() { DraftEntryId = draft.Id, Answers = new() { ["REMOVED"] = "tamper" } }), "Removed answers cannot be modified with different key casing");
        await Throws(() => app.SaveDraftSubmissionAsync(form.Id, new() { DraftEntryId = draft.Id, Answers = new() { ["REMOVEDFILE"] = null } }), "Removed attachments cannot be deleted by a later participant");
        loaded = await app.SaveDraftSubmissionAsync(form.Id, new() { DraftEntryId = draft.Id, Answers = new() { ["added"] = "later" } });
        Check(loaded.Answers["removed"] == "retained" && loaded.Files.Count == 2 && loaded.Files.Any(f => f.FieldId == newFile), "Later draft saves preserve removed data and migrated files");

        var multiple = serializer.Deserialize(v2.DefinitionJson);
        var multiField = multiple.Sections.SelectMany(s => s.Fields).Single(f => f.Id == newId);
        var secondOption = $"{prefix}-new-label-second-xyz123";
        multiField.Options.Add(new FormFieldOption { Value = secondOption, Label = "Second" });
        var v3 = new FormVersionRecord { VersionNumber = 3, DefinitionJson = serializer.Serialize(multiple) };
        form.Versions.Add(v3);
        Check((await app.UpgradeHandoffDraftAsync(form.Id, draft.Id, v3.Id)).Draft is not null, "Adding options is compatible");
        await app.TransferDraftSubmissionAsync(form.Id, new() { DraftEntryId = draft.Id, TargetStageId = "one", RecipientEmail = "upgrade-first@example.com" });
        users.Email = "upgrade-first@example.com";
        await app.SaveDraftSubmissionAsync(form.Id, new() { DraftEntryId = draft.Id, Answers = new() { [newId] = JsonSerializer.Serialize(new[] { newOption, secondOption }) } });
        await app.TransferDraftSubmissionAsync(form.Id, new() { DraftEntryId = draft.Id, RecipientEmail = "upgrade-next@example.com" });
        users.Email = "upgrade-next@example.com";
        var single = serializer.Deserialize(v3.DefinitionJson);
        single.Sections.SelectMany(s => s.Fields).Single(f => f.Id == newId).MultiSelect = false;
        var v4 = new FormVersionRecord { VersionNumber = 4, DefinitionJson = serializer.Serialize(single) };
        form.Versions.Add(v4);
        var rejected = await app.UpgradeHandoffDraftAsync(form.Id, draft.Id, v4.Id);
        loaded = (await repo.GetEntryAsync(draft.Id))!;
        Check(rejected.Draft is null && loaded.FormVersionId == v3.Id && loaded.Answers[newId] == JsonSerializer.Serialize(new[] { newOption, secondOption }) && loaded.Files.Count == 2, "Multiple selections cannot be reduced to one and failure leaves all data unchanged");

        var ambiguous = serializer.Deserialize(v3.DefinitionJson);
        var ambiguousSection = ambiguous.Sections.Single(s => s.Fields.Any(f => f.Id == newId));
        ambiguousSection.Fields.Single(f => f.Id == newId).Id = $"{prefix}-first-abc123";
        ambiguousSection.Fields.Add(Field($"{prefix}-second-abc123", "Initiator"));
        var v5 = new FormVersionRecord { VersionNumber = 5, DefinitionJson = serializer.Serialize(ambiguous) };
        form.Versions.Add(v5);
        rejected = await app.UpgradeHandoffDraftAsync(form.Id, draft.Id, v5.Id);
        Check(rejected.Draft is null && rejected.IncompatibilityReason?.Contains("ambiguous", StringComparison.OrdinalIgnoreCase) == true && (await repo.GetEntryAsync(draft.Id))!.FormVersionId == v3.Id, "Ambiguous generated suffixes never guess a mapping or mutate the draft");
    }

    private static async Task TestDraftUpgradeRoutingAsync(FormsApplicationService app, FakeRepository repo, MutableUserContext users, IFormDefinitionSerializer serializer)
    {
        var form = new FormAggregate { Publication = { AccessMode = FormAccessMode.Authenticated } };
        var prefix = form.Id.ToString("N")[^6..];
        var oldId = $"{prefix}-old-aaa111";
        var newId = $"{prefix}-new-aaa111";
        var oldValue = $"{prefix}-old-yes-bbb222";
        var newValue = $"{prefix}-new-yes-bbb222";
        var field = Field(oldId, "Initiator");
        field.Kind = FormFieldKind.Select;
        field.Options = [new FormFieldOption { Value = oldValue, Label = "Yes" }];
        var condition = new VisibilityConditionDefinition { Rules = [new VisibilityRuleDefinition { FieldId = oldId, Operator = VisibilityRuleOperator.Equals, Value = oldValue }] };
        var definition = new FormDefinition
        {
            Metadata = { ["form.settings"] = JsonSerializer.Serialize(new { templatedFormEnabled = true, handoffSteps = new object[] { new { id = "one", name = "One" }, new { id = "two", name = "Two", condition } } }) },
            Sections = [new FormSectionDefinition { Fields = [field] }]
        };
        var v1 = new FormVersionRecord { VersionNumber = 1, DefinitionJson = serializer.Serialize(definition) };
        form.Versions.Add(v1);
        await repo.SaveFormAsync(form);
        users.Email = "route-first@example.com";
        var draft = await app.SaveDraftSubmissionAsync(form.Id, new() { Answers = new() { [oldId] = oldValue } });
        await app.TransferDraftSubmissionAsync(form.Id, new() { DraftEntryId = draft.Id, RecipientEmail = "route-next@example.com" });
        users.Email = "route-next@example.com";
        var current = serializer.Deserialize(v1.DefinitionJson);
        current.Sections[0].Fields[0].Id = newId;
        current.Sections[0].Fields[0].Options[0].Value = newValue;
        var settings = JsonNode.Parse(current.Metadata["form.settings"])!;
        settings["handoffSteps"]![1]!["condition"]!["Rules"]![0]!["FieldId"] = newId;
        settings["handoffSteps"]![1]!["condition"]!["Rules"]![0]!["Value"] = newValue;
        current.Metadata["form.settings"] = settings.ToJsonString();
        var v2 = new FormVersionRecord { VersionNumber = 2, DefinitionJson = serializer.Serialize(current) };
        form.Versions.Add(v2);
        var upgrade = await app.UpgradeHandoffDraftAsync(form.Id, draft.Id, v2.Id);
        Check(upgrade.Draft?.Answers[newId] == newValue, $"Equivalent renamed routing references remain compatible: {upgrade.IncompatibilityReason}");
        await Throws(() => app.SaveDraftSubmissionAsync(form.Id, new() { DraftEntryId = draft.Id, Answers = new() { [newId] = "tamper" } }), "Renamed earlier-stage answers remain protected");
    }

    private static async Task TestDraftRouteRecoveryAsync(FormsApplicationService app, FakeRepository repo, MutableUserContext users, IFormDefinitionSerializer serializer)
    {
        var oldSlug = $"old-{Guid.NewGuid():N}";
        var newSlug = $"new-{Guid.NewGuid():N}";
        var definition = new FormDefinition
        {
            Metadata = { ["form.settings"] = "{\"templatedFormEnabled\":true,\"handoffSteps\":[{\"id\":\"one\",\"name\":\"First\"},{\"id\":\"two\",\"name\":\"Second\"}]}" },
            Sections = [new FormSectionDefinition { Fields = [Field("answer", "Initiator")] }]
        };
        var form = new FormAggregate { Publication = { AccessMode = FormAccessMode.Authenticated, Slug = oldSlug } };
        form.Versions.Add(new FormVersionRecord { VersionNumber = 1, DefinitionJson = serializer.Serialize(definition) });
        await repo.SaveFormAsync(form);
        users.Email = "route-origin@example.com";
        var draft = await app.SaveDraftSubmissionAsync(form.Id, new() { Answers = new() { ["answer"] = "private" } });
        await app.TransferDraftSubmissionAsync(form.Id, new() { DraftEntryId = draft.Id, RecipientEmail = "route-owner@example.com" });
        form.Publication.Slug = newSlug;
        var other = new FormAggregate { Publication = { AccessMode = FormAccessMode.Authenticated, Slug = oldSlug } };
        other.Versions.Add(new FormVersionRecord { VersionNumber = 1, DefinitionJson = serializer.Serialize(definition) });
        await repo.SaveFormAsync(other);
        Check(await app.ResolveHandoffDraftRouteAsync(draft.Id) is null, "Former participant cannot resolve a transferred draft");
        users.Email = "route-owner@example.com";
        var route = await app.ResolveHandoffDraftRouteAsync(draft.Id);
        Check(route?.FormId == form.Id && route.Slug == newSlug && route.FormId != other.Id, "Draft route ignores an old slug now owned by a different form");
        Check(await app.ResolveHandoffDraftRouteAsync(Guid.NewGuid()) is null, "Unknown draft has the same empty result as an unauthorized draft");
        users.Authenticated = false;
        Check(await app.ResolveHandoffDraftRouteAsync(draft.Id) is null, "Anonymous users cannot resolve a draft route");
        users.Authenticated = true;
        var stored = (await repo.GetEntryAsync(draft.Id))!;
        stored.Status = EntryStatus.Submitted;
        await repo.SaveEntryAsync(stored);
        Check(await app.ResolveHandoffDraftRouteAsync(draft.Id) is null, "A submitted entry is not a recoverable draft");
    }

    private static async Task TestNewRequiredEarlierStageAsync(FormsApplicationService app, FakeRepository repo, MutableUserContext users, IFormDefinitionSerializer serializer)
    {
        var definition = new FormDefinition
        {
            Metadata = { ["form.settings"] = "{\"templatedFormEnabled\":true,\"handoffSteps\":[{\"id\":\"one\",\"name\":\"First\"},{\"id\":\"two\",\"name\":\"Second\"}]}" },
            Sections = [new FormSectionDefinition { Fields = [Field("existing", "Initiator")] }]
        };
        var form = new FormAggregate { Publication = { AccessMode = FormAccessMode.Authenticated } };
        var v1 = new FormVersionRecord { VersionNumber = 1, DefinitionJson = serializer.Serialize(definition) };
        form.Versions.Add(v1);
        await repo.SaveFormAsync(form);
        users.Email = "required-first@example.com";
        var draft = await app.SaveDraftSubmissionAsync(form.Id, new() { Answers = new() { ["existing"] = "preserved" } });
        await app.TransferDraftSubmissionAsync(form.Id, new() { DraftEntryId = draft.Id, RecipientEmail = "required-second@example.com" });
        var newDefinition = serializer.Deserialize(v1.DefinitionJson);
        var added = Field("addedRequired", "Initiator");
        added.Required = true;
        newDefinition.Sections.Add(new FormSectionDefinition { Fields = [added] });
        var v2 = new FormVersionRecord { VersionNumber = 2, DefinitionJson = serializer.Serialize(newDefinition) };
        form.Versions.Add(v2);
        users.Email = "required-second@example.com";
        var upgraded = await app.UpgradeHandoffDraftAsync(form.Id, draft.Id, v2.Id);
        Check(upgraded.Draft?.Answers["existing"] == "preserved", "New required earlier-stage section upgrades without losing answers");
        await Throws(() => app.SubmitEntryAsync(form.Id, new() { DraftEntryId = draft.Id }), "New earlier-stage required answer cannot be bypassed at submission");
        await app.TransferDraftSubmissionAsync(form.Id, new() { DraftEntryId = draft.Id, TargetStageId = "one", RecipientEmail = "required-first@example.com" });
        users.Email = "required-first@example.com";
        await app.SaveDraftSubmissionAsync(form.Id, new() { DraftEntryId = draft.Id, Answers = new() { ["addedRequired"] = "answered" } });
        await app.TransferDraftSubmissionAsync(form.Id, new() { DraftEntryId = draft.Id, RecipientEmail = "required-second@example.com" });
        users.Email = "required-second@example.com";
        var submitted = await app.SubmitEntryAsync(form.Id, new() { DraftEntryId = draft.Id });
        Check(submitted.Answers["addedRequired"] == "answered" && submitted.Answers["existing"] == "preserved", "Returning to earlier stage completes new required question");
    }

    private static async Task TestApprovalReturnOrderAsync(FormsApplicationService app, FakeRepository repo, MutableUserContext users, IFormDefinitionSerializer serializer)
    {
        var condition = new VisibilityConditionDefinition
        {
            Rules = [new VisibilityRuleDefinition { FieldId = "route", Operator = VisibilityRuleOperator.Equals, Value = "yes" }]
        };
        var definition = new FormDefinition
        {
            Metadata =
            {
                ["approvers"] = JsonSerializer.Serialize(new[] { new { id = "review", label = "Review", approverEmail = "reviewer@example.com", approvalTiming = "BeforeSubmission" } }),
                ["form.settings"] = JsonSerializer.Serialize(new
                {
                    templatedFormEnabled = true,
                    handoffSteps = new object[]
                    {
                        new { id = "first", name = "First" },
                        new { id = "current", name = "Current" },
                        new { id = "future", name = "Future", condition }
                    }
                })
            },
            Sections = [new FormSectionDefinition { Fields = [Field("route", "Any")] }]
        };
        var form = new FormAggregate { Publication = { AccessMode = FormAccessMode.Authenticated } };
        form.Versions.Add(new FormVersionRecord { VersionNumber = 1, DefinitionJson = serializer.Serialize(definition) });
        await repo.SaveFormAsync(form);
        users.Email = "first@example.com";
        var draft = await app.SaveDraftSubmissionAsync(form.Id, new() { StartNew = true, Answers = new() { ["route"] = "no" } });
        await app.TransferDraftSubmissionAsync(form.Id, new() { DraftEntryId = draft.Id, RecipientEmail = "current@example.com" });
        users.Email = "current@example.com";
        var entry = await app.SubmitEntryAsync(form.Id, new() { DraftEntryId = draft.Id });
        Check(entry.Status == EntryStatus.NeedsApproval && entry.Answers["__handoff.stepId"] == "current", "A skipped future handoff allows the current participant to request approval");
        var step = entry.ApprovalSteps.Single();
        users.Email = "reviewer@example.com";
        var request = new RejectDraftApprovalRequest { Reason = "Revise", TargetStageId = "future", RecipientEmail = "future@example.com" };
        await Throws(() => app.RejectDraftApprovalAsync(entry.Id, step.Id, request), "Approval return cannot jump to a future handoff stage");
        var persisted = (await repo.GetEntryAsync(entry.Id))!;
        Check(persisted.Status == EntryStatus.NeedsApproval && persisted.Answers["__handoff.stepId"] == "current" &&
              persisted.ApprovalSteps.Single().Status == ApprovalStepStatus.Pending && persisted.ApprovalAuditTrail.Count == 0,
            "An invalid return leaves the pending approval and draft unchanged");
        request.TargetStageId = "current";
        request.RecipientEmail = "current@example.com";
        var returned = await app.RejectDraftApprovalAsync(entry.Id, step.Id, request);
        Check(returned.Status == EntryStatus.Draft && returned.Answers["__handoff.stepId"] == "current" && returned.SubmittedByEmail == "current@example.com",
            "Approval can return to the current handoff stage");

        var invalidStep = new ApprovalStepRecord { ApproverId = "review", ApproverEmail = users.Email, IsPreSubmission = true };
        var invalidEntry = new EntryRecord
        {
            FormId = form.Id,
            FormVersionId = form.Versions[0].Id,
            Status = EntryStatus.NeedsApproval,
            SubmittedByEmail = "current@example.com",
            ApprovalSteps = [invalidStep]
        };
        await repo.SaveEntryAsync(invalidEntry);
        request.TargetStageId = "first";
        await Throws(() => app.RejectDraftApprovalAsync(invalidEntry.Id, invalidStep.Id, request), "Approval return requires a valid recorded handoff stage");
        Check((await repo.GetEntryAsync(invalidEntry.Id))!.Status == EntryStatus.NeedsApproval,
            "A draft with no recorded stage remains pending");
    }

    private static void TestOrderedStageSelection(IConditionEvaluator evaluator)
    {
        var condition = new VisibilityConditionDefinition
        {
            Rules = [new VisibilityRuleDefinition { FieldId = "route", Operator = VisibilityRuleOperator.Equals, Value = "review" }]
        };
        List<WorkflowStageDefinition> stages =
        [
            new() { Id = "start", Type = WorkflowStageType.Handoff },
            new() { Id = "review", Type = WorkflowStageType.Approver, Condition = condition },
            new() { Id = "finish", Type = WorkflowStageType.Handoff }
        ];
        var answers = new Dictionary<string, string?> { ["route"] = "review" };
        Check(WorkflowStageRouter.FindNext(stages, "start", answers, evaluator) == stages[1], "Next applicable stage can be an approver between handoffs");
        Check(WorkflowStageRouter.FindNext(stages, "review", answers, evaluator) == stages[2], "Next stage after an approver is the following handoff");
        answers["route"] = "skip";
        Check(WorkflowStageRouter.FindNext(stages, "start", answers, evaluator) == stages[2], "Nonmatching approver stage is skipped");
        Check(WorkflowStageRouter.FindNext(stages, "finish", answers, evaluator) is null, "Final stage has no successor");
        Check(stages[1].Condition == condition && stages[1].Type == WorkflowStageType.Approver, "Selecting a stage does not mutate the workflow");
        try
        {
            WorkflowStageRouter.FindNext(stages, "missing", answers, evaluator);
            throw new Exception("A missing current stage was accepted.");
        }
        catch (InvalidOperationException) { }
        stages.Add(new WorkflowStageDefinition { Id = "START" });
        try
        {
            WorkflowStageRouter.FindNext(stages, "start", answers, evaluator);
            throw new Exception("Duplicate stage identifiers were accepted.");
        }
        catch (InvalidOperationException) { }
    }

    private static FormFieldDefinition Field(string id, string editableBy) => new() { Id = id, Label = id, Metadata = { ["field.settings"] = $"{{\"editableBy\":\"{editableBy}\"}}" } };
    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static async Task Throws(Func<Task> action, string message) { try { await action(); } catch (InvalidOperationException) { return; } throw new InvalidOperationException(message); }
    private sealed class MutableUserContext : ICurrentUserContext
    {
        public string Email { get; set; } = "";
        public bool Authenticated { get; set; } = true;
        public UserProfile GetCurrentUser() => new() { UserId = Guid.Parse("e57747ad-83ef-43f1-a0b0-df913e572c77"), IsAuthenticated = Authenticated, Email = Email, DisplayName = Email, Roles = [FormPermissionRole.Submitter] };
    }
}
