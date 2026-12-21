using BlazorWebForms.Core.Abstractions;
using BlazorWebForms.Core.Models;
using BlazorWebForms.Core.Services;
using BlazorWebForms.Infrastructure.SqlServer;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

RunOptionsValidationGuards();

if (args.Contains("--email-settings"))
{
    await EmailSettingsRegressionTests.RunAsync();
    return;
}

if (args.Contains("--startup-legacy"))
{
    await TestLegacyStartupAsync();
    await TestUnavailableDatabaseAsync();
    return;
}

if (args.Contains("--stage-migration"))
{
    await TestApprovalStageMigrationAsync();
    return;
}

if (args.Contains("--workflow-event"))
{
    await TestWorkflowEventPersistenceAsync();
    return;
}

if (args.Contains("--conversation-concurrency"))
{
    await TestConversationConcurrencyAsync();
    return;
}

if (args.Contains("--submission-restrictions"))
{
    await SubmissionRestrictionsRegressionTests.RunAsync();
    return;
}

if (args.Contains("--entry-paging"))
{
    await EntryPagingRegressionTests.RunAsync();
    return;
}

if (args.Contains("--upload-streaming"))
{
    await UploadStreamingRegressionTests.RunAsync();
    return;
}

if (args.Contains("--attachment-retention"))
{
    await AttachmentRetentionRegressionTests.RunAsync();
    return;
}

if (args.Contains("--unpublished-upload"))
{
    await UnpublishedUploadRegressionTests.RunAsync();
    return;
}

var services = new ServiceCollection();
services.AddBlazorWebFormsCore();
services.AddBlazorWebFormsSqlServer(options =>
{
    options.StorageRoot = Path.Combine(AppContext.BaseDirectory, "test-uploads");
    options.SchemaName = "forms";
    options.ConnectionString = $"Server=(localdb)\\MSSQLLocalDB;Database=BlazorWebFormsTests_{Guid.NewGuid():N};Trusted_Connection=True;MultipleActiveResultSets=True;";
    options.EnableOutboundEmail = true;
    options.EmailFromAddress = "noreply-tests@example.com";
    options.EnableGraphIntegration = true;
    options.GraphSender = "sender-tests@example.com";
    options.GraphAccessToken = "test-token";
    options.EmailProviderStrategy = "DryRun";
});

await using var provider = services.BuildServiceProvider();

var repository = provider.GetRequiredService<IFormsRepository>();
var schema = provider.GetRequiredService<SqlServerSchemaDescriptor>();
var storage = provider.GetRequiredService<IFileStorage>();
var forms = provider.GetRequiredService<FormsApplicationService>();
var telemetry = provider.GetRequiredService<IOperationalTelemetry>() as InMemoryOperationalTelemetry;

Assert(await provider.GetRequiredService<BlazorWebFormsDbContext>().Database.EnsureCreatedAsync(), "Test database was newly provisioned.");
await repository.SeedAsync();

var dashboard = await forms.GetDashboardAsync();
Assert(dashboard.Forms.Count > 0, "Seed creates demo form.");
Assert(dashboard.RecentEntries.Count > 0, "Seed creates demo entry.");

if (args.Contains("--handoff-concurrency"))
{
    try
    {
    var source = dashboard.Forms.First(f => f.Versions.Count > 0);
    var entry = new EntryRecord
    {
        FormId = source.Id, FormVersionId = source.Versions[0].Id, Status = EntryStatus.Draft,
        SubmittedByEmail = "first@example.com", Answers = new() { ["__handoff.stepId"] = "first" },
        ApprovalSteps = [new ApprovalStepRecord { Order = 1, ApproverId = "reviewer", WorkflowStageId = "review-stage", ApproverEmail = "reviewer@example.com", IsPreSubmission = true }]
    };
    await repository.SaveEntryAsync(entry);
    Assert(entry.ConcurrencyToken?.Length == 8, "SQL insertion returns rowversion token.");
    await using var scope1 = provider.CreateAsyncScope();
    await using var scope2 = provider.CreateAsyncScope();
    var repo1 = scope1.ServiceProvider.GetRequiredService<IFormsRepository>();
    var repo2 = scope2.ServiceProvider.GetRequiredService<IFormsRepository>();
    var first = (await repo1.GetEntryAsync(entry.Id))!;
    var stale = (await repo2.GetEntryAsync(entry.Id))!;
    var firstToken = first.ConcurrencyToken!.ToArray();
    var staleToken = stale.ConcurrencyToken!.ToArray();
    Assert(first.ApprovalSteps.Single().WorkflowStageId == "review-stage" && first.ApprovalSteps.Single().Status == ApprovalStepStatus.Pending, "SQL reload preserves the approval stage and pending state.");
    var message = new WorkflowConversationMessage
    {
        Id = Guid.NewGuid(), StageId = "review-stage", AuthorEmail = "reviewer@example.com",
        AuthorName = "Reviewer", Body = "Please clarify.", CreatedUtc = DateTimeOffset.UtcNow
    };
    first.ConversationMessages.Add(message);
    stale.ConversationMessages.Add(new WorkflowConversationMessage
    {
        Id = Guid.NewGuid(), StageId = "review-stage", AuthorEmail = "stale@example.com",
        AuthorName = "Stale", Body = "Must not persist", CreatedUtc = DateTimeOffset.UtcNow
    });
    first.SubmittedByEmail = "second@example.com";
    first.Answers["__handoff.stepId"] = "second";
    first.ApprovalSteps.Single().Status = ApprovalStepStatus.Approved;
    first.ApprovalSteps.Single().Signature = "signed";
    first.ApprovalSteps.Single().WorkflowStageId = "review-stage-updated";
    await repo1.SaveDraftEntryIfUnchangedAsync(first, firstToken);
    Assert(!first.ConcurrencyToken!.SequenceEqual(firstToken), "SQL successful CAS refreshes token.");
    stale.Answers["spoof"] = "stale";
    stale.ApprovalSteps.Single().WorkflowStageId = "stale-stage";
    stale.ApprovalSteps.Single().Status = ApprovalStepStatus.Rejected;
    await AssertThrowsAsync(() => repo2.SaveDraftEntryIfUnchangedAsync(stale, staleToken), "SQL rejects stale writer.");
    var persisted = (await repository.GetEntryAsync(entry.Id))!;
    Assert(persisted.SubmittedByEmail == "second@example.com" && persisted.Answers["__handoff.stepId"] == "second" && !persisted.Answers.ContainsKey("spoof") &&
           persisted.ApprovalSteps.Single().WorkflowStageId == "review-stage-updated" && persisted.ApprovalSteps.Single().Status == ApprovalStepStatus.Approved && persisted.ApprovalSteps.Single().Signature == "signed",
        "Stale SQL write leaves draft position and approval state unchanged.");
    var savedMessage = persisted.ConversationMessages.Single();
    Assert(savedMessage.Id == message.Id && savedMessage.StageId == message.StageId && savedMessage.AuthorEmail == message.AuthorEmail &&
           savedMessage.AuthorName == message.AuthorName && savedMessage.Body == message.Body && savedMessage.CreatedUtc == message.CreatedUtc,
        "SQL preserves conversation message fields and rejects the stale append atomically.");
    var reloadedDraft = (await repository.GetDraftEntryAsync(source.Id, "second@example.com"))!;
    Assert(reloadedDraft.ConversationMessages.Single().Id == message.Id, "Draft lookup returns conversation messages after reassignment.");
    var listed = await repository.QueryEntriesAsync(new EntryQueryOptions { FormId = source.Id });
    Assert(listed.Single(e => e.Id == entry.Id).ConversationMessages.Count == 0, "Generic entry query does not load conversation messages.");
    persisted.ConversationMessages.Clear();
    await repo1.SaveDraftEntryIfUnchangedAsync(persisted, persisted.ConcurrencyToken!);
    persisted = (await repository.GetEntryAsync(entry.Id))!;
    Assert(persisted.ConversationMessages.Single().Id == message.Id, "Saving an entry without loaded messages does not delete conversation history.");
    persisted.Status = EntryStatus.Submitted;
    await repo1.SaveDraftEntryIfUnchangedAsync(persisted, persisted.ConcurrencyToken!);
    await AssertThrowsAsync(() => repo2.SaveDraftEntryIfUnchangedAsync(stale, staleToken), "SQL does not recreate or overwrite finalized draft.");
    var simultaneous = new EntryRecord { FormId = source.Id, FormVersionId = source.Versions[0].Id, Status = EntryStatus.Draft, SubmittedByEmail = "first@example.com" };
    await repository.SaveEntryAsync(simultaneous);
    var writer1 = (await repo1.GetEntryAsync(simultaneous.Id))!;
    var writer2 = (await repo2.GetEntryAsync(simultaneous.Id))!;
    writer1.SubmittedByEmail = "second@example.com";
    writer2.Answers["stale"] = "save";
    var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    async Task<bool> Compete(IFormsRepository repo, EntryRecord candidate)
    {
        await gate.Task;
        try { await repo.SaveDraftEntryIfUnchangedAsync(candidate, candidate.ConcurrencyToken!); return true; }
        catch (InvalidOperationException) { return false; }
    }
    var race1 = Compete(repo1, writer1);
    var race2 = Compete(repo2, writer2);
    gate.SetResult();
    var results = await Task.WhenAll(race1, race2);
    Assert(results.Count(x => x) == 1, "Concurrent SQL writes have exactly one winner.");
    var winner = (await repository.GetEntryAsync(simultaneous.Id))!;
    Assert(results[0] ? winner.SubmittedByEmail == "second@example.com" && !winner.Answers.ContainsKey("stale") : winner.SubmittedByEmail == "first@example.com" && winner.Answers["stale"] == "save", "SQL losing write leaves no partial changes.");
    Console.WriteLine("SQL handoff concurrency tests passed.");
    }
    finally
    {
        await provider.GetRequiredService<BlazorWebFormsDbContext>().Database.EnsureDeletedAsync();
    }
    return;
}

var script = schema.GetCreateScript();
Assert(script.Contains("[forms].[Forms]"), "Schema descriptor includes forms table.");
Assert(script.Contains("[forms].[ApprovalSteps]"), "Schema descriptor includes approval steps table.");
Assert(script.Contains("[RejectionReason] NVARCHAR(2000) NULL"), "Schema descriptor includes approval rejection reason column.");
Assert(script.Contains("[forms].[FormInvitations]"), "Schema descriptor includes form invitations table.");
Assert(script.Contains("[ScopeType] NVARCHAR(32) NOT NULL"), "Schema descriptor includes permission scope metadata.");
Assert(script.Contains("IX_FormPermissions_FormId_ScopeType_ScopeValue"), "Schema descriptor includes permission scope index.");
Assert(script.Contains("IX_Entries_FormId_Status_SubmittedByEmail_SubmittedUtc"), "Schema descriptor includes draft lookup index.");
Assert(script.Contains("[Sha256] NVARCHAR(64) NOT NULL"), "Schema descriptor includes file hash metadata column.");
Assert(script.Contains("[RevisionNumber] INT NOT NULL"), "Schema descriptor includes file revision metadata column.");

var stored = await storage.SaveAsync(new()
{
    FileName = "demo.txt",
    ContentType = "text/plain",
    Content = "demo"u8.ToArray()
});
Assert(stored.Sha256 == Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("demo"u8.ToArray())).ToLowerInvariant(), "File storage hash metadata is consistent with payload.");

Assert(File.Exists(Path.Combine(AppContext.BaseDirectory, "test-uploads", stored.RelativePath)), "File storage writes file to disk.");
await using (var opened = await storage.OpenReadAsync(stored.RelativePath))
using (var openedReader = new StreamReader(opened))
{
    var openedText = await openedReader.ReadToEndAsync();
    Assert(openedText == "demo", "File storage can open and read stored file by relative path.");
}

await AssertThrowsAsync(
    () => storage.OpenReadAsync("..\\..\\secret.txt"),
    "Path traversal read request is rejected.");

await storage.DeleteAsync(stored.RelativePath);
await AssertThrowsAsync(
    () => storage.OpenReadAsync(stored.RelativePath),
    "Deleted file is no longer readable from storage.");

var restrictedStored = await storage.SaveAsync(new FileUploadRequest
{
    FileName = "receipt.pdf",
    ContentType = "application/pdf",
    Content = "pdf"u8.ToArray(),
    AllowedExtensions = [".pdf"],
    AllowedMimeTypes = ["application/pdf"],
    MaxAllowedBytes = 10
});
Assert(restrictedStored.FileName == "receipt.pdf", "Allowed constrained upload is stored.");

await AssertThrowsAsync(
    () => storage.SaveAsync(new FileUploadRequest
    {
        FileName = "payload.exe",
        ContentType = "application/octet-stream",
        Content = "bad"u8.ToArray(),
        AllowedExtensions = [".pdf"]
    }),
    "Rejected extension raises validation error.");

await AssertThrowsAsync(
    () => storage.SaveAsync(new FileUploadRequest
    {
        FileName = "receipt.pdf",
        ContentType = "application/json",
        Content = "bad"u8.ToArray(),
        AllowedMimeTypes = ["application/pdf"]
    }),
    "Rejected MIME type raises validation error.");

await AssertThrowsAsync(
    () => storage.SaveAsync(new FileUploadRequest
    {
        FileName = "too-big.txt",
        ContentType = "text/plain",
        Content = new byte[32],
        MaxAllowedBytes = 8
    }),
    "Rejected size raises validation error.");

var searchResults = await forms.SearchEntriesAsync(null, "Phoenix");
Assert(searchResults.Count > 0, "Search finds indexed values.");

var newForm = await forms.SaveDraftAsync(new SaveDraftRequest
{
    Name = "Infra SQL test form",
    Description = "Checks SQL persistence behavior.",
    Slug = $"infra-sql-{Guid.NewGuid():N}",
    AccessMode = FormAccessMode.Public,
    Definition = CreateSqlTestDefinition()
});

var version1 = await forms.PublishAsync(newForm.Id);
Assert(version1.VersionNumber == 1, "Publish creates immutable version 1.");

var submitted = await forms.SubmitEntryAsync(newForm.Id, new()
{
    Answers = new Dictionary<string, string?>
    {
        ["employeeName"] = "Jamie",
        ["destination"] = "Austin",
        ["receipt"] = "receipt.pdf"
    },
    Approvers =
    [
        new ApproverInput
        {
            Name = "Manager",
            Email = "manager@example.com"
        }
    ],
    Files =
    [
        new SubmittedFileInput
        {
            FieldId = "receipt",
            File = new StoredFile
            {
                FileName = "receipt.pdf",
                ContentType = "application/pdf",
                Length = 1234,
                RelativePath = "20260521/receipt.pdf",
                Sha256 = new string('a', 64)
            }
        },
        new SubmittedFileInput
        {
            FieldId = "receipt",
            File = new StoredFile
            {
                FileName = "invoice.pdf",
                ContentType = "application/pdf",
                Length = 777,
                RelativePath = "20260521/invoice.pdf",
                Sha256 = new string('b', 64)
            }
        }
    ]
});

Assert(submitted.Revisions.Count == 1, "Submit creates initial revision.");

var submittedDetail = await forms.GetEntryDetailAsync(submitted.Id);
Assert(submittedDetail is not null, "Can load submitted entry detail.");
Assert(submittedDetail!.Entry.Files.Count == 2, "Entry file metadata supports multi-file persistence for same field.");
Assert(submittedDetail.Entry.Files.Any(file => file.FileName == "receipt.pdf"), "Stored file name is preserved.");
Assert(submittedDetail.Entry.Files.All(file => file.Sha256.Length == 64), "Stored file hash metadata is persisted.");
Assert(submittedDetail.Entry.Files.All(file => file.UploadedByUserId != Guid.Empty), "Stored file uploader user id metadata is persisted.");
Assert(submittedDetail.Entry.Files.All(file => !string.IsNullOrWhiteSpace(file.UploadedByEmail)), "Stored file uploader email metadata is persisted.");
Assert(submittedDetail.Entry.Files.All(file => file.RevisionNumber == 1), "Stored file revision linkage metadata is persisted.");
Assert(submittedDetail.Entry.ApprovalAuditTrail.Any(a => a.Action == ApprovalAuditAction.GraphApproverAssigned && !string.IsNullOrWhiteSpace(a.CorrelationId)), "Graph correlation id is persisted for assignment audit events.");
Assert(string.IsNullOrWhiteSpace(submittedDetail.HistoricalRenderWarning), "Historical render warning is empty for valid version.");

var revised = await forms.ReviseEntryAsync(submitted.Id, new Dictionary<string, string?>
{
    ["employeeName"] = "Jamie",
    ["destination"] = "Seattle",
    ["receipt"] = "receipt.pdf"
});
Assert(revised.Revisions.Count == 2, "Edit appends revision instead of overwrite.");

var remindersSent = await forms.SendApprovalRemindersAsync(newForm.Id);
Assert(remindersSent >= 1, "Approval reminder flow sends notifications for pending steps.");

var reminderDetail = await forms.GetEntryDetailAsync(submitted.Id);
Assert(reminderDetail is not null, "Can reload entry detail after reminder dispatch.");
Assert(reminderDetail!.Entry.ApprovalAuditTrail.Any(a => a.Action == ApprovalAuditAction.GraphApproverReminder), "Reminder audit events are persisted for SQL integration.");

var approved = await forms.ApproveStepAsync(submitted.Id, revised.ApprovalSteps[0].Id, "Manager Sign");
Assert(approved.Status == EntryStatus.Approved, "Approval progression updates status.");

var version2Definition = CreateSqlTestDefinition();
version2Definition.Sections[0].Title = "Changed title after submission";
await forms.SaveDraftAsync(new SaveDraftRequest
{
    FormId = newForm.Id,
    Name = newForm.Name,
    Description = newForm.Description,
    Slug = newForm.Publication.Slug,
    AccessMode = newForm.Publication.AccessMode,
    Definition = version2Definition
});
var version2 = await forms.PublishAsync(newForm.Id);
Assert(version2.VersionNumber == 2, "Publish increments version numbers.");

var historicalDetail = await forms.GetEntryDetailAsync(submitted.Id);
Assert(historicalDetail is not null, "Can reload historical entry detail.");
Assert(historicalDetail!.Definition.Sections[0].Title != "Changed title after submission", "Historical render uses submitted form version.");

var staleStored = await forms.StoreFileAsync(new FileUploadRequest
{
    FileName = "stale.txt",
    ContentType = "text/plain",
    Content = "stale-draft"u8.ToArray()
});
var staleDraft = await forms.SaveDraftSubmissionAsync(newForm.Id, new SaveDraftSubmissionRequest
{
    Answers = new Dictionary<string, string?>
    {
        ["employeeName"] = "Jamie",
        ["destination"] = "Old"
    },
    Files =
    [
        new SubmittedFileInput
        {
            FieldId = "receipt",
            File = staleStored
        }
    ]
});
staleDraft.SubmittedUtc = DateTimeOffset.UtcNow.Subtract(TimeSpan.FromDays(10));
await repository.SaveEntryAsync(staleDraft);

var cleanup = await forms.CleanupStaleDraftFilesAsync(TimeSpan.FromDays(7));
Assert(cleanup.DeletedDraftEntries >= 1, "Cleanup removes stale draft entries in SQL repository.");
Assert(cleanup.DeletedFiles == 0, "Cleanup does not claim to delete uncoordinated files.");
Assert(File.Exists(Path.Combine(AppContext.BaseDirectory, "test-uploads", staleStored.RelativePath)), "Cleanup retains draft file bytes that may still be in use.");

var exported = await forms.ExportEntryPdfAsync(submitted.Id);
Assert(exported.ContentType == "application/pdf", "PDF export returns PDF content type in SQL flow.");
Assert(exported.Content.Length > 0, "PDF export returns bytes in SQL flow.");
var exportedText = System.Text.Encoding.UTF8.GetString(exported.Content);
Assert(exportedText.Contains("APPROVAL STEPS", StringComparison.Ordinal), "PDF export includes approval steps section.");
Assert(exportedText.Contains("FILES", StringComparison.Ordinal), "PDF export includes files section.");
Assert(exportedText.Contains($"Form version id: {submitted.FormVersionId}", StringComparison.Ordinal), "PDF export uses submitted form version context.");
Assert(exportedText.Contains("invoice.pdf", StringComparison.Ordinal), "PDF export includes additional multi-file metadata.");

Assert(telemetry is not null, "Operational telemetry service is registered.");
var metrics = telemetry!.Snapshot();
Assert(metrics.TryGetValue("upload:forms-service:success", out var uploadCount) && uploadCount > 0, "Telemetry tracks upload success counts.");
Assert(metrics.TryGetValue("pdf:forms-service:success", out var pdfCount) && pdfCount > 0, "Telemetry tracks PDF success counts.");
Assert(metrics.TryGetValue("email:email:success", out var emailCount) && emailCount > 0, "Telemetry tracks email delivery success counts.");

var queryByStatus = await forms.QueryEntriesAsync(new EntryQueryOptions
{
    FormId = newForm.Id,
    Status = EntryStatus.Approved
});
Assert(queryByStatus.Any(e => e.Id == submitted.Id), "Entry query filters by form and status.");

var queryByIndex = await forms.QueryEntriesAsync(new EntryQueryOptions
{
    IndexedFieldId = "destination",
    IndexedFieldValue = "Seattle"
});
Assert(queryByIndex.Any(e => e.Id == submitted.Id), "Entry query filters by indexed field key/value.");

var pagedQuery = await forms.QueryEntriesAsync(new EntryQueryOptions
{
    FormId = newForm.Id,
    Limit = 1
});
Assert(pagedQuery.Count == 1, "Entry query applies limit for admin pagination scenarios.");

var parallelSubmissionTasks = Enumerable.Range(0, 5)
    .Select(async i =>
    {
        await using var scope = provider.CreateAsyncScope();
        var scopedForms = scope.ServiceProvider.GetRequiredService<FormsApplicationService>();
        return await scopedForms.SubmitEntryAsync(newForm.Id, new SubmitEntryRequest
        {
            Answers = new Dictionary<string, string?>
            {
                ["employeeName"] = $"Parallel-{i}",
                ["destination"] = "Portland"
            }
        });
    })
    .ToList();

await Task.WhenAll(parallelSubmissionTasks);

var parallelResults = parallelSubmissionTasks.Select(t => t.Result).ToList();
Assert(parallelResults.Select(e => e.Id).Distinct().Count() == 5, "Parallel submissions persist distinct entries.");

var parallelEntries = await forms.QueryEntriesAsync(new EntryQueryOptions
{
    FormId = newForm.Id,
    Search = "Parallel-"
});
Assert(parallelEntries.Count >= 5, "Parallel submission entries are queryable.");

var perfForm = await forms.SaveDraftAsync(new SaveDraftRequest
{
    Name = "Perf form",
    Description = "Performance paging checks.",
    Slug = $"perf-{Guid.NewGuid():N}",
    AccessMode = FormAccessMode.Public,
    Definition = CreateSqlTestDefinition()
});
await forms.PublishAsync(perfForm.Id);

for (var i = 0; i < 120; i++)
{
    await forms.SubmitEntryAsync(perfForm.Id, new SubmitEntryRequest
    {
        Answers = new Dictionary<string, string?>
        {
            ["employeeName"] = $"Perf-{i}",
            ["destination"] = "Scale"
        }
    });
}

var perfWatch = System.Diagnostics.Stopwatch.StartNew();
var perfPage = await forms.QueryEntriesAsync(new EntryQueryOptions
{
    FormId = perfForm.Id,
    Limit = 50,
    Offset = 50
});
perfWatch.Stop();
Assert(perfPage.Count == 50, "Performance paging query returns bounded page size.");
Assert(perfWatch.ElapsedMilliseconds < 5000, "Performance paging query remains within regression threshold.");

// invitation flow smoke
var invitationToRevoke = await forms.CreateInvitationAsync(new CreateInvitationRequest
{
    FormId = newForm.Id,
    Email = "invitee-sql@example.com",
    Role = FormPermissionRole.Viewer,
    ScopeType = "Form",
    ValidFor = TimeSpan.FromDays(2)
});
Assert(invitationToRevoke.Status == InvitationStatus.Pending, "Invitation persisted in SQL starts pending.");

var storedInvitation = await repository.GetInvitationByTokenAsync(invitationToRevoke.Token);
Assert(storedInvitation is not null, "Invitation is queryable by token from SQL repository.");

var revokedInvitation = await forms.RevokeInvitationAsync(invitationToRevoke.Id);
Assert(revokedInvitation.Status == InvitationStatus.Revoked, "Invitation revoke flow updates SQL status.");

var invitationToAccept = await forms.CreateInvitationAsync(new CreateInvitationRequest
{
    FormId = newForm.Id,
    Email = "invitee-accept-sql@example.com",
    Role = FormPermissionRole.Viewer,
    ScopeType = "Form",
    ValidFor = TimeSpan.FromDays(2)
});
Assert(invitationToAccept.Status == InvitationStatus.Pending, "Second invitation is pending before accept.");

var acceptedInvitation = await forms.AcceptInvitationAsync(invitationToAccept.Token);
Assert(acceptedInvitation.Status == InvitationStatus.Accepted, "Invitation accept flow updates SQL status.");

var acceptedFromRepository = await repository.GetInvitationByTokenAsync(invitationToAccept.Token);
Assert(acceptedFromRepository?.Status == InvitationStatus.Accepted, "Accepted invitation status persists in SQL repository.");

Console.WriteLine("Infrastructure tests passed.");

static FormDefinition CreateSqlTestDefinition()
{
    var definition = DemoFormFactory.CreateDefaultDefinition();
    definition.Sections[0].Fields =
    [
        new FormFieldDefinition { Id = "employeeName", Label = "Employee name", Searchable = true },
        new FormFieldDefinition { Id = "destination", Label = "Destination", Searchable = true },
        new FormFieldDefinition { Id = "receipt", Label = "Receipt", Kind = FormFieldKind.File, MaxFileCount = 2 }
    ];
    return definition;
}

static void Assert(bool condition, string message)
{
    if (!condition)
    {
        throw new InvalidOperationException(message);
    }
}

static async Task AssertThrowsAsync(Func<Task> action, string message)
{
    try
    {
        await action();
    }
    catch (InvalidOperationException)
    {
        return;
    }
    catch (FileNotFoundException)
    {
        return;
    }

    throw new InvalidOperationException(message);
}

static async Task TestConversationConcurrencyAsync()
{
    var services = new ServiceCollection();
    services.AddBlazorWebFormsCore();
    services.AddBlazorWebFormsSqlServer(options => options.ConnectionString =
        $"Server=(localdb)\\MSSQLLocalDB;Database=BlazorWebFormsConversationTest_{Guid.NewGuid():N};Trusted_Connection=True;MultipleActiveResultSets=True;");
    await using var provider = services.BuildServiceProvider();
    var db = provider.GetRequiredService<BlazorWebFormsDbContext>();
    var created = false;
    try
    {
        created = await db.Database.EnsureCreatedAsync();
        Assert(created, "The conversation test creates an isolated database.");
        var repository = provider.GetRequiredService<IFormsRepository>();
        await repository.SeedAsync();
        var source = (await provider.GetRequiredService<FormsApplicationService>().GetDashboardAsync()).Forms.First(f => f.Versions.Count > 0);
        var entry = new EntryRecord { FormId = source.Id, FormVersionId = source.Versions[0].Id, Status = EntryStatus.Draft, SubmittedByEmail = "draft@example.com" };
        await repository.SaveEntryAsync(entry);

        await using var scope1 = provider.CreateAsyncScope();
        await using var scope2 = provider.CreateAsyncScope();
        var repo1 = scope1.ServiceProvider.GetRequiredService<IFormsRepository>();
        var repo2 = scope2.ServiceProvider.GetRequiredService<IFormsRepository>();
        var first = (await repo1.GetEntryAsync(entry.Id))!;
        var second = (await repo2.GetEntryAsync(entry.Id))!;
        var token = first.ConcurrencyToken!.ToArray();
        Assert(token.Length == 8 && second.ConcurrencyToken!.SequenceEqual(token), "Both writers start with the same draft rowversion.");
        var firstMessage = new WorkflowConversationMessage { StageId = "review", AuthorEmail = "first@example.com", AuthorName = "First", Body = "First message" };
        var secondMessage = new WorkflowConversationMessage { StageId = "review", AuthorEmail = "second@example.com", AuthorName = "Second", Body = "Second message" };
        first.ConversationMessages.Add(firstMessage);
        second.ConversationMessages.Add(secondMessage);

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool> Append(IFormsRepository repo, EntryRecord candidate)
        {
            await gate.Task;
            try
            {
                await repo.SaveDraftEntryIfUnchangedAsync(candidate, token.ToArray());
                return true;
            }
            catch (InvalidOperationException ex) when (ex.InnerException is DbUpdateConcurrencyException)
            {
                return false;
            }
        }
        var firstTask = Append(repo1, first);
        var secondTask = Append(repo2, second);
        gate.SetResult();
        var results = await Task.WhenAll(firstTask, secondTask);
        Assert(results.Count(success => success) == 1, "Exactly one concurrent message-only append succeeds.");

        var winner = results[0] ? first : second;
        var winningMessage = results[0] ? firstMessage : secondMessage;
        var losingMessage = results[0] ? secondMessage : firstMessage;
        var persisted = (await repository.GetEntryAsync(entry.Id))!;
        Assert(persisted.ConversationMessages.Count == 1 && persisted.ConversationMessages[0].Id == winningMessage.Id &&
               persisted.ConversationMessages[0].Body == winningMessage.Body && persisted.ConversationMessages.All(m => m.Id != losingMessage.Id),
            "The winning message persists and the failed append is absent.");
        Assert(winner.ConcurrencyToken is { Length: 8 } && !winner.ConcurrencyToken.SequenceEqual(token) &&
               persisted.ConcurrencyToken!.SequenceEqual(winner.ConcurrencyToken),
            "A message-only append changes and returns the persisted rowversion.");
        Console.WriteLine("Conversation message-only concurrency regression passed.");
    }
    finally
    {
        if (created) await db.Database.EnsureDeletedAsync();
    }
}

static async Task TestApprovalStageMigrationAsync()
{
    const string migration = "20261208160000_AddApprovalWorkflowStageId";
    const string conversationMigration = "20261216150000_AddWorkflowConversationMessages";
    var connectionString = $"Server=(localdb)\\MSSQLLocalDB;Database=BlazorWebFormsStageMigrationTest_{Guid.NewGuid():N};Trusted_Connection=True;";
    var services = new ServiceCollection();
    services.AddBlazorWebFormsCore();
    services.AddBlazorWebFormsSqlServer(options => options.ConnectionString = connectionString);
    await using var provider = services.BuildServiceProvider();
    var db = provider.GetRequiredService<BlazorWebFormsDbContext>();
    Assert(!db.Database.HasPendingModelChanges(), "The EF snapshot matches the current model.");
    var created = false;
    try
    {
        created = await db.Database.EnsureCreatedAsync();
        Assert(created, "The isolated migration fixture must create a new database.");
        var repository = provider.GetRequiredService<IFormsRepository>();
        await repository.SeedAsync();
        var forms = provider.GetRequiredService<FormsApplicationService>();
        var source = (await forms.GetDashboardAsync()).Forms.First(f => f.Versions.Count > 0);
        var entry = new EntryRecord
        {
            FormId = source.Id, FormVersionId = source.Versions[0].Id, Status = EntryStatus.Draft,
            SubmittedByEmail = "first@example.com",
            ApprovalSteps = [new ApprovalStepRecord { Order = 1, ApproverId = "reviewer", ApproverEmail = "reviewer@example.com" }]
        };
        await repository.SaveEntryAsync(entry);
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE [ApprovalSteps] DROP COLUMN [WorkflowStageId]");
        await db.Database.ExecuteSqlRawAsync("DROP TABLE [dbo].[WorkflowConversationMessages]");
        await db.Database.ExecuteSqlRawAsync("CREATE TABLE [__EFMigrationsHistory] ([MigrationId] nvarchar(150) NOT NULL PRIMARY KEY, [ProductVersion] nvarchar(32) NOT NULL)");
        var migrations = db.Database.GetMigrations().ToList();
        Assert(migrations.Contains(migration) && migrations.Contains(conversationMigration), "Stage identity and conversation migrations are discovered.");
        foreach (var previous in migrations.Where(id => id != migration && id != conversationMigration))
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion]) VALUES ({previous}, '9.0.0')");
        }

        await repository.SeedAsync();
        await repository.SeedAsync();
        var applied = (await db.Database.GetAppliedMigrationsAsync()).ToList();
        Assert(applied.Contains(migration) && applied.Contains(conversationMigration), "Startup applies both pending migrations.");
        Assert(await db.Database.SqlQueryRaw<int>("SELECT CAST(CASE WHEN OBJECT_ID(N'dbo.WorkflowConversationMessages', N'U') IS NOT NULL THEN 1 ELSE 0 END AS int) AS [Value]").SingleAsync() == 1,
            "Conversation migration creates its table.");
        var persisted = await repository.GetEntryAsync(entry.Id);
        Assert(persisted is not null && persisted.ApprovalSteps.Single().ApproverId == "reviewer" && persisted.ApprovalSteps.Single().WorkflowStageId is null,
            "The migration preserves existing approval records with a null stage ID.");
        Console.WriteLine("Approval stage migration regression passed.");
    }
    finally
    {
        if (created) await db.Database.EnsureDeletedAsync();
    }
}

static async Task TestWorkflowEventPersistenceAsync()
{
    const string migration = "20261211150000_AddWorkflowEvents";
    var services = new ServiceCollection();
    services.AddBlazorWebFormsCore();
    services.AddBlazorWebFormsSqlServer(options => options.ConnectionString =
        $"Server=(localdb)\\MSSQLLocalDB;Database=BlazorWebFormsWorkflowEventTest_{Guid.NewGuid():N};Trusted_Connection=True;");
    await using var provider = services.BuildServiceProvider();
    var db = provider.GetRequiredService<BlazorWebFormsDbContext>();
    var created = false;
    try
    {
        created = await db.Database.EnsureCreatedAsync();
        Assert(created, "The workflow event fixture creates an isolated database.");
        var repository = provider.GetRequiredService<IFormsRepository>();
        await repository.SeedAsync();
        await db.Database.ExecuteSqlRawAsync("DROP TABLE [dbo].[WorkflowEvents]");
        await db.Database.ExecuteSqlRawAsync("CREATE TABLE [__EFMigrationsHistory] ([MigrationId] nvarchar(150) NOT NULL PRIMARY KEY, [ProductVersion] nvarchar(32) NOT NULL)");
        var migrations = db.Database.GetMigrations().ToList();
        Assert(migrations.Contains(migration), "The workflow event migration is discovered.");
        foreach (var previous in migrations.Where(id => id != migration))
            await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion]) VALUES ({previous}, '10.0.6')");
        await repository.SeedAsync();
        await repository.SeedAsync();
        Assert((await db.Database.GetAppliedMigrationsAsync()).Contains(migration), "Startup applies the workflow event migration.");
        Assert(!db.Database.HasPendingModelChanges(), "Adding the event table does not introduce EF model drift.");

        var source = (await provider.GetRequiredService<FormsApplicationService>().GetDashboardAsync()).Forms.First(f => f.Versions.Count > 0);
        var entry = new EntryRecord { FormId = source.Id, FormVersionId = source.Versions[0].Id, Status = EntryStatus.Draft, SubmittedByEmail = "first@example.com" };
        await repository.SaveEntryAsync(entry);
        await using var scope = provider.CreateAsyncScope();
        var staleRepository = scope.ServiceProvider.GetRequiredService<IFormsRepository>();
        var stale = (await staleRepository.GetEntryAsync(entry.Id))!;
        var token = entry.ConcurrencyToken!.ToArray();
        entry.SubmittedByEmail = "second@example.com";
        var workflowEvent = new WorkflowEventRecord { Id = Guid.NewGuid(), EntryId = entry.Id, Trigger = "Finalized", OccurredUtc = DateTimeOffset.UtcNow, SnapshotJson = "{\"version\":1}" };
        await repository.SaveEntryAndEnqueueWorkflowEventAsync(entry, workflowEvent, token);
        var eventCount = await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM [dbo].[WorkflowEvents]").SingleAsync();
        Assert(eventCount == 1 && (await repository.GetEntryAsync(entry.Id))!.SubmittedByEmail == "second@example.com", "Entry and event commit together.");
        var snapshot = await db.Database.SqlQueryRaw<string>("SELECT [SnapshotJson] AS [Value] FROM [dbo].[WorkflowEvents]").SingleAsync();
        Assert(snapshot == workflowEvent.SnapshotJson, "The event snapshot is preserved exactly.");

        stale.SubmittedByEmail = "stale@example.com";
        var staleEvent = new WorkflowEventRecord { Id = Guid.NewGuid(), EntryId = entry.Id, Trigger = "Finalized", OccurredUtc = DateTimeOffset.UtcNow, SnapshotJson = "{}" };
        await AssertThrowsAsync(() => staleRepository.SaveEntryAndEnqueueWorkflowEventAsync(stale, staleEvent, stale.ConcurrencyToken), "A stale entry must not enqueue an event.");
        Assert(await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM [dbo].[WorkflowEvents]").SingleAsync() == 1, "A stale save leaves no event.");
        entry.SubmittedByEmail = "duplicate@example.com";
        try
        {
            await repository.SaveEntryAndEnqueueWorkflowEventAsync(entry, workflowEvent, entry.ConcurrencyToken);
            throw new InvalidOperationException("A duplicate event ID was accepted.");
        }
        catch (SqlException ex) when (ex.Number is 2601 or 2627) { }
        Assert((await staleRepository.GetEntryAsync(entry.Id))!.SubmittedByEmail == "second@example.com", "A duplicate event rolls back the entry update.");
        var invalidEvent = new WorkflowEventRecord { Id = Guid.NewGuid(), EntryId = entry.Id, Trigger = "Finalized", OccurredUtc = DateTimeOffset.UtcNow, SnapshotJson = "[]" };
        await AssertThrowsAsync(() => repository.SaveEntryAndEnqueueWorkflowEventAsync(entry, invalidEvent, entry.ConcurrencyToken), "Non-object snapshots are rejected.");
        Assert((await staleRepository.GetEntryAsync(entry.Id))!.SubmittedByEmail == "second@example.com" &&
               await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM [dbo].[WorkflowEvents]").SingleAsync() == 1,
            "Invalid event input changes neither entry nor event rows.");

        var newEntry = new EntryRecord { FormId = source.Id, FormVersionId = source.Versions[0].Id, Status = EntryStatus.Draft, SubmittedByEmail = "new@example.com" };
        var newEvent = new WorkflowEventRecord { Id = workflowEvent.Id, EntryId = newEntry.Id, Trigger = "Finalized", OccurredUtc = DateTimeOffset.UtcNow, SnapshotJson = "{}" };
        try
        {
            await repository.SaveEntryAndEnqueueWorkflowEventAsync(newEntry, newEvent);
            throw new InvalidOperationException("A duplicate event ID was accepted for a new entry.");
        }
        catch (SqlException ex) when (ex.Number is 2601 or 2627) { }
        Assert(await staleRepository.GetEntryAsync(newEntry.Id) is null, "An event insertion failure rolls back a new entry.");
        newEvent.Id = Guid.NewGuid();
        await repository.SaveEntryAndEnqueueWorkflowEventAsync(newEntry, newEvent);
        Assert((await staleRepository.GetEntryAsync(newEntry.Id)) is not null &&
               await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM [dbo].[WorkflowEvents]").SingleAsync() == 2,
            "A new entry and its event commit together.");
        Console.WriteLine("Workflow event persistence regression passed.");
    }
    finally
    {
        if (created) await db.Database.EnsureDeletedAsync();
    }
}

static async Task TestLegacyStartupAsync()
{
    var services = new ServiceCollection();
    services.AddBlazorWebFormsCore();
    services.AddBlazorWebFormsSqlServer(options =>
    {
        options.ConnectionString = $"Server=(localdb)\\MSSQLLocalDB;Database=BlazorWebFormsStartupTest_{Guid.NewGuid():N};Trusted_Connection=True;";
    });
    await using var provider = services.BuildServiceProvider();
    var db = provider.GetRequiredService<BlazorWebFormsDbContext>();
    var created = false;
    try
    {
        created = await db.Database.EnsureCreatedAsync();
        Assert(created, "The isolated startup fixture must create a new database.");
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE [ApprovalSteps] DROP COLUMN [IsPreSubmission], [RequireSignature], [WorkflowStageId]");
        var repository = provider.GetRequiredService<IFormsRepository>();
        await repository.SeedAsync();
        await db.Database.ExecuteSqlRawAsync("DROP TABLE [dbo].[WorkflowEvents]");
        await db.Database.ExecuteSqlRawAsync("DROP TABLE [dbo].[WorkflowConversationMessages]");
        await repository.SeedAsync();
        await repository.SeedAsync();
        var flags = await db.Database.SqlQueryRaw<int>("""
            SELECT CAST(CASE WHEN COL_LENGTH(N'ApprovalSteps', N'IsPreSubmission') IS NOT NULL
                              AND COL_LENGTH(N'ApprovalSteps', N'RequireSignature') IS NOT NULL
                              AND COL_LENGTH(N'ApprovalSteps', N'WorkflowStageId') IS NOT NULL
                              AND OBJECT_ID(N'dbo.WorkflowEvents', N'U') IS NOT NULL
                              AND OBJECT_ID(N'dbo.WorkflowConversationMessages', N'U') IS NOT NULL
                             THEN 1 ELSE 0 END AS int) AS [Value]
            """).SingleAsync();
        Assert(flags == 1, "Legacy startup adds approval columns and workflow tables and is repeatable.");
        Assert(!(await db.Database.GetAppliedMigrationsAsync()).Any(), "Legacy startup does not invent migration history.");
        Assert(await db.Forms.AnyAsync(), "Legacy startup seeds successfully.");
        Console.WriteLine("Legacy startup regression passed.");
    }
    finally
    {
        if (created) await db.Database.EnsureDeletedAsync();
    }
}

static async Task TestUnavailableDatabaseAsync()
{
    var databaseName = $"BlazorWebFormsMissingTest_{Guid.NewGuid():N}";
    var services = new ServiceCollection();
    services.AddBlazorWebFormsCore();
    services.AddBlazorWebFormsSqlServer(options =>
    {
        options.ConnectionString = $"Server=(localdb)\\MSSQLLocalDB;Database={databaseName};Trusted_Connection=True;";
    });
    services.AddDbContext<BlazorWebFormsDbContext>(options => options.UseSqlServer(
        $"Server=(localdb)\\MSSQLLocalDB;Database={databaseName};Trusted_Connection=True;",
        sql => sql.ExecutionStrategy(deps => new Microsoft.EntityFrameworkCore.Storage.NonRetryingExecutionStrategy(deps))));
    await using var provider = services.BuildServiceProvider();
    try
    {
        await provider.GetRequiredService<IFormsRepository>().SeedAsync();
        throw new InvalidOperationException("Startup must not create an unavailable database.");
    }
    catch (SqlException ex) when (ex.Number == 4060)
    {
        // The original connection error must reach the caller.
    }

    await using var connection = new SqlConnection("Server=(localdb)\\MSSQLLocalDB;Database=master;Trusted_Connection=True;");
    await connection.OpenAsync();
    await using var command = connection.CreateCommand();
    command.CommandText = "SELECT DB_ID(@name)";
    command.Parameters.AddWithValue("@name", databaseName);
    Assert(await command.ExecuteScalarAsync() == DBNull.Value, "Failed startup did not create the missing database.");
    Console.WriteLine("Unavailable database startup regression passed.");
}

static void RunOptionsValidationGuards()
{
    AssertThrows<OptionsValidationException>(() =>
    {
        var invalidServices = new ServiceCollection();
        invalidServices.AddBlazorWebFormsCore();
        invalidServices.AddBlazorWebFormsSqlServer(options =>
        {
            options.ConnectionString = "";
            options.StorageRoot = "";
            options.EnableLocalFileStorage = true;
        });
    }, "Invalid SQL options should fail registration when required values are missing.");

    AssertThrows<OptionsValidationException>(() =>
    {
        var invalidServices = new ServiceCollection();
        invalidServices.AddBlazorWebFormsCore();
        invalidServices.AddBlazorWebFormsSqlServer(options =>
        {
            options.ConnectionString = "Server=(localdb)\\MSSQLLocalDB;Database=ValidationOnly;Trusted_Connection=True;";
            options.EnableOutboundEmail = true;
            options.EmailProviderStrategy = "SendGrid";
            options.SendGridApiKey = null;
            options.EmailFromAddress = "sender@example.com";
        });
    }, "SendGrid strategy without API key should fail options validation.");

    AssertThrows<OptionsValidationException>(() =>
    {
        var invalidServices = new ServiceCollection();
        invalidServices.AddBlazorWebFormsCore();
        invalidServices.AddBlazorWebFormsSqlServer(options =>
        {
            options.ConnectionString = "Server=(localdb)\\MSSQLLocalDB;Database=ValidationOnly;Trusted_Connection=True;";
            options.EnableOutboundEmail = true;
            options.EmailFromAddress = "sender@example.com";
            options.EnableGraphIntegration = true;
            options.GraphSender = null;
            options.GraphAccessToken = null;
        });
    }, "Graph integration without sender/token should fail options validation.");
}

static void AssertThrows<TException>(Action action, string message)
    where TException : Exception
{
    try
    {
        action();
    }
    catch (TException)
    {
        return;
    }

    throw new InvalidOperationException(message);
}

