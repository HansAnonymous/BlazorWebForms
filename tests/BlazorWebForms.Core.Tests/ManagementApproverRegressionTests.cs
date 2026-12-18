using BlazorWebForms.Core.Abstractions;
using BlazorWebForms.Core.Models;
using BlazorWebForms.Core.Services;
using Microsoft.Extensions.DependencyInjection;

internal static class ManagementApproverRegressionTests
{
    public static async Task RunAsync()
    {
        var services = new ServiceCollection();
        services.AddBlazorWebFormsCore();
        var repository = new FakeRepository { DetachedEntries = true };
        var resolver = new TestResolver();
        services.AddSingleton<IFormsRepository>(repository);
        services.AddSingleton<ICurrentUserContext, FakeCurrentUserContext>();
        services.AddSingleton<IManagementApproverResolver>(resolver);
        services.AddSingleton<IEmailNotifier, FakeEmailNotifier>();
        services.AddSingleton<IFileStorage, FakeFileStorage>();
        services.AddSingleton<IPdfExporter, FakePdfExporter>();
        services.AddSingleton<IAntiAbuseGuard, FakeAntiAbuseGuard>();
        services.AddSingleton<IOperationalTelemetry, FakeOperationalTelemetry>();
        await using var provider = services.BuildServiceProvider();
        var app = provider.GetRequiredService<FormsApplicationService>();
        var serializer = provider.GetRequiredService<IFormDefinitionSerializer>();
        var definition = new FormDefinition
        {
            Metadata = { ["approvers"] = "[{\"id\":\"manager\",\"label\":\"Manager\",\"assignmentKind\":\"Manager\",\"approverEmail\":\"stale@example.com\",\"approvalTiming\":\"BeforeSubmission\"},{\"id\":\"director\",\"label\":\"Director\",\"assignmentKind\":\"Director\",\"approvalTiming\":\"AfterSubmission\"}]" },
            Sections = [new FormSectionDefinition { Id = "s", Fields = [new FormFieldDefinition { Id = "answer", Label = "Answer" }] }]
        };
        var form = new FormAggregate { Publication = { AccessMode = FormAccessMode.Authenticated } };
        form.Versions.Add(new FormVersionRecord { VersionNumber = 1, DefinitionJson = serializer.Serialize(definition) });
        await repository.SaveFormAsync(form);
        var draft = await app.SaveDraftSubmissionAsync(form.Id, new() { Approvers = [new() { Id = "manager", Email = "spoof@example.com" }] });
        Check(draft.ApprovalSteps.Single().ApproverEmail == "manager@example.com", "Draft routes to the trusted manager, not supplied or stale data.");
        Check(resolver.Requests.SequenceEqual(["test@example.com:Manager"]), "Draft resolves only its pre-submission management approval.");
        var pending = await app.SubmitEntryAsync(form.Id, new() { DraftEntryId = draft.Id, Approvers = [new() { Id = "director", Email = "spoof@example.com" }] });
        Check(pending.ApprovalSteps.Single().ApproverEmail == "manager@example.com", "Pre-submission approval is required.");
        Check(resolver.Requests.Contains("test@example.com:Director"), "Submission resolves the director from the current participant.");
        var directorDefinition = serializer.Deserialize(serializer.Serialize(definition));
        directorDefinition.Metadata["approvers"] = "[{\"id\":\"director\",\"label\":\"Director\",\"assignmentKind\":\"Director\",\"approvalTiming\":\"AfterSubmission\"}]";
        directorDefinition.ApprovalWorkflow = new ApprovalWorkflowDefinition { Steps = [new() { ApproverEmailExpression = "{answer}" }] };
        var directorForm = new FormAggregate { Publication = { AccessMode = FormAccessMode.Authenticated } };
        directorForm.Versions.Add(new FormVersionRecord { VersionNumber = 1, DefinitionJson = serializer.Serialize(directorDefinition) });
        await repository.SaveFormAsync(directorForm);
        var directorEntry = await app.SubmitEntryAsync(directorForm.Id, new()
        {
            Answers = new() { ["answer"] = "spoof@example.com" },
            Approvers = [new() { Id = "director", Email = "spoof@example.com" }],
            StepAcceptors = { [0] = [new() { Id = "spoof", Email = "spoof@example.com" }] }
        });
        var directorStep = directorEntry.ApprovalSteps.Single();
        Check(directorStep.ApproverEmail == "director@example.com" && directorStep.AcceptorMode == ApprovalStepAcceptorMode.Single && directorStep.Acceptors.Count == 0,
            "A caller cannot override a directory-resolved director or introduce alternate acceptors.");
        var orderedDefinition = serializer.Deserialize(serializer.Serialize(definition));
        orderedDefinition.Metadata["approvers"] = "[{\"id\":\"director\",\"label\":\"Director\",\"assignmentKind\":\"Director\",\"approvalTiming\":\"AfterSubmission\"},{\"id\":\"manager\",\"label\":\"Manager\",\"assignmentKind\":\"Manager\",\"approvalTiming\":\"BeforeSubmission\"}]";
        orderedDefinition.ApprovalWorkflow = new ApprovalWorkflowDefinition { Steps = [new() { Instructions = "Post instructions" }, new() { Instructions = "Pre instructions" }] };
        var orderedForm = new FormAggregate { Publication = { AccessMode = FormAccessMode.Authenticated } };
        orderedForm.Versions.Add(new FormVersionRecord { VersionNumber = 1, DefinitionJson = serializer.Serialize(orderedDefinition) });
        await repository.SaveFormAsync(orderedForm);
        var orderedDraft = await app.SaveDraftSubmissionAsync(orderedForm.Id, new());
        Check(orderedDraft.ApprovalSteps.Single().Instructions == "Pre instructions", "Deferring a post-submission assignment preserves the following approver's workflow position.");
        resolver.Fail = true;
        await ThrowsAsync(() => app.SubmitEntryAsync(form.Id, new()), "A missing manager must block submission.");
        var unchanged = await repository.GetEntryAsync(draft.Id);
        Check(unchanged?.ApprovalSteps.Single().ApproverEmail == "manager@example.com", "A failed resolution does not overwrite persisted approval state.");
        resolver.Fail = false;
        definition.Metadata["approvers"] = "[{\"id\":\"bad\",\"label\":\"Bad\",\"assignmentKind\":\"Unknown\"}]";
        var badForm = new FormAggregate { Publication = { AccessMode = FormAccessMode.Authenticated } };
        badForm.Versions.Add(new FormVersionRecord { VersionNumber = 1, DefinitionJson = serializer.Serialize(definition) });
        await repository.SaveFormAsync(badForm);
        await ThrowsAsync(() => app.SubmitEntryAsync(badForm.Id, new()), "An unknown assignment kind must not be silently skipped.");
        services.Remove(services.Single(descriptor => descriptor.ServiceType == typeof(IManagementApproverResolver)));
        await using var withoutResolver = services.BuildServiceProvider();
        await ThrowsAsync(() => withoutResolver.GetRequiredService<FormsApplicationService>().SubmitEntryAsync(directorForm.Id, new()),
            "A host without a management resolver must not skip the approval.");
        Console.WriteLine("Management approver regression tests passed.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static async Task ThrowsAsync(Func<Task> action, string message)
    {
        try { await action(); }
        catch (InvalidOperationException) { return; }
        throw new InvalidOperationException(message);
    }

    private sealed class TestResolver : IManagementApproverResolver
    {
        public List<string> Requests { get; } = [];
        public bool Fail { get; set; }
        public Task<ManagementApprover> ResolveAsync(UserProfile participant, string assignmentKind, CancellationToken cancellationToken = default)
        {
            Requests.Add($"{participant.Email}:{assignmentKind}");
            if (Fail) throw new InvalidOperationException("Manager unavailable.");
            return Task.FromResult(new ManagementApprover(assignmentKind, $"{assignmentKind.ToLowerInvariant()}@example.com"));
        }
    }
}
