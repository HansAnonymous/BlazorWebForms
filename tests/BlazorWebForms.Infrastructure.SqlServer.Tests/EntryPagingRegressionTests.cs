using BlazorWebForms.Core.Abstractions;
using BlazorWebForms.Core.Models;
using BlazorWebForms.Core.Services;
using BlazorWebForms.Infrastructure.SqlServer;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

internal static class EntryPagingRegressionTests
{
    public static async Task RunAsync()
    {
        var services = new ServiceCollection();
        services.AddBlazorWebFormsCore();
        services.AddBlazorWebFormsSqlServer(options => options.ConnectionString =
            $"Server=(localdb)\\MSSQLLocalDB;Database=BlazorWebFormsPagingTest_{Guid.NewGuid():N};Trusted_Connection=True;MultipleActiveResultSets=True;");
        services.AddSingleton<ICurrentUserContext, PagingUserContext>();
        await using var provider = services.BuildServiceProvider();
        var db = provider.GetRequiredService<BlazorWebFormsDbContext>();
        var created = false;
        try
        {
            created = await db.Database.EnsureCreatedAsync();
            Check(created, "The paging database must be new.");
            var repository = provider.GetRequiredService<IFormsRepository>();
            var form = new FormAggregate { Name = "Paging", Publication = { Slug = "paging" } };
            var version = new FormVersionRecord { VersionNumber = 1, DefinitionJson = "{}" };
            form.Versions.Add(version);
            await repository.SaveFormAsync(form);
            var timestamp = DateTimeOffset.UtcNow;
            for (var i = 0; i < 140; i++)
            {
                db.Entries.Add(new EntryEntity
                {
                    Id = Guid.NewGuid(), FormId = form.Id, FormVersionId = version.Id,
                    SubmittedUtc = timestamp, Status = (int)EntryStatus.Submitted,
                    SubmittedBy = i % 4 == 0 ? "Match" : "Other",
                    SubmittedByEmail = i % 2 == 0 ? "reader@example.test" : "other@example.test"
                });
            }
            await db.SaveChangesAsync();
            var all = await repository.QueryEntriesAsync(new EntryQueryOptions { FormId = form.Id });
            var expected = all.Where(e => e.SubmittedByEmail == "reader@example.test").Select(e => e.Id).ToList();
            var app = provider.GetRequiredService<FormsApplicationService>();
            var actual = new List<Guid>();
            var offset = 0;
            do
            {
                var page = await app.GetVisibleEntryPageAsync(form.Id, null, offset, 13);
                Check(page.Entries.Count <= 13, "SQL-backed pages respect the page size.");
                actual.AddRange(page.Entries.Select(e => e.Id));
                if (page.NextOffset is not int next) break;
                offset = next;
            } while (true);
            Check(actual.SequenceEqual(expected), "Tied timestamps remain stable across SQL pages and unauthorized rows do not shift visible boundaries.");
            var search = await app.GetVisibleEntryPageAsync(form.Id, "Match", 0, 100);
            Check(search.Entries.Count == 35 && search.NextOffset is null, "SQL search and authorization are applied before page boundaries.");
            var batch = await repository.QueryEntriesAsync(new EntryQueryOptions { FormId = form.Id, Offset = 10, Limit = 7 });
            Check(batch.Count == 7 && batch.Select(e => e.Id).SequenceEqual(all.Skip(10).Take(7).Select(e => e.Id)), "SQL applies offset and limit to its stable order.");
            Console.WriteLine("SQL entry paging regressions passed.");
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

    private sealed class PagingUserContext : ICurrentUserContext
    {
        public UserProfile GetCurrentUser() => new()
        {
            UserId = Guid.NewGuid(), IsAuthenticated = true, Email = "reader@example.test", Roles = [FormPermissionRole.Submitter]
        };
    }
}
