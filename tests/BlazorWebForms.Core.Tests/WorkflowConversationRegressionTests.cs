using System.Text.Json;
using BlazorWebForms.Core.Abstractions;
using BlazorWebForms.Core.Models;
using BlazorWebForms.Core.Services;
using Microsoft.Extensions.DependencyInjection;

internal static class WorkflowConversationRegressionTests
{
    public static async Task RunAsync()
    {
        var repository = new FakeRepository { DetachedEntries = true };
        var users = new ConversationUserContext();
        var services = new ServiceCollection();
        services.AddBlazorWebFormsCore();
        services.AddSingleton<IFormsRepository>(repository);
        services.AddSingleton<ICurrentUserContext>(users);
        services.AddSingleton<IEmailNotifier, FakeEmailNotifier>();
        services.AddSingleton<IFileStorage, FakeFileStorage>();
        var pdf = new CapturingPdfExporter();
        services.AddSingleton<IPdfExporter>(pdf);
        services.AddSingleton<IAntiAbuseGuard, FakeAntiAbuseGuard>();
        services.AddSingleton<IOperationalTelemetry, FakeOperationalTelemetry>();
        await using var provider = services.BuildServiceProvider();
        var app = provider.GetRequiredService<FormsApplicationService>();
        var serializer = provider.GetRequiredService<IFormDefinitionSerializer>();
        var owner = Guid.NewGuid();
        var definition = new FormDefinition
        {
            Title = "Conversation",
            Metadata =
            {
                ["approvers"] = JsonSerializer.Serialize(new[] { new { id = "review", label = "Review", approverEmail = "review@example.test", approverDisplayName = "Reviewer", approvalTiming = "BeforeSubmission" } }),
                ["form.settings"] = "{\"templatedFormEnabled\":true,\"handoffSteps\":[{\"id\":\"p1\",\"name\":\"P1\"},{\"id\":\"p2\",\"name\":\"P2\",\"conversationEnabled\":true}]}"
            },
            Sections = [new FormSectionDefinition { Fields = [new FormFieldDefinition { Id = "answer", Label = "Answer" }] }]
        };
        var form = new FormAggregate { Name = "Conversation", OwnerUserId = owner, Publication = { AccessMode = FormAccessMode.Authenticated } };
        form.Versions.Add(new FormVersionRecord { VersionNumber = 1, DefinitionJson = serializer.Serialize(definition) });
        await repository.SaveFormAsync(form);

        users.Set("p1@example.test");
        var draft = await app.SaveDraftSubmissionAsync(form.Id, new() { Answers = new() { ["answer"] = "Initial" } });
        await Throws(() => app.PostWorkflowConversationMessageAsync(draft.Id, "Not allowed"), "Disabled p1 must not post.");
        await app.TransferDraftSubmissionAsync(form.Id, new() { DraftEntryId = draft.Id, RecipientEmail = "p2@example.test" });
        users.Set("p2@example.test");
        var submitted = await app.SubmitEntryAsync(form.Id, new() { DraftEntryId = draft.Id, Answers = new() { ["answer"] = "Ready" } });
        Check(submitted.Status == EntryStatus.NeedsApproval, "Draft is awaiting review.");
        await Throws(() => app.PostWorkflowConversationMessageAsync(draft.Id, "Cannot change while awaiting approval"), "P2 cannot post while approval is pending.");
        users.Set("review@example.test");
        await Throws(() => app.RejectDraftApprovalAsync(draft.Id, submitted.ApprovalSteps.Single().Id, new() { Reason = new string('x', 2001), TargetStageId = "p2", RecipientEmail = "p2@example.test" }), "Oversized approval reason is rejected before mutation.");
        await app.RejectDraftApprovalAsync(draft.Id, submitted.ApprovalSteps.Single().Id, new() { Reason = "Please correct the answer.", TargetStageId = "p2", RecipientEmail = "p2@example.test" });
        var persisted = await repository.GetEntryAsync(draft.Id);
        Check(persisted!.ConversationMessages.Single().Body == "Please correct the answer.", "Return message is persisted with the rejected draft.");
        users.Set("p2@example.test");
        Check((await app.GetWorkflowConversationAsync(draft.Id)).Single().Body == "Please correct the answer.", "P2 sees the reviewer message.");
        await app.PostWorkflowConversationMessageAsync(draft.Id, "Corrected.");
        await Throws(() => app.PostWorkflowConversationMessageAsync(draft.Id, new string('x', 4001)), "Oversized messages are rejected.");
        var loaded = await app.GetDraftSubmissionAsync(form.Id, draft.Id);
        Check(loaded!.ConversationMessages.Count == 0 && loaded.ApprovalAuditTrail.All(a => a.Reason is null), "Draft endpoint does not leak messages or reasons.");
        await app.TransferDraftSubmissionAsync(form.Id, new() { DraftEntryId = draft.Id, TargetStageId = "p1", RecipientEmail = "p1@example.test" });
        users.Set("p1@example.test");
        Check((await app.GetWorkflowConversationAsync(draft.Id)).Count == 0, "P1 cannot read P2's thread.");
        Check((await app.GetDraftSubmissionAsync(form.Id, draft.Id))!.ApprovalAuditTrail.All(a => a.Reason is null), "P1 cannot read old reasons in draft audit.");
        var detail = await app.GetEntryDetailAsync(draft.Id);
        Check(detail!.Entry.ConversationMessages.Count == 0 && detail.Entry.ApprovalAuditTrail.All(a => a.Reason is null), "P1 cannot read old reasons in entry details.");
        Check((await app.SearchEntriesAsync(form.Id, null)).All(e => e.ConversationMessages.Count == 0 && e.ApprovalAuditTrail.All(a => a.Reason is null)), "Search does not expose protected messages or reasons.");
        await app.ExportEntryPdfAsync(draft.Id);
        Check(pdf.Entry!.ConversationMessages.Count == 0 && pdf.Entry.ApprovalAuditTrail.All(a => a.Reason is null), "P1's PDF export cannot receive protected messages or reasons.");
        await Throws(() => app.PostWorkflowConversationMessageAsync(draft.Id, "Hidden"), "P1 cannot post to P2's thread.");
        await app.TransferDraftSubmissionAsync(form.Id, new() { DraftEntryId = draft.Id, RecipientEmail = "replacement@example.test" });
        users.Set("replacement@example.test");
        var prior = await app.GetWorkflowConversationAsync(draft.Id);
        Check(prior.Count == 2 && prior[1].Body == "Corrected.", "The new P2 assignee sees prior P2 messages.");
        var submittedAgain = await app.SubmitEntryAsync(form.Id, new() { DraftEntryId = draft.Id, Answers = new() { ["answer"] = "Revised" } });
        users.Set("review@example.test");
        Check((await app.GetWorkflowConversationAsync(draft.Id)).Count == 2, "Current reviewer sees the conversation and reply.");
        users.Set("other@example.test");
        await Throws(() => app.GetWorkflowConversationAsync(draft.Id), "Unrelated user cannot read the conversation.");
        Check(!(await app.SearchEntriesAsync(form.Id, null)).Any(), "Unrelated user cannot list another user's entry.");
        Check(!(await app.QueryEntriesAsync(new EntryQueryOptions { FormId = form.Id })).Any(), "Unrelated user cannot query another user's entry.");
        Check(!(await app.GetDashboardAsync()).RecentEntries.Any(e => e.Id == draft.Id), "Dashboard does not expose another user's entry.");
        var eligibility = await app.GetSubmissionEligibilityAsync(form.Id);
        Check(eligibility.TotalSubmissions == 1 && eligibility.UserSubmissions.Count == 0, "Eligibility returns only the user's own history and aggregate count.");
        var manager = Guid.NewGuid();
        form.Permissions.Add(new FormPermissionGrant { UserId = manager, Role = FormPermissionRole.Manager });
        users.Set("manager@example.test", manager);
        await Throws(() => app.GetWorkflowConversationAsync(draft.Id), "A manager who is not the assigned approver is not implicitly allowed to read the conversation.");
        Check((await app.SearchEntriesAsync(form.Id, null)).Any(e => e.Id == draft.Id), "Manager may list submissions for the shared form.");
        var editor = Guid.NewGuid();
        var viewer = Guid.NewGuid();
        var submissionsViewer = Guid.NewGuid();
        form.Permissions.AddRange([
            new FormPermissionGrant { UserId = editor, Role = FormPermissionRole.Editor },
            new FormPermissionGrant { UserId = viewer, Role = FormPermissionRole.BuilderViewer },
            new FormPermissionGrant { UserId = submissionsViewer, Role = FormPermissionRole.Viewer }
        ]);
        form.DraftDefinition.Metadata["form.settings"] = "{\"accessPassword\":\"secret\",\"maxSubmissions\":3}";
        form.Webhooks.Add(new FormWebhookDefinition { Url = "https://example.test/", Headers = { ["Authorization"] = "secret" } });
        users.Set("viewer@example.test", viewer);
        var viewerState = await app.GetBuilderStateAsync(form.Id);
        Check(!viewerState.CanEdit && !viewerState.CanManage && viewerState.Form.Webhooks.Count == 0 && !viewerState.Form.DraftDefinition.Metadata["form.settings"].Contains("secret"), "Read-only builder redacts management secrets.");
        await Throws(() => app.SaveDraftAsync(new SaveDraftRequest { FormId = form.Id }), "Builder viewer cannot save a draft.");
        Check(!(await app.SearchEntriesAsync(form.Id, null)).Any(), "Builder viewer cannot view submissions.");
        await Throws(() => app.GetResponseFieldsAsync(form.Id), "Builder viewer cannot access response column metadata.");
        users.Set("editor@example.test", editor);
        var editorState = await app.GetBuilderStateAsync(form.Id);
        Check(editorState.CanEdit && !editorState.CanManage, "Editor can edit but cannot manage sharing.");
        editorState.Form.DraftDefinition.Metadata["form.settings"] = "{}";
        await app.SaveDraftAsync(new SaveDraftRequest { FormId = form.Id, Name = "Edited", Definition = editorState.Form.DraftDefinition });
        Check(form.Name == "Edited" && form.Permissions.Any(p => p.UserId == manager) && form.Webhooks.Count == 1 && form.DraftDefinition.Metadata["form.settings"].Contains("secret"), "Editor save preserves sharing, webhooks and form settings.");
        await Throws(() => app.PublishAsync(form.Id), "Editor cannot publish.");
        users.Set("submissions@example.test", submissionsViewer);
        Check((await app.SearchEntriesAsync(form.Id, null)).Any(e => e.Id == draft.Id), "Submissions viewer can list entries.");
        var responseFields = await app.GetResponseFieldsAsync(form.Id);
        Check(responseFields.Select(field => field.Id).SequenceEqual(await app.GetResponseFieldIdsAsync(form.Id)) &&
            responseFields.All(field => field.Label is not null), "Submissions viewers receive only labeled response field identifiers.");
        var submissionsDetail = await app.GetEntryDetailAsync(draft.Id);
        Check(submissionsDetail!.Form.Permissions.Count == 0 && submissionsDetail.Form.Webhooks.Count == 0 && submissionsDetail.Form.Versions.Count == 0, "Submission details do not expose form management data.");
        await Throws(() => app.ReviseEntryAsync(draft.Id, new Dictionary<string, string?>()), "Submissions viewer cannot revise another user's response.");
        await Throws(() => app.GetBuilderStateAsync(form.Id), "Submissions viewer cannot open the editor.");
        users.Set("owner@example.test", owner);
        Check((await app.GetWorkflowConversationAsync(draft.Id)).Count == 2, "Form owner can review the thread.");
        await Throws(() => app.UpsertManagePermissionAsync(form.Id, new FormPermissionGrant { UserId = owner, Role = FormPermissionRole.Editor }), "Creator cannot be demoted through permission updates.");
        var savedForm = await app.SaveDraftAsync(new SaveDraftRequest { FormId = form.Id, Name = form.Name, Slug = form.Publication.Slug, Definition = form.DraftDefinition, Permissions = [new FormPermissionGrant { UserId = owner, Role = FormPermissionRole.Editor }] });
        Check(savedForm.Permissions.Count(p => p.UserId == owner) == 1 && savedForm.Permissions.Single(p => p.UserId == owner).Role == FormPermissionRole.Owner, "Draft saves preserve one creator owner grant.");
        var ownerDetail = await app.GetEntryDetailAsync(draft.Id);
        Check(ownerDetail!.CanReviewConversation && ownerDetail.Entry.ApprovalAuditTrail.Any(a => a.Reason == "Please correct the answer."), "Owner can review legacy approval audit reasons.");
        await app.ExportEntryPdfAsync(draft.Id);
        Check(pdf.Entry!.ConversationMessages.Count == 0 && pdf.Entry.ApprovalAuditTrail.Any(a => a.Reason == "Please correct the answer."), "Owner PDF can receive audit reasons but not raw conversation messages.");
        users.Set("admin@example.test", roles: [FormPermissionRole.Admin]);
        Check((await app.GetWorkflowConversationAsync(draft.Id)).Count == 2, "Administrator can review the thread.");
        users.Set("global-owner@example.test", roles: [FormPermissionRole.Owner]);
        Check((await app.GetWorkflowConversationAsync(draft.Id)).Count == 2, "Global owner can review the thread.");
        var grantedOwner = Guid.NewGuid();
        form.Permissions.Add(new FormPermissionGrant { UserId = grantedOwner, Role = FormPermissionRole.Owner, ScopeType = "Form" });
        users.Set("granted-owner@example.test", grantedOwner);
        Check((await app.GetWorkflowConversationAsync(draft.Id)).Count == 2, "Granted owner can review the thread.");
        Check(submittedAgain.ConversationMessages.Count == 0, "Submission result never exposes the thread.");
        var protectedDefinition = new FormDefinition { Metadata = { ["form.settings"] = "{\"passwordProtected\":true,\"accessPassword\":\"secret\",\"maxSubmissions\":3,\"maxSubmissionsPerUser\":2,\"maxSubmissionsPerUserTimeUnit\":\"Week\",\"allowResubmitOnNewVersion\":true,\"scheduleStartUtc\":\"2020-01-01T00:00:00Z\",\"scheduleEndUtc\":\"2099-01-01T00:00:00Z\"}" } };
        var protectedForm = new FormAggregate { Name = "Protected", Publication = { Slug = "protected", AccessMode = FormAccessMode.Public } };
        protectedForm.Versions.Add(new FormVersionRecord { VersionNumber = 1, DefinitionJson = serializer.Serialize(protectedDefinition) });
        protectedForm.Webhooks.Add(new FormWebhookDefinition { Url = "https://example.test/", Headers = { ["Authorization"] = "secret" } });
        await repository.SaveFormAsync(protectedForm);
        var published = await app.GetPublishedFormAsync("protected");
        Check(published!.RequiresPassword && !published.Definition.Metadata["form.settings"].Contains("secret") && !published.Version.DefinitionJson.Contains("secret") && published.Form.Webhooks.Count == 0, "Published form redacts password and management data.");
        Check(!await app.VerifyPublishedFormPasswordAsync(protectedForm.Id, "wrong") && await app.VerifyPublishedFormPasswordAsync(protectedForm.Id, "secret"), "Published password verification checks the supplied password.");
        await Throws(() => app.SubmitEntryAsync(protectedForm.Id, new SubmitEntryRequest { AccessPassword = "wrong" }), "Submission rejects an incorrect password.");
        await app.SubmitEntryAsync(protectedForm.Id, new SubmitEntryRequest { AccessPassword = "secret" });
        var guard = repository.LastSubmissionGuard;
        Check(guard is not null && guard.FormVersionId == protectedForm.Versions[0].Id && guard.MaxSubmissions == 3 && guard.MaxSubmissionsPerUser == 2 && guard.UserWindowTimeUnit == "Week" && guard.EnforceVersionPolicy && guard.AllowResubmitOnNewVersion && guard.OpenUtc == DateTimeOffset.Parse("2020-01-01T00:00:00Z") && guard.CloseUtc == DateTimeOffset.Parse("2099-01-01T00:00:00Z"), "Submission passes the published restrictions to the atomic repository operation.");

        var newDefinition = new FormDefinition { Title = "Hashed", Metadata = { ["form.settings"] = "{\"passwordProtected\":true,\"accessPassword\":\"new-secret\",\"captchaEnabled\":true}" }, Sections = [new FormSectionDefinition { Fields = [new FormFieldDefinition { Id = "answer", Label = "Answer" }] }] };
        var hashedForm = await app.SaveDraftAsync(new SaveDraftRequest { Name = "Hashed", Slug = "hashed", AccessMode = FormAccessMode.Public, Definition = newDefinition });
        var storedSettings = hashedForm.DraftDefinition.Metadata["form.settings"];
        Check(!storedSettings.Contains("new-secret") && storedSettings.Contains("accessPasswordHash"), "Saving hashes the password instead of storing plaintext.");
        await app.PublishAsync(hashedForm.Id);
        Check(await app.VerifyPublishedFormPasswordAsync(hashedForm.Id, "new-secret") && !await app.VerifyPublishedFormPasswordAsync(hashedForm.Id, "wrong"), "Published hashed passwords verify correctly.");
        var hashedPublished = await app.GetPublishedFormAsync("hashed");
        Check(!hashedPublished!.Version.DefinitionJson.Contains("accessPasswordHash"), "Published definitions do not expose password verifiers.");
        await Throws(() => app.SubmitEntryAsync(hashedForm.Id, new SubmitEntryRequest { AccessPassword = "new-secret", Honeypot = "filled" }), "Server rejects a filled honeypot.");
        await app.SubmitEntryAsync(hashedForm.Id, new SubmitEntryRequest { AccessPassword = "new-secret" });
        await app.SaveDraftAsync(new SaveDraftRequest { FormId = hashedForm.Id, Name = "Hashed", Slug = "hashed", AccessMode = FormAccessMode.Public, Definition = hashedForm.DraftDefinition });
        await app.PublishAsync(hashedForm.Id);
        Check(await app.VerifyPublishedFormPasswordAsync(hashedForm.Id, "new-secret"), "Saving unrelated settings preserves the password verifier.");
        var replacement = System.Text.Json.Nodes.JsonNode.Parse(hashedForm.DraftDefinition.Metadata["form.settings"])!.AsObject();
        replacement["accessPassword"] = "replacement-secret";
        hashedForm.DraftDefinition.Metadata["form.settings"] = replacement.ToJsonString();
        await app.SaveDraftAsync(new SaveDraftRequest { FormId = hashedForm.Id, Name = "Hashed", Slug = "hashed", AccessMode = FormAccessMode.Public, Definition = hashedForm.DraftDefinition });
        await app.PublishAsync(hashedForm.Id);
        Check(await app.VerifyPublishedFormPasswordAsync(hashedForm.Id, "replacement-secret") && !await app.VerifyPublishedFormPasswordAsync(hashedForm.Id, "new-secret"), "Changing the password replaces the previous verifier.");
        var unprotected = System.Text.Json.Nodes.JsonNode.Parse(hashedForm.DraftDefinition.Metadata["form.settings"])!.AsObject();
        unprotected["passwordProtected"] = false;
        hashedForm.DraftDefinition.Metadata["form.settings"] = unprotected.ToJsonString();
        await app.SaveDraftAsync(new SaveDraftRequest { FormId = hashedForm.Id, Name = "Hashed", Slug = "hashed", AccessMode = FormAccessMode.Public, Definition = hashedForm.DraftDefinition });
        Check(!hashedForm.DraftDefinition.Metadata["form.settings"].Contains("accessPasswordHash"), "Disabling password protection removes its verifier from the draft.");
        await app.PublishAsync(hashedForm.Id);
        Check(!(await app.GetPublishedFormAsync("hashed"))!.RequiresPassword, "Disabling protection takes effect when the new version is published.");
        hashedForm.Publication.RequireCaptcha = true;
        await Throws(() => app.SubmitEntryAsync(hashedForm.Id, new SubmitEntryRequest { CaptchaToken = "unverified" }), "A missing CAPTCHA provider must not accept submissions.");
        var invalidDefinition = new FormDefinition
        {
            Metadata = { ["form.settings"] = "{\"templatedFormEnabled\":true,\"handoffSteps\":[{\"id\":\"p1\",\"name\":\"P1\"},{\"id\":\"p2\",\"name\":\"P2\",\"conversationEnabled\":\"true\"}]}" }
        };
        var invalidForm = new FormAggregate { Publication = { AccessMode = FormAccessMode.Authenticated } };
        invalidForm.Versions.Add(new FormVersionRecord { VersionNumber = 1, DefinitionJson = serializer.Serialize(invalidDefinition) });
        await repository.SaveFormAsync(invalidForm);
        users.Set("p1@example.test");
        await Throws(() => app.SaveDraftSubmissionAsync(invalidForm.Id, new()), "Invalid stage visibility setting must be rejected.");
        Console.WriteLine("Workflow conversation regressions passed.");
    }

    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static async Task Throws(Func<Task> action, string message) { try { await action(); } catch (InvalidOperationException) { return; } throw new InvalidOperationException(message); }

    private sealed class CapturingPdfExporter : IPdfExporter
    {
        public EntryRecord? Entry { get; private set; }
        public Task<byte[]> ExportEntryAsync(FormAggregate form, EntryRecord entry, CancellationToken cancellationToken = default)
        {
            Entry = entry;
            return Task.FromResult(Array.Empty<byte>());
        }
    }

    private sealed class ConversationUserContext : ICurrentUserContext
    {
        private UserProfile user = new();
        public UserProfile GetCurrentUser() => user;
        public void Set(string email, Guid? id = null, List<FormPermissionRole>? roles = null) => user = new UserProfile
        {
            UserId = id ?? Guid.NewGuid(), IsAuthenticated = true, Email = email, DisplayName = email,
            Roles = roles ?? [FormPermissionRole.Submitter]
        };
    }
}
