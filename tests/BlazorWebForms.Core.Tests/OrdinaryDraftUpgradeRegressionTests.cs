using System.Text.Json;
using BlazorWebForms.Core.Abstractions;
using BlazorWebForms.Core.Models;
using BlazorWebForms.Core.Services;
using Microsoft.Extensions.DependencyInjection;

internal static class OrdinaryDraftUpgradeRegressionTests
{
    public static async Task RunAsync()
    {
        var repo = new FakeRepository { DetachedEntries = true };
        var users = new UserContext();
        var services = new ServiceCollection();
        services.AddBlazorWebFormsCore();
        services.AddSingleton<IFormsRepository>(repo);
        services.AddSingleton<ICurrentUserContext>(users);
        services.AddSingleton<IEmailNotifier, FakeEmailNotifier>();
        services.AddSingleton<IFileStorage, FakeFileStorage>();
        services.AddSingleton<IPdfExporter, FakePdfExporter>();
        services.AddSingleton<IAntiAbuseGuard, FakeAntiAbuseGuard>();
        services.AddSingleton<IOperationalTelemetry, FakeOperationalTelemetry>();
        await using var provider = services.BuildServiceProvider();
        var app = provider.GetRequiredService<FormsApplicationService>();
        var serializer = provider.GetRequiredService<IFormDefinitionSerializer>();
        var form = new FormAggregate { Publication = { AccessMode = FormAccessMode.Authenticated, Slug = $"old-{Guid.NewGuid():N}" } };
        var prefix = form.Id.ToString("N")[^6..];
        var oldId = $"{prefix}-old-abc123";
        var newId = $"{prefix}-new-abc123";
        var oldOption = $"{prefix}-old-choice-def456";
        var newOption = $"{prefix}-new-choice-def456";
        var oldFile = $"{prefix}-file-ghi789";
        var newFile = $"{prefix}-attachment-ghi789";
        var original = new FormDefinition
        {
            Title = "Original",
            Sections = [new FormSectionDefinition { Fields = [
                new FormFieldDefinition { Id = oldId, Kind = FormFieldKind.Select, Options = [new() { Value = oldOption }] },
                new FormFieldDefinition { Id = oldFile, Kind = FormFieldKind.File },
                new FormFieldDefinition { Id = "removed" },
                new FormFieldDefinition { Id = "removedFile", Kind = FormFieldKind.File },
                new FormFieldDefinition { Id = "numeric" },
                new FormFieldDefinition { Id = "information", Kind = FormFieldKind.Custom, CustomKind = "information", Metadata = new() { ["content"] = "Original instructions" } },
                new FormFieldDefinition { Id = "matrix", Kind = FormFieldKind.MatrixSingle,
                    MatrixRows = [new() { Id = "r1" }, new() { Id = "r2" }], MatrixColumns = [new() { Value = "c1" }, new() { Value = "c2" }] },
                new FormFieldDefinition { Id = "repeat", Kind = FormFieldKind.RepeatableList,
                    RepeatableColumns = [new() { Id = "a", Kind = RepeatableColumnKind.Text }, new() { Id = "b", Kind = RepeatableColumnKind.Select, Options = [new() { Value = "yes" }, new() { Value = "no" }] }] }
            ] }]
        };
        var v1 = new FormVersionRecord { VersionNumber = 1, DefinitionJson = serializer.Serialize(original) };
        form.Versions.Add(v1);
        await repo.SaveFormAsync(form);
        var draft = await app.SaveDraftSubmissionAsync(form.Id, new()
        {
            Answers = new() { [oldId] = oldOption, ["removed"] = "archived", ["numeric"] = "12.5", ["matrix"] = "{\"r1\":\"c1\"}", ["repeat"] = "[{\"a\":\"hello\",\"b\":\"yes\"}]" },
            Files = [Upload(oldFile, "active.txt"), Upload("removedFile", "archived.txt")]
        });
        var oldSlug = form.Publication.Slug;
        form.Publication.Slug = $"new-{Guid.NewGuid():N}";
        var other = new FormAggregate { Publication = { AccessMode = FormAccessMode.Authenticated, Slug = oldSlug } };
        other.Versions.Add(new FormVersionRecord { VersionNumber = 1, DefinitionJson = v1.DefinitionJson });
        await repo.SaveFormAsync(other);
        var route = await app.ResolveDraftRouteAsync(draft.Id);
        Check(route?.FormId == form.Id && route.Slug == form.Publication.Slug, "Ordinary route resolves the draft's real current form, not a reused slug");
        Check(await app.ResolveHandoffDraftRouteAsync(draft.Id) is null, "Legacy handoff resolver remains handoff-only");
        users.Email = "other@example.test";
        Check(await app.ResolveDraftRouteAsync(draft.Id) is null && await app.ResolveDraftRouteAsync(Guid.NewGuid()) is null, "Unauthorized and missing draft routes have the same empty result");
        await Reject(() => app.UpgradeDraftAsync(form.Id, draft.Id, v1.Id), "Other user cannot upgrade");
        users.Email = "owner@example.test";
        users.Authenticated = false;
        Check(await app.ResolveDraftRouteAsync(draft.Id) is null, "Anonymous users cannot resolve draft links");
        await Reject(() => app.UpgradeDraftAsync(form.Id, draft.Id, v1.Id), "Anonymous user cannot upgrade");
        users.Authenticated = true;

        var updated = serializer.Deserialize(v1.DefinitionJson);
        updated.Title = "Changed title";
        updated.Description = "Changed description";
        var fields = updated.Sections[0].Fields;
        fields.Single(f => f.Id == oldId).Id = newId;
        fields.Single(f => f.Id == newId).Options[0].Value = newOption;
        fields.Single(f => f.Id == newId).MultiSelect = true;
        fields.Single(f => f.Id == oldFile).Id = newFile;
        fields.Single(f => f.Id == "numeric").Kind = FormFieldKind.Number;
        fields.Single(f => f.Id == "information").Metadata["content"] = "Updated instructions";
        var matrix = fields.Single(f => f.Id == "matrix");
        matrix.MatrixRows.Reverse(); matrix.MatrixColumns.Reverse(); matrix.MatrixRows[0].Label = "Reworded row";
        var repeat = fields.Single(f => f.Id == "repeat");
        repeat.RepeatableColumns.Reverse(); repeat.RepeatableColumns[0].Label = "Reworded column";
        repeat.RepeatableColumns[0].Options.Reverse(); repeat.RepeatableColumns[0].Options[0].Label = "Reworded option";
        fields.RemoveAll(f => f.Id is "removed" or "removedFile");
        fields.Reverse();
        updated.Sections.Insert(0, new FormSectionDefinition { Fields = [new() { Id = "added", Required = true }] });
        var v2 = new FormVersionRecord { VersionNumber = 2, DefinitionJson = serializer.Serialize(updated) };
        form.Versions.Add(v2);
        await Reject(() => app.SaveDraftSubmissionAsync(form.Id, new() { DraftEntryId = draft.Id }), "Ordinary stale draft cannot save without upgrade");
        await Reject(() => app.SubmitEntryAsync(form.Id, new() { DraftEntryId = draft.Id }), "Ordinary stale draft cannot submit without upgrade");
        await Reject(() => app.UpgradeDraftAsync(form.Id, draft.Id, v1.Id), "Stale displayed version cannot be upgraded");
        repo.WriteBarrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool> Upgrade() { try { return (await app.UpgradeDraftAsync(form.Id, draft.Id, v2.Id)).Draft is not null; } catch (InvalidOperationException) { return false; } }
        var race = await Task.WhenAll(Upgrade(), Upgrade());
        repo.WriteBarrier = null;
        Check(race.Count(x => x) == 1, "Concurrent ordinary upgrades have exactly one winner");
        var loaded = (await repo.GetEntryAsync(draft.Id))!;
        Check(loaded.FormVersionId == v2.Id && !loaded.Answers.ContainsKey(oldId) && loaded.Answers[newId] == JsonSerializer.Serialize(new[] { newOption }) && loaded.Answers["numeric"] == "12.5", "Safe conversions, information content edits and identifier renames upgrade without duplicate live values");
        Check(loaded.Revisions.Any(r => r.Answers.TryGetValue(oldId, out var value) && value == oldOption) && loaded.Answers["removed"] == "archived" && loaded.Files.Count == 2 && loaded.Files.Any(f => f.FieldId == newFile), "Original revision, removed answer and all attachments remain recoverable");
        Check(loaded.Answers["matrix"] == "{\"r1\":\"c1\"}" && loaded.Answers["repeat"] == "[{\"a\":\"hello\",\"b\":\"yes\"}]", "Matrix and repeatable label and ordering changes preserve structured answers");
        await Reject(() => app.SaveDraftSubmissionAsync(form.Id, new() { DraftEntryId = draft.Id, Answers = new() { [oldId] = "forged" } }), "Former identifier cannot be injected into live answers");
        await Reject(() => app.SaveDraftSubmissionAsync(form.Id, new() { DraftEntryId = draft.Id, Answers = new() { ["REMOVED"] = "tamper" } }), "Retained removed answer cannot be changed");
        await Reject(() => app.SaveDraftSubmissionAsync(form.Id, new() { DraftEntryId = draft.Id, Files = [Upload("removedFile", "replace.txt")] }), "Retained removed attachment cannot be replaced");
        loaded = await app.SaveDraftSubmissionAsync(form.Id, new() { DraftEntryId = draft.Id, Answers = new() { [newId] = JsonSerializer.Serialize(new[] { newOption }), ["added"] = "ready" } });
        Check(loaded.Answers["removed"] == "archived" && loaded.Files.Count == 2 && !loaded.Answers.ContainsKey(oldId), "Ordinary saves retain archived data without restoring duplicate identifiers");
        repo.WriteBarrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool> Save(string value) { try { await app.SaveDraftSubmissionAsync(form.Id, new() { DraftEntryId = draft.Id, Answers = new() { ["added"] = value } }); return true; } catch (InvalidOperationException) { return false; } }
        var saves = await Task.WhenAll(Save("first edit"), Save("second edit"));
        repo.WriteBarrier = null;
        loaded = (await repo.GetEntryAsync(draft.Id))!;
        Check(saves.Count(x => x) == 1 && loaded.Files.Count == 2 && loaded.Answers["removed"] == "archived", "Concurrent ordinary saves have one winner and preserve archived data");

        var changedMatrix = serializer.Deserialize(v2.DefinitionJson);
        changedMatrix.Sections.SelectMany(s => s.Fields).Single(f => f.Id == "matrix").MatrixRows[0].Id = "other";
        var matrixVersion = new FormVersionRecord { VersionNumber = 3, DefinitionJson = serializer.Serialize(changedMatrix) };
        form.Versions.Add(matrixVersion);
        Check((await app.UpgradeDraftAsync(form.Id, draft.Id, matrixVersion.Id)).Draft is null && (await repo.GetEntryAsync(draft.Id))!.Answers["matrix"] == "{\"r1\":\"c1\"}", "Matrix structural change is rejected without losing the answer");
        var changedRepeat = serializer.Deserialize(v2.DefinitionJson);
        changedRepeat.Sections.SelectMany(s => s.Fields).Single(f => f.Id == "repeat").RepeatableColumns.Single(c => c.Id == "b").Kind = RepeatableColumnKind.Date;
        var repeatVersion = new FormVersionRecord { VersionNumber = 4, DefinitionJson = serializer.Serialize(changedRepeat) };
        form.Versions.Add(repeatVersion);
        Check((await app.UpgradeDraftAsync(form.Id, draft.Id, repeatVersion.Id)).Draft is null && (await repo.GetEntryAsync(draft.Id))!.Answers["repeat"] == "[{\"a\":\"hello\",\"b\":\"yes\"}]", "Repeatable structural change is rejected without losing the answer");
        var invalid = serializer.Deserialize(v2.DefinitionJson);
        invalid.Sections.SelectMany(s => s.Fields).Single(f => f.Id == "numeric").Kind = FormFieldKind.Date;
        var v3 = new FormVersionRecord { VersionNumber = 5, DefinitionJson = serializer.Serialize(invalid) };
        form.Versions.Add(v3);
        var rejected = await app.UpgradeDraftAsync(form.Id, draft.Id, v3.Id);
        var unchanged = (await repo.GetEntryAsync(draft.Id))!;
        Check(rejected.Draft is null && unchanged.FormVersionId == v2.Id && unchanged.Answers["numeric"] == "12.5" && unchanged.Files.Count == 2 && unchanged.Revisions.Count == loaded.Revisions.Count, "Irrecoverable conversion leaves the entire draft unchanged");
        var handoff = serializer.Deserialize(v2.DefinitionJson);
        handoff.Metadata["form.settings"] = "{\"templatedFormEnabled\":true}";
        var v4 = new FormVersionRecord { VersionNumber = 6, DefinitionJson = serializer.Serialize(handoff) };
        form.Versions.Add(v4);
        Check((await app.UpgradeDraftAsync(form.Id, draft.Id, v4.Id)).Draft is null && (await repo.GetEntryAsync(draft.Id))!.FormVersionId == v2.Id, "Ordinary-to-handoff conversion is rejected without mutation");

        var v5 = new FormVersionRecord { VersionNumber = 7, DefinitionJson = v2.DefinitionJson };
        form.Versions.Add(v5);
        loaded = (await repo.GetEntryAsync(draft.Id))!;
        loaded.ApprovalSteps.Add(new ApprovalStepRecord { Status = ApprovalStepStatus.Approved, ApproverId = "signed", IsPreSubmission = true });
        await repo.SaveEntryAsync(loaded);
        var approved = await app.UpgradeDraftAsync(form.Id, draft.Id, v5.Id);
        Check(approved.Draft?.ApprovalSteps.Single().Status == ApprovalStepStatus.Approved, "Compatible upgrade preserves completed approval");
        var changedApproval = serializer.Deserialize(v5.DefinitionJson);
        changedApproval.Sections.SelectMany(s => s.Fields).Single(f => f.Id == "added").Required = false;
        var v6 = new FormVersionRecord { VersionNumber = 8, DefinitionJson = serializer.Serialize(changedApproval) };
        form.Versions.Add(v6);
        Check((await app.UpgradeDraftAsync(form.Id, draft.Id, v6.Id)).Draft is null && (await repo.GetEntryAsync(draft.Id))!.ApprovalSteps.Single().Status == ApprovalStepStatus.Approved, "Changed approved questions are rejected without losing approval");
        var presentationOnly = serializer.Deserialize(v5.DefinitionJson);
        presentationOnly.Sections.SelectMany(s => s.Fields).Single(f => f.Id == newId).AutoComplete = true;
        var approvedMatrix = presentationOnly.Sections.SelectMany(s => s.Fields).Single(f => f.Id == "matrix");
        approvedMatrix.MatrixRows.Reverse(); approvedMatrix.MatrixRows[0].Label = "Another label";
        var approvedRepeat = presentationOnly.Sections.SelectMany(s => s.Fields).Single(f => f.Id == "repeat");
        approvedRepeat.RepeatableColumns.Reverse(); approvedRepeat.RepeatableColumns[0].Label = "Another label";
        var v7 = new FormVersionRecord { VersionNumber = 9, DefinitionJson = serializer.Serialize(presentationOnly) };
        form.Versions.Add(v7);
        Check((await app.UpgradeDraftAsync(form.Id, draft.Id, v7.Id)).Draft?.ApprovalSteps.Single().Status == ApprovalStepStatus.Approved, "Approved draft permits matrix and repeatable presentation-only changes");
        var submitted = await app.SubmitEntryAsync(form.Id, new() { DraftEntryId = draft.Id, Answers = new() { ["added"] = "ready" } });
        Check(submitted.Answers["removed"] == "archived" && submitted.Files.Count == 2 && !submitted.Answers.ContainsKey(oldId), "Ordinary submission retains archived answers and attachments");
        Check(await app.ResolveDraftRouteAsync(draft.Id) is null, "Submitted entries cannot be resolved as drafts");
        Console.WriteLine("Ordinary draft upgrade regression tests passed.");
    }

    private static SubmittedFileInput Upload(string fieldId, string name) => new() { FieldId = fieldId, File = new StoredFile { FileName = name, RelativePath = name, Sha256 = "hash" } };
    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static async Task Reject(Func<Task> action, string message) { try { await action(); } catch (InvalidOperationException) { return; } throw new InvalidOperationException(message); }
    private sealed class UserContext : ICurrentUserContext
    {
        public string Email { get; set; } = "owner@example.test";
        public bool Authenticated { get; set; } = true;
        public UserProfile GetCurrentUser() => new() { UserId = Guid.Parse("e57747ad-83ef-43f1-a0b0-df913e572c77"), IsAuthenticated = Authenticated, Email = Email, DisplayName = Email, Roles = [FormPermissionRole.Submitter] };
    }
}
