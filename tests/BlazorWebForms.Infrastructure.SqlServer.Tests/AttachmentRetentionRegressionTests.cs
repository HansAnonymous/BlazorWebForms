using BlazorWebForms.Core.Abstractions;
using BlazorWebForms.Core.Models;
using BlazorWebForms.Core.Services;
using BlazorWebForms.Infrastructure.SqlServer;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

internal static class AttachmentRetentionRegressionTests
{
    public static async Task RunAsync()
    {
        var id = Guid.NewGuid().ToString("N");
        var root = Path.Combine(Environment.CurrentDirectory, ".selector-check", $"attachment-retention-{id}");
        var services = new ServiceCollection();
        services.AddBlazorWebFormsCore();
        services.AddBlazorWebFormsSqlServer(options =>
        {
            options.ConnectionString = $"Server=(localdb)\\MSSQLLocalDB;Database=BlazorWebFormsRetention_{id};Trusted_Connection=True;MultipleActiveResultSets=True;";
            options.StorageRoot = root;
        });
        services.AddSingleton<ICurrentUserContext, AdminContext>();
        await using var provider = services.BuildServiceProvider();
        var db = provider.GetRequiredService<BlazorWebFormsDbContext>();
        var databaseCreated = false;
        try
        {
            databaseCreated = await db.Database.EnsureCreatedAsync();
            Check(databaseCreated, "The test database must be new.");
            var repository = provider.GetRequiredService<IFormsRepository>();
            var storage = provider.GetRequiredService<IFileStorage>();
            var app = provider.GetRequiredService<FormsApplicationService>();
            byte[] draftBytes = "stale draft attachment"u8.ToArray();
            byte[] formBytes = "deleted form attachment"u8.ToArray();
            var draftFile = await storage.SaveAsync(new FileUploadRequest { FileName = "draft.txt", Content = draftBytes });
            var formFile = await storage.SaveAsync(new FileUploadRequest { FileName = "form.txt", Content = formBytes });
            var draftForm = await AddFormAsync(repository, "draft-retention");
            var deletedForm = await AddFormAsync(repository, "form-retention");
            var draftId = Guid.NewGuid();
            var submittedId = Guid.NewGuid();
            db.Entries.Add(CreateEntry(draftId, draftForm, draftFile, EntryStatus.Draft, DateTimeOffset.UtcNow.AddDays(-30)));
            db.Entries.Add(CreateEntry(submittedId, deletedForm, formFile, EntryStatus.Submitted, DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            Check((await repository.GetStoredFilesAsync(draftForm.Id)).Single().RelativePath == draftFile.RelativePath,
                "The stale draft attachment reference must be persisted before cleanup.");
            Check((await repository.GetStoredFilesAsync(deletedForm.Id)).Single().RelativePath == formFile.RelativePath,
                "The submitted attachment reference must be persisted before form deletion.");

            var survivor = await AddFormAsync(repository, "concurrent-writer");
            await using var otherProvider = services.BuildServiceProvider();
            await using var otherScope = otherProvider.CreateAsyncScope();
            var otherRepository = otherScope.ServiceProvider.GetRequiredService<IFormsRepository>();

            // Hold an unsaved browser-side reference on a separate instance until cleanup finishes.
            var inFlight = CreateRecord(survivor, EntryStatus.Draft, draftFile, formFile);
            var resumeWriter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var writer = SaveAfterCleanupAsync(otherRepository, inFlight, resumeWriter.Task);
            try
            {
                var cleanup = await app.CleanupStaleDraftFilesAsync(TimeSpan.FromDays(7));
                Check(cleanup.DeletedDraftEntries == 1 && cleanup.DeletedFiles == 0, "Cleanup must remove the stale draft without deleting any files.");
                Check(!await db.Entries.AsNoTracking().AnyAsync(entry => entry.Id == draftId), "The stale draft must actually be deleted.");
                Check(!await db.EntryFiles.AsNoTracking().AnyAsync(file => file.RelativePath == draftFile.RelativePath), "The stale draft reference must be removed.");
                Check((await File.ReadAllBytesAsync(Path.Combine(root, draftFile.RelativePath))).SequenceEqual(draftBytes), "Cleanup must retain the exact draft attachment bytes.");
                Check((await repository.GetStoredFilesAsync(deletedForm.Id)).Single().RelativePath == formFile.RelativePath, "Cleanup must preserve the submitted reference.");
                db.ChangeTracker.Clear();

                await app.DeleteFormAsync(deletedForm.Id);
                Check(!await db.Forms.AsNoTracking().AnyAsync(form => form.Id == deletedForm.Id), "The form must actually be deleted.");
                Check(!await db.Entries.AsNoTracking().AnyAsync(entry => entry.Id == submittedId), "The form's submitted entry must be deleted.");
                Check(!await db.EntryFiles.AsNoTracking().AnyAsync(file => file.RelativePath == formFile.RelativePath), "The form's attachment reference must be removed.");
                Check((await File.ReadAllBytesAsync(Path.Combine(root, formFile.RelativePath))).SequenceEqual(formBytes), "Form deletion must retain the attachment bytes.");
            }
            finally
            {
                resumeWriter.TrySetResult();
                await writer;
            }

            var saved = await otherRepository.GetEntryAsync(inFlight.Id);
            Check(saved is not null && saved.Files.Count == 2, "The in-flight draft must save both references after cleanup on the other instance.");
            Check((await File.ReadAllBytesAsync(Path.Combine(root, draftFile.RelativePath))).SequenceEqual(draftBytes), "The late draft's stale attachment bytes must remain intact.");
            Check((await File.ReadAllBytesAsync(Path.Combine(root, formFile.RelativePath))).SequenceEqual(formBytes), "The late draft's shared attachment bytes must remain intact.");
            Console.WriteLine("SQL attachment retention regressions passed.");
        }
        finally
        {
            try
            {
                if (databaseCreated) await db.Database.EnsureDeletedAsync();
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
        }
    }

    private static async Task<FormAggregate> AddFormAsync(IFormsRepository repository, string slug)
    {
        var form = new FormAggregate { Name = slug, Publication = { Slug = slug } };
        form.Versions.Add(new FormVersionRecord { VersionNumber = 1, DefinitionJson = "{}" });
        await repository.SaveFormAsync(form);
        return form;
    }

    private static async Task SaveAfterCleanupAsync(IFormsRepository repository, EntryRecord entry, Task resume)
    {
        await resume;
        await repository.SaveEntryAsync(entry);
    }

    private static EntryRecord CreateRecord(FormAggregate form, EntryStatus status, params StoredFile[] files) => new()
    {
        FormId = form.Id,
        FormVersionId = form.Versions.Single().Id,
        Status = status,
        SubmittedByEmail = "respondent@example.test",
        Files = files.Select(file => new EntryFileRecord
        {
            FieldId = "attachment", FileName = file.FileName, ContentType = file.ContentType,
            Length = file.Length, RelativePath = file.RelativePath, Sha256 = file.Sha256
        }).ToList()
    };

    private static EntryEntity CreateEntry(Guid id, FormAggregate form, StoredFile file, EntryStatus status, DateTimeOffset submittedUtc) => new()
    {
        Id = id,
        FormId = form.Id,
        FormVersionId = form.Versions.Single().Id,
        Status = (int)status,
        SubmittedUtc = submittedUtc,
        SubmittedByEmail = "respondent@example.test",
        Files = [new EntryFileMetadataEntity
        {
            Id = file.Id, FieldId = "attachment", FileName = file.FileName, ContentType = file.ContentType,
            Length = file.Length, RelativePath = file.RelativePath, Sha256 = file.Sha256
        }]
    };

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class AdminContext : ICurrentUserContext
    {
        public UserProfile GetCurrentUser() => new()
        {
            UserId = Guid.Parse("e14c85bc-5f5f-45cb-a6b8-2f244e0b766a"), IsAuthenticated = true,
            Email = "admin@example.test", Roles = [FormPermissionRole.Admin]
        };
    }
}
