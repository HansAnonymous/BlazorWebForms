using BlazorWebForms.Core.Abstractions;
using BlazorWebForms.Core.Models;
using BlazorWebForms.Core.Services;
using Microsoft.Extensions.DependencyInjection;

internal static class FormCatalogRegressionTests
{
    public static async Task RunAsync()
    {
        var repository = new FakeRepository();
        var users = new CatalogUserContext();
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

        var publicForm = Form("Public", FormAccessMode.Public, published: true);
        var privateForm = Form("Authenticated", FormAccessMode.Authenticated, published: true);
        var publicDraft = Form("Public draft", FormAccessMode.Public, published: false);
        var missingSlug = Form("Missing slug", FormAccessMode.Public, published: true);
        missingSlug.Publication.Slug = "";
        var editorForm = Form("Editor", FormAccessMode.Authenticated, published: false);
        editorForm.Permissions.Add(new FormPermissionGrant { UserId = users.Id, Role = FormPermissionRole.Editor });
        var viewerForm = Form("Viewer", FormAccessMode.Authenticated, published: true);
        viewerForm.Permissions.Add(new FormPermissionGrant { UserId = users.Id, Role = FormPermissionRole.Viewer });
        var ownerForm = Form("Owner", FormAccessMode.Authenticated, published: false);
        ownerForm.Permissions.Add(new FormPermissionGrant { UserId = users.Id, Role = FormPermissionRole.Owner });
        foreach (var form in new[] { publicForm, privateForm, publicDraft, missingSlug, editorForm, viewerForm, ownerForm })
            await repository.SaveFormAsync(form);

        foreach (var result in new[] { await app.GetFormCatalogAsync(), await app.GetDashboardAsync() })
        {
            Check(result.Forms.Select(f => f.Id).ToHashSet().SetEquals([publicForm.Id, editorForm.Id, viewerForm.Id, ownerForm.Id]),
                "Only published public and explicitly authorized forms appear in the catalog and dashboard.");
            Check(result.Capabilities.Keys.ToHashSet().SetEquals(result.Forms.Select(f => f.Id)), "Capabilities do not expose hidden forms.");
            Check(result.Capabilities[publicForm.Id].CanOpenPublished && !result.Capabilities[editorForm.Id].CanOpenPublished,
                "Only published forms with an accessible slug have a published link.");
            Check(result.Capabilities[editorForm.Id].CanViewBuilder && !result.Capabilities[editorForm.Id].CanManage,
                "Editor actions use per-form capabilities.");
            Check(result.Capabilities[viewerForm.Id].CanViewSubmissions && !result.Capabilities[viewerForm.Id].CanViewBuilder,
                "Submission viewer actions do not imply builder access.");
            Check(result.Forms.Single(f => f.Id == editorForm.Id).Permissions.Count == 0,
                "Non-manager catalog entries do not expose sharing grants.");
        }

        editorForm.Permissions.Clear();
        Check(!(await app.GetFormCatalogAsync()).Forms.Any(f => f.Id == editorForm.Id), "Revoking a grant removes the form from the next catalog.");

        var entry = new EntryRecord { FormId = privateForm.Id, SubmittedByEmail = "reader@example.test" };
        await repository.SaveEntryAsync(entry);
        var submitterDetail = await app.GetEntryDetailAsync(entry.Id);
        Check(submitterDetail?.Capabilities is { CanManage: false, CanEdit: false, CanViewBuilder: false, CanViewSubmissions: false, CanOpenPublished: true },
            "An individual submitter receives no administrative capabilities.");
        foreach (var role in new[] { FormPermissionRole.Viewer, FormPermissionRole.BuilderViewer, FormPermissionRole.Editor, FormPermissionRole.Manager })
        {
            privateForm.Permissions.Clear();
            privateForm.Permissions.Add(new FormPermissionGrant { UserId = users.Id, Role = role });
            var capabilities = (await app.GetEntryDetailAsync(entry.Id))?.Capabilities;
            Check(capabilities is not null &&
                capabilities.CanManage == (role == FormPermissionRole.Manager) &&
                capabilities.CanEdit == (role is FormPermissionRole.Editor or FormPermissionRole.Manager) &&
                capabilities.CanViewBuilder == (role is FormPermissionRole.BuilderViewer or FormPermissionRole.Editor or FormPermissionRole.Manager) &&
                capabilities.CanViewSubmissions == (role is FormPermissionRole.Viewer or FormPermissionRole.Manager),
                $"Entry detail reflects the {role} form grant.");
        }
        privateForm.Permissions.Clear();
        Check((await app.GetEntryDetailAsync(entry.Id))?.Capabilities is { CanManage: false, CanViewBuilder: false, CanViewSubmissions: false },
            "Revoked form grants do not remain in entry detail capabilities.");
        entry.SubmittedByEmail = "other@example.test";
        Check(await app.GetEntryDetailAsync(entry.Id) is null, "A user without entry access receives no detail or capabilities.");

        users.Authenticated = false;
        var anonymous = await app.GetFormCatalogAsync();
        Check(anonymous.Forms.Count == 1 && anonymous.Forms[0].Id == publicForm.Id,
            "Anonymous users see only a published public form when the host permits public access.");

        services.AddSingleton<IPermissionEvaluator, DenySubmitEvaluator>();
        await using var restrictedProvider = services.BuildServiceProvider();
        Check((await restrictedProvider.GetRequiredService<FormsApplicationService>().GetFormCatalogAsync()).Forms.Count == 0,
            "A host that denies submission does not advertise public forms without another capability.");
        Console.WriteLine("Form catalog regressions passed.");
    }

    private static FormAggregate Form(string name, FormAccessMode mode, bool published)
    {
        var form = new FormAggregate { Name = name, Publication = { AccessMode = mode, Slug = name.Replace(' ', '-') } };
        if (published) form.Versions.Add(new FormVersionRecord());
        return form;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class CatalogUserContext : ICurrentUserContext
    {
        public Guid Id { get; } = Guid.NewGuid();
        public bool Authenticated { get; set; } = true;
        public UserProfile GetCurrentUser() => new() { UserId = Id, IsAuthenticated = Authenticated, Email = "reader@example.test" };
    }

    private sealed class DenySubmitEvaluator : IPermissionEvaluator
    {
        public bool CanManageForm(FormAggregate form, UserProfile user) => false;
        public bool CanSubmitForm(FormAggregate form, UserProfile user) => false;
        public bool CanViewEntry(FormAggregate form, EntryRecord entry, UserProfile user) => false;
    }
}
