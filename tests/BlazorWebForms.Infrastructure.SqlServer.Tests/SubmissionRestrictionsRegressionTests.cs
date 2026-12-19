using BlazorWebForms.Core.Abstractions;
using BlazorWebForms.Core.Models;
using BlazorWebForms.Core.Services;
using BlazorWebForms.Infrastructure.SqlServer;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

internal static class SubmissionRestrictionsRegressionTests
{
    public static async Task RunAsync()
    {
        var services = new ServiceCollection();
        services.AddBlazorWebFormsCore();
        services.AddBlazorWebFormsSqlServer(options => options.ConnectionString =
            $"Server=(localdb)\\MSSQLLocalDB;Database=BlazorWebFormsSubmissionTest_{Guid.NewGuid():N};Trusted_Connection=True;MultipleActiveResultSets=True;");
        await using var provider = services.BuildServiceProvider();
        var db = provider.GetRequiredService<BlazorWebFormsDbContext>();
        var created = false;
        try
        {
            created = await db.Database.EnsureCreatedAsync();
            Check(created, "Submission test database must be new.");
            var repository = provider.GetRequiredService<IFormsRepository>();
            var form = new FormAggregate { Name = "Submission restrictions", Publication = { Slug = "restrictions", AccessMode = FormAccessMode.Public } };
            var version = new FormVersionRecord { VersionNumber = 1, DefinitionJson = "{}" };
            form.Versions.Add(version);
            await repository.SaveFormAsync(form);
            SubmissionCommitGuard Guard(int? max = null, int? perUser = null, string? window = null, DateTimeOffset? open = null, DateTimeOffset? close = null) => new()
            {
                FormVersionId = version.Id, PublicationAccessMode = FormAccessMode.Public,
                MaxSubmissions = max, MaxSubmissionsPerUser = perUser, UserWindowTimeUnit = window, OpenUtc = open, CloseUtc = close
            };
            EntryRecord Entry(string email, DateTimeOffset? at = null) => new()
            {
                FormId = form.Id, FormVersionId = version.Id, Status = EntryStatus.Submitted,
                SubmittedBy = email, SubmittedByEmail = email, SubmittedUtc = at ?? DateTimeOffset.UtcNow
            };

            await Reject(() => repository.SaveSubmissionIfAllowedAsync(Entry("early@example.test"), null, Guard(open: DateTimeOffset.UtcNow.AddMinutes(2))), "Future opening must block.");
            await Reject(() => repository.SaveSubmissionIfAllowedAsync(Entry("late@example.test"), null, Guard(close: DateTimeOffset.UtcNow.AddMinutes(-2))), "Past closing must block.");

            await using var firstScope = provider.CreateAsyncScope();
            await using var secondScope = provider.CreateAsyncScope();
            var first = firstScope.ServiceProvider.GetRequiredService<IFormsRepository>();
            var second = secondScope.ServiceProvider.GetRequiredService<IFormsRepository>();
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task<bool> Compete(IFormsRepository repo, string email)
            {
                await gate.Task;
                try { await repo.SaveSubmissionIfAllowedAsync(Entry(email), null, Guard(max: 1)); return true; }
                catch (InvalidOperationException ex) when (ex.Message.Contains("maximum number of submissions", StringComparison.OrdinalIgnoreCase)) { return false; }
            }
            var a = Compete(first, "one@example.test");
            var b = Compete(second, "two@example.test");
            gate.SetResult();
            var results = await Task.WhenAll(a, b);
            Check(results.Count(success => success) == 1, "Exactly one concurrent submission must win the last slot.");
            Check((await repository.GetEntriesAsync(form.Id, null)).Count == 1, "The cap race persisted exactly one submission.");

            await repository.SaveEntryAsync(Entry("window@example.test", DateTimeOffset.UtcNow.AddDays(-8)));
            await repository.SaveSubmissionIfAllowedAsync(Entry("window@example.test"), null, Guard(perUser: 1, window: "Week"));
            await Reject(() => repository.SaveSubmissionIfAllowedAsync(Entry("WINDOW@example.test"), null, Guard(perUser: 1, window: "Week")), "Recent per-user submission must count regardless of email case.");

            var draft = Entry("draft@example.test");
            draft.Status = EntryStatus.Draft;
            await repository.SaveEntryAsync(draft);
            var draftToken = draft.ConcurrencyToken!.ToArray();
            draft.Status = EntryStatus.NeedsApproval;
            await repository.SaveSubmissionIfAllowedAsync(draft, draftToken, Guard(max: 4));
            Check((await repository.GetEntryAsync(draft.Id))!.Status == EntryStatus.NeedsApproval, "A draft can use the last slot and becomes a counted pre-approval submission.");
            await Reject(() => repository.SaveSubmissionIfAllowedAsync(draft, draftToken, Guard(max: 4)), "A stale draft token cannot submit twice.");
            await Reject(() => repository.SaveSubmissionIfAllowedAsync(Entry("over-cap@example.test"), null, Guard(max: 4)), "A pre-approval submission consumes a slot.");

            form.Publication.AccessMode = FormAccessMode.Authenticated;
            await repository.SaveFormAsync(form);
            await Reject(() => repository.SaveSubmissionIfAllowedAsync(Entry("changed@example.test"), null, Guard()), "Changed access mode must require a reload.");
            form.Publication.AccessMode = FormAccessMode.Public;
            var staleGuard = Guard();
            version = new FormVersionRecord { VersionNumber = 2, DefinitionJson = "{}" };
            form.Versions.Add(version);
            await repository.SaveFormAsync(form);
            await Reject(() => repository.SaveSubmissionIfAllowedAsync(Entry("version@example.test"), null, staleGuard), "A new published version must require a reload.");
            var rejectEarlier = new SubmissionCommitGuard { FormVersionId = version.Id, PublicationAccessMode = FormAccessMode.Public, EnforceVersionPolicy = true };
            await Reject(() => repository.SaveSubmissionIfAllowedAsync(Entry("window@example.test"), null, rejectEarlier), "Earlier-version submissions block when resubmission is disabled.");
            var allowNewVersion = new SubmissionCommitGuard { FormVersionId = version.Id, PublicationAccessMode = FormAccessMode.Public, EnforceVersionPolicy = true, AllowResubmitOnNewVersion = true, MaxSubmissionsPerUser = 1 };
            await repository.SaveSubmissionIfAllowedAsync(Entry("window@example.test"), null, allowNewVersion);
            await Reject(() => repository.SaveSubmissionIfAllowedAsync(Entry("window@example.test"), null, allowNewVersion), "The per-user cap still applies within the new version.");

            var definition = new FormDefinition { Title = "End-to-end", Metadata = { ["form.settings"] = "{\"passwordProtected\":true,\"accessPassword\":\"test-password\",\"maxSubmissions\":1}" } };
            var serviceForm = new FormAggregate { Name = "End-to-end", Publication = { Slug = "end-to-end", AccessMode = FormAccessMode.Public } };
            serviceForm.Versions.Add(new FormVersionRecord { VersionNumber = 1, DefinitionJson = provider.GetRequiredService<IFormDefinitionSerializer>().Serialize(definition) });
            await repository.SaveFormAsync(serviceForm);
            var app = provider.GetRequiredService<FormsApplicationService>();
            await Reject(() => app.SubmitEntryAsync(serviceForm.Id, new SubmitEntryRequest { AccessPassword = "wrong" }), "The service must reject the wrong password.", "Incorrect access password");
            await app.SubmitEntryAsync(serviceForm.Id, new SubmitEntryRequest { AccessPassword = "test-password" });
            await Reject(() => app.SubmitEntryAsync(serviceForm.Id, new SubmitEntryRequest { AccessPassword = "test-password" }), "The service must enforce the SQL-backed cap.", "maximum number of submissions");
            Check((await repository.GetEntriesAsync(serviceForm.Id, null)).Count == 1, "The end-to-end cap persists exactly one submission.");
            Console.WriteLine("SQL submission restriction regressions passed.");
        }
        finally
        {
            if (created) await db.Database.EnsureDeletedAsync();
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static async Task Reject(Func<Task> action, string message, string? expectedMessage = null)
    {
        try { await action(); }
        catch (InvalidOperationException ex) when (expectedMessage is null || ex.Message.Contains(expectedMessage, StringComparison.OrdinalIgnoreCase)) { return; }
        throw new InvalidOperationException(message);
    }
}
