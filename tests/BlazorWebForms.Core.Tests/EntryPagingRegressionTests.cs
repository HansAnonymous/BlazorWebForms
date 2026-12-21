using BlazorWebForms.Core.Abstractions;
using BlazorWebForms.Core.Models;
using BlazorWebForms.Core.Services;
using Microsoft.Extensions.DependencyInjection;

internal static class EntryPagingRegressionTests
{
    public static async Task RunAsync()
    {
        var repository = new FakeRepository();
        var users = new PagingUserContext();
        var services = new ServiceCollection();
        services.AddBlazorWebFormsCore();
        services.AddSingleton<IFormsRepository>(repository);
        services.AddSingleton<ICurrentUserContext>(users);
        services.AddSingleton<IEmailNotifier, FakeEmailNotifier>();
        services.AddSingleton<IFileStorage, FakeFileStorage>();
        services.AddSingleton<IPdfExporter, FakePdfExporter>();
        services.AddSingleton<IAntiAbuseGuard, FakeAntiAbuseGuard>();
        services.AddSingleton<IOperationalTelemetry, FakeOperationalTelemetry>();
        await using var provider = services.BuildServiceProvider();
        var app = provider.GetRequiredService<FormsApplicationService>();
        var firstForm = new FormAggregate { Name = "First" };
        var secondForm = new FormAggregate { Name = "Second" };
        await repository.SaveFormAsync(firstForm);
        await repository.SaveFormAsync(secondForm);
        var now = DateTimeOffset.UtcNow;
        var expected = new List<Guid>();
        for (var i = 0; i < 260; i++)
        {
            var own = i % 4 == 0;
            var approver = i % 4 == 1;
            var entry = new EntryRecord
            {
                FormId = i % 2 == 0 ? firstForm.Id : secondForm.Id,
                SubmittedUtc = now.AddSeconds(-i),
                SubmittedBy = i % 8 == 0 ? "Match" : "Other",
                SubmittedByEmail = own ? "reader@example.test" : "someone@example.test"
            };
            if (approver) entry.ApprovalSteps.Add(new ApprovalStepRecord { ApproverEmail = "reader@example.test" });
            await repository.SaveEntryAsync(entry);
            if (own || approver) expected.Add(entry.Id);
        }

        var actual = new List<Guid>();
        var offset = 0;
        do
        {
            var page = await app.GetVisibleEntryPageAsync(null, null, offset, 17);
            Check(page.Entries.Count <= 17, "Pages must respect the requested size.");
            actual.AddRange(page.Entries.Select(e => e.Id));
            if (page.NextOffset is not int next) break;
            Check(page.Entries.Count == 17 && next > offset, "Continuations follow full visible pages.");
            offset = next;
        } while (true);
        Check(actual.SequenceEqual(expected), "Paging must include each authorized submitter and approver entry in order, even across batches and forms.");
        var searched = await app.GetVisibleEntryPageAsync(null, "Match", 0, 100);
        Check(searched.Entries.Count == 33 && searched.Entries.All(e => e.SubmittedBy == "Match") && searched.NextOffset is null, "Search is applied before visible page boundaries.");
        var scoped = await app.GetVisibleEntryPageAsync(secondForm.Id, null, 0, 100);
        Check(scoped.Entries.Count == 65 && scoped.Entries.All(e => e.FormId == secondForm.Id), "Form-scoped paging preserves approver access.");
        var exact = await app.GetVisibleEntryPageAsync(secondForm.Id, null, 0, 65);
        Check(exact.Entries.Count == 65 && exact.NextOffset is null, "An exact final page has no continuation.");
        Check((await app.GetVisibleEntryPageAsync(null, "not present", 0, 50)).Entries.Count == 0, "A search without matches returns an empty page.");
        Check((await app.GetVisibleEntryPageAsync(null, null, 10000, 50)).Entries.Count == 0, "Out-of-range offsets return an empty page.");
        services.AddSingleton<IPermissionEvaluator, MatchOnlyEvaluator>();
        await using var customProvider = services.BuildServiceProvider();
        var customPage = await customProvider.GetRequiredService<FormsApplicationService>().GetVisibleEntryPageAsync(null, null, 0, 100);
        Check(customPage.Entries.Count == 33 && customPage.Entries.All(e => e.SubmittedBy == "Match") && customPage.NextOffset is null, "Custom permission evaluators determine page visibility.");
        var manager = users.GetCurrentUser().UserId;
        firstForm.Permissions.Add(new FormPermissionGrant { UserId = manager, Role = FormPermissionRole.Manager });
        Check((await app.GetVisibleEntryPageAsync(firstForm.Id, null, 0, 100)).Entries.Count == 100, "A manager can see the form's entries.");
        firstForm.DraftDefinition.Sections = [new FormSectionDefinition { Fields = [
            new FormFieldDefinition { Id = "question", Label = "Question label" },
            new FormFieldDefinition { Id = "QUESTION", Label = "Duplicate" },
            new FormFieldDefinition { Id = "other", Label = "Other label" }
        ] }];
        var fields = await app.GetResponseFieldsAsync(firstForm.Id);
        Check(fields.Count == 2 && fields[0] == new ResponseFieldInfo("question", "Question label") &&
            fields[1] == new ResponseFieldInfo("other", "Other label"), "Response metadata preserves order, labels and unique IDs.");
        firstForm.Permissions.Clear();
        Check((await app.GetVisibleEntryPageAsync(firstForm.Id, null, 0, 100)).Entries.Count == 65, "Revoking a grant is reflected on the next query.");
        try
        {
            await app.GetResponseFieldsAsync(firstForm.Id);
            throw new Exception("Revoked users must not access response field metadata.");
        }
        catch (InvalidOperationException) { }
        users.Authenticated = false;
        Check((await app.GetVisibleEntryPageAsync(null, null, 0, 50)).Entries.Count == 0, "Anonymous users cannot list entries.");
        Console.WriteLine("Entry paging regressions passed.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class MatchOnlyEvaluator : IPermissionEvaluator
    {
        public bool CanManageForm(FormAggregate form, UserProfile user) => false;
        public bool CanSubmitForm(FormAggregate form, UserProfile user) => false;
        public bool CanViewEntry(FormAggregate form, EntryRecord entry, UserProfile user) => entry.SubmittedBy == "Match";
    }

    private sealed class PagingUserContext : ICurrentUserContext
    {
        private readonly Guid id = Guid.NewGuid();
        public bool Authenticated { get; set; } = true;
        public UserProfile GetCurrentUser() => new()
        {
            UserId = id, IsAuthenticated = Authenticated, Email = "reader@example.test", Roles = [FormPermissionRole.Submitter]
        };
    }
}
