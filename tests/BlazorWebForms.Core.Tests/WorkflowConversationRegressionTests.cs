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
        var manager = Guid.NewGuid();
        form.Permissions.Add(new FormPermissionGrant { UserId = manager, Role = FormPermissionRole.Manager });
        users.Set("manager@example.test", manager);
        await Throws(() => app.GetWorkflowConversationAsync(draft.Id), "A manager who is not the assigned approver is not implicitly allowed to read the conversation.");
        users.Set("owner@example.test", owner);
        Check((await app.GetWorkflowConversationAsync(draft.Id)).Count == 2, "Form owner can review the thread.");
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
