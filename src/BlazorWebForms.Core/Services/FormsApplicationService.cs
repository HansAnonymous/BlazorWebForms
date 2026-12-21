using BlazorWebForms.Core.Abstractions;
using BlazorWebForms.Core.Models;
using Microsoft.Extensions.Logging;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BlazorWebForms.Core.Services;

public sealed partial class FormsApplicationService(
    IFormsRepository repository,
    IFormDefinitionSerializer serializer,
    IPermissionEvaluator permissionEvaluator,
    ICurrentUserContext currentUserContext,
    IEnumerable<IFormPrefillProvider> prefillProviders,
    IEnumerable<ICustomFieldHandler> customFieldHandlers,
    IEmailNotifier emailNotifier,
    IFileStorage fileStorage,
    IPdfExporter pdfExporter,
    ICoreMetadataCache metadataCache,
    IAntiAbuseGuard antiAbuseGuard,
    IOperationalTelemetry telemetry,
    IWebhookDispatcher webhookDispatcher,
    IFormulaEvaluator formulaEvaluator,
    IConditionEvaluator conditionEvaluator,
    ICaptchaValidator captchaValidator,
    IFormAnalyticsStore analyticsStore,
    ILogger<FormsApplicationService> logger,
    IEnumerable<IEntryFinalizationHandler>? finalizationHandlers = null,
    WorkflowActionDispatcher? workflowActionDispatcher = null,
    IManagementApproverResolver? managementApproverResolver = null,
    IUnpublishedUploadStore? unpublishedUploadStore = null)
{
    private const int DefaultAdminEntryPageSize = 100;

    private async Task NotifyEntryFinalizedAsync(FormAggregate form, FormDefinition definition, EntryRecord entry, CancellationToken cancellationToken)
    {
        foreach (var handler in finalizationHandlers ?? [])
        {
            try
            {
                await handler.HandleAsync(form, definition, ProtectConversation(entry), cancellationToken);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Finalization handler {Handler} failed for persisted entry {EntryId}.", handler.GetType().FullName, entry.Id);
            }
        }
    }

    public async Task SeedAsync(CancellationToken cancellationToken = default)
    {
        logger.LogInformation("Forms seed started.");
        await repository.SeedAsync(cancellationToken);
        logger.LogInformation("Forms seed completed.");
    }

    public Task<DashboardViewModel> GetDashboardAsync(CancellationToken cancellationToken = default)
        => GetDashboardAsync(includeRecentEntries: true, cancellationToken);

    public Task<DashboardViewModel> GetFormCatalogAsync(CancellationToken cancellationToken = default)
        => GetDashboardAsync(includeRecentEntries: false, cancellationToken);

    private async Task<DashboardViewModel> GetDashboardAsync(bool includeRecentEntries, CancellationToken cancellationToken)
    {
        var user = currentUserContext.GetCurrentUser();
        var forms = await repository.GetFormsAsync(cancellationToken);
        var capabilities = forms.ToDictionary(form => form.Id, form => new FormAccessCapabilities(
            permissionEvaluator.CanManageForm(form, user), permissionEvaluator.CanEditForm(form, user),
            permissionEvaluator.CanViewBuilder(form, user), permissionEvaluator.CanViewSubmissions(form, user))
        {
            CanOpenPublished = form.Versions.Count > 0 && !string.IsNullOrWhiteSpace(form.Publication.Slug) && permissionEvaluator.CanSubmitForm(form, user)
        });
        var visibleForms = forms.Where(form => capabilities[form.Id].CanManage || capabilities[form.Id].CanEdit ||
            capabilities[form.Id].CanViewBuilder || capabilities[form.Id].CanViewSubmissions ||
            (form.Publication.AccessMode == FormAccessMode.Public && capabilities[form.Id].CanOpenPublished)).ToList();
        var entries = includeRecentEntries
            ? await repository.QueryEntriesAsync(new EntryQueryOptions { Limit = 10 }, cancellationToken)
            : [];
        var formsById = forms.ToDictionary(form => form.Id);

        return new DashboardViewModel
        {
            Forms = visibleForms.OrderBy(form => form.Name).Select(form => capabilities[form.Id].CanManage ? form : new FormAggregate
            {
                Id = form.Id, Name = form.Name, Description = form.Description,
                Publication = { Slug = form.Publication.Slug, AccessMode = form.Publication.AccessMode }
            }).ToList(),
            RecentEntries = entries.Where(entry => formsById.TryGetValue(entry.FormId, out var form) && permissionEvaluator.CanViewEntry(form, entry, user))
                .OrderByDescending(entry => entry.SubmittedUtc).Select(entry => ProtectConversation(entry)).ToList(),
            CurrentUser = user,
            Capabilities = visibleForms.ToDictionary(form => form.Id, form => capabilities[form.Id])
        };
    }

    public async Task<BuilderState> GetBuilderStateAsync(Guid? formId, CancellationToken cancellationToken = default)
    {
        var user = currentUserContext.GetCurrentUser();
        var form = formId.HasValue
            ? await repository.GetFormAsync(formId.Value, cancellationToken, includeArchived: true)
            : null;

        if (form?.IsArchived == true)
        {
            throw new InvalidOperationException("Archived forms cannot be edited.");
        }

        if (form is null)
        {
            if (formId.HasValue) throw new InvalidOperationException("Form not found.");
            if (!permissionEvaluator.CanCreateForm(user)) throw new InvalidOperationException("Current user cannot create forms.");
            form = CreateEmptyForm(user);
        }

        if (!permissionEvaluator.CanViewBuilder(form, user))
        {
            throw new InvalidOperationException("Current user cannot access this form in builder.");
        }

        var canManage = permissionEvaluator.CanManageForm(form, user);
        return new BuilderState
        {
            Form = canManage ? form : RedactBuilderForm(form),
            CanManage = canManage,
            CanEdit = permissionEvaluator.CanEditForm(form, user),
            CanViewSubmissions = permissionEvaluator.CanViewSubmissions(form, user)
        };
    }

    private static FormAggregate RedactBuilderForm(FormAggregate form)
    {
        var copy = JsonSerializer.Deserialize<FormAggregate>(JsonSerializer.Serialize(form))
            ?? throw new InvalidOperationException("Unable to prepare the form for viewing.");
        copy.Permissions.Clear();
        copy.Webhooks.Clear();
        copy.Notifications.Clear();
        copy.Versions.Clear();
        copy.Publication.AccessPasswordHash = string.Empty;
        RedactAccessPassword(copy.DraftDefinition);
        return copy;
    }

    private static void RedactAccessPassword(FormDefinition definition)
    {
        if (!definition.Metadata.TryGetValue(FormSettingsMetadataKey, out var settings) || string.IsNullOrWhiteSpace(settings)) return;
        var node = System.Text.Json.Nodes.JsonNode.Parse(settings) as System.Text.Json.Nodes.JsonObject
            ?? throw new InvalidOperationException("Invalid form settings configuration.");
        foreach (var key in node.Select(property => property.Key).Where(key => key.Equals("accessPassword", StringComparison.OrdinalIgnoreCase) || key.Equals("accessPasswordHash", StringComparison.OrdinalIgnoreCase)).ToList())
            node.Remove(key);
        definition.Metadata[FormSettingsMetadataKey] = node.ToJsonString();
    }

    public async Task<IReadOnlyList<FormPermissionGrant>> GetManagePermissionsAsync(Guid formId, CancellationToken cancellationToken = default)
    {
        var user = currentUserContext.GetCurrentUser();
        var form = await repository.GetFormAsync(formId, cancellationToken)
                   ?? throw new InvalidOperationException("Form not found.");

        if (!permissionEvaluator.CanManageForm(form, user))
        {
            throw new InvalidOperationException("Current user cannot view permissions for this form.");
        }

        EnsureCreatorOwnerGrant(form, user);

        return form.Permissions
            .Where(p => p.Role is FormPermissionRole.Owner or FormPermissionRole.Manager or FormPermissionRole.Editor or FormPermissionRole.BuilderViewer or FormPermissionRole.Viewer or FormPermissionRole.SelfViewer)
            .OrderByDescending(p => p.Role == FormPermissionRole.Owner)
            .ThenBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<FormAggregate> UpsertManagePermissionAsync(Guid formId, FormPermissionGrant grant, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(grant);

        var user = currentUserContext.GetCurrentUser();
        var form = await repository.GetFormAsync(formId, cancellationToken)
                   ?? throw new InvalidOperationException("Form not found.");

        if (!permissionEvaluator.CanManageForm(form, user))
        {
            throw new InvalidOperationException("Current user cannot update permissions for this form.");
        }

        EnsureCreatorOwnerGrant(form, user);

        var normalizedScopeType = NormalizePermissionScopeType(grant.ScopeType);
        var normalizedScopeValue = (grant.ScopeValue ?? string.Empty).Trim();
        var normalizedDisplayName = (grant.DisplayName ?? string.Empty).Trim();
        var normalizedUserId = grant.UserId;

        if (normalizedScopeType.Equals("UserEmail", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(normalizedScopeValue) || !normalizedScopeValue.Contains('@'))
            {
                throw new InvalidOperationException("A valid email address is required for user permission grants.");
            }

            normalizedScopeValue = normalizedScopeValue.ToLowerInvariant();
            normalizedUserId = CreateSyntheticScopeUserId(normalizedScopeType, normalizedScopeValue);
            if (string.IsNullOrWhiteSpace(normalizedDisplayName))
            {
                normalizedDisplayName = normalizedScopeValue;
            }
        }
        else if (normalizedScopeType.Equals("Division", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(normalizedScopeValue))
            {
                throw new InvalidOperationException("Division code or name is required for division permission grants.");
            }

            normalizedScopeValue = normalizedScopeValue.Trim();
            normalizedUserId = CreateSyntheticScopeUserId(normalizedScopeType, normalizedScopeValue);
            if (string.IsNullOrWhiteSpace(normalizedDisplayName))
            {
                normalizedDisplayName = $"Division: {normalizedScopeValue}";
            }
        }
        else
        {
            if (normalizedUserId == Guid.Empty)
            {
                throw new InvalidOperationException("User id is required for this permission scope.");
            }

            if (string.IsNullOrWhiteSpace(normalizedDisplayName))
            {
                normalizedDisplayName = normalizedUserId.ToString("D");
            }
        }

        if (grant.Role is not (FormPermissionRole.Owner or FormPermissionRole.Manager or FormPermissionRole.Editor or FormPermissionRole.BuilderViewer or FormPermissionRole.Viewer or FormPermissionRole.SelfViewer))
            throw new InvalidOperationException("Invalid form sharing role.");
        if (normalizedUserId == form.OwnerUserId && (grant.Role != FormPermissionRole.Owner || !normalizedScopeType.Equals("Form", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("The form creator must remain an owner of the form.");
        var role = grant.Role;

        var existing = form.Permissions.FirstOrDefault(p => p.UserId == normalizedUserId);
        if (existing is null)
        {
            form.Permissions.Add(new FormPermissionGrant
            {
                UserId = normalizedUserId,
                DisplayName = normalizedDisplayName,
                Role = role,
                ScopeType = normalizedScopeType,
                ScopeValue = normalizedScopeValue
            });
        }
        else
        {
            existing.DisplayName = normalizedDisplayName;
            existing.Role = role;
            existing.ScopeType = normalizedScopeType;
            existing.ScopeValue = normalizedScopeValue;
        }

        form.UpdatedUtc = DateTimeOffset.UtcNow;
        await repository.SaveFormAsync(form, cancellationToken);
        metadataCache.InvalidateForms();
        return form;
    }

    public async Task<FormAggregate> RemoveManagePermissionAsync(Guid formId, Guid permissionUserId, CancellationToken cancellationToken = default)
    {
        if (permissionUserId == Guid.Empty)
        {
            throw new InvalidOperationException("Permission key is required.");
        }

        var user = currentUserContext.GetCurrentUser();
        var form = await repository.GetFormAsync(formId, cancellationToken)
                   ?? throw new InvalidOperationException("Form not found.");

        if (!permissionEvaluator.CanManageForm(form, user))
        {
            throw new InvalidOperationException("Current user cannot update permissions for this form.");
        }

        EnsureCreatorOwnerGrant(form, user);

        var target = form.Permissions.FirstOrDefault(p => p.UserId == permissionUserId);
        if (target is null)
        {
            return form;
        }

        if (target.UserId == form.OwnerUserId && target.Role == FormPermissionRole.Owner)
        {
            throw new InvalidOperationException("The form creator owner permission cannot be removed.");
        }

        form.Permissions.Remove(target);
        form.UpdatedUtc = DateTimeOffset.UtcNow;
        await repository.SaveFormAsync(form, cancellationToken);
        metadataCache.InvalidateForms();
        return form;
    }

    public async Task<FormAggregate> SaveDraftAsync(SaveDraftRequest request, CancellationToken cancellationToken = default)
    {
        var user = currentUserContext.GetCurrentUser();
        var form = request.FormId.HasValue
            ? await repository.GetFormAsync(request.FormId.Value, cancellationToken, includeArchived: true)
            : null;

        if (form?.IsArchived == true)
        {
            throw new InvalidOperationException("Archived forms cannot be edited.");
        }

        if (form is null)
        {
            if (!permissionEvaluator.CanCreateForm(user)) throw new InvalidOperationException("Current user cannot create forms.");
            form = CreateEmptyForm(user);
        }

        if (!permissionEvaluator.CanEditForm(form, user))
        {
            throw new InvalidOperationException("Current user cannot edit this form.");
        }

        if (!permissionEvaluator.CanManageForm(form, user))
        {
            SanitizeAndValidateBranding(request.Definition.Branding);
            ValidateLocalizationPayload(request.Definition);
            request.Definition.Metadata = new Dictionary<string, string>(form.DraftDefinition.Metadata, StringComparer.OrdinalIgnoreCase);
            form.Name = request.Name;
            form.Description = request.Description;
            form.DraftDefinition = request.Definition;
            form.UpdatedUtc = DateTimeOffset.UtcNow;
            await repository.SaveFormAsync(form, cancellationToken);
            metadataCache.InvalidateForms();
            return RedactBuilderForm(form);
        }

        form.Name = request.Name;
        form.Description = request.Description;
        form.Key = request.Slug;
        form.Publication.Slug = request.Slug;
        form.Publication.AccessMode = request.AccessMode;
        form.Publication.EditMode = request.EditMode;
        form.Publication.OpenUtc = request.OpenUtc;
        form.Publication.CloseUtc = request.CloseUtc;
        form.Publication.NotYetOpenMessage = request.NotYetOpenMessage;
        form.Publication.ClosedMessage = request.ClosedMessage;
        form.Publication.MaxSubmissions = request.MaxSubmissions;
        form.Publication.CapReachedMessage = request.CapReachedMessage;
        form.Publication.ConfirmationMessage = request.ConfirmationMessage;
        form.Publication.ConfirmationRedirectUrl = request.ConfirmationRedirectUrl;
        form.Publication.RequireCaptcha = request.RequireCaptcha;
        form.Publication.AutoSaveIntervalSeconds = request.AutoSaveIntervalSeconds;
        if (request.AccessPasswordPlainText is not null)
        {
            if (!string.IsNullOrWhiteSpace(request.AccessPasswordPlainText))
            {
                form.Publication.AccessPasswordHash = HashAccessPassword(request.AccessPasswordPlainText);
            }
            else if (request.FormId.HasValue)
            {
                // Explicit empty string clears the password
                form.Publication.AccessPasswordHash = string.Empty;
            }
        }
        SanitizeAndValidateBranding(request.Definition.Branding);
        ValidateLocalizationPayload(request.Definition);
        NormalizeMetadataPassword(request.Definition);
        form.DraftDefinition = request.Definition;
        form.UpdatedUtc = DateTimeOffset.UtcNow;
        form.Notifications.Clear();
        foreach (var n in request.NotificationEmails.Where(em => !string.IsNullOrWhiteSpace(em))
            .Distinct(StringComparer.OrdinalIgnoreCase))
            form.Notifications.Add(new FormNotificationRule { Email = n.Trim() });

        form.Webhooks.Clear();
        foreach (var w in request.Webhooks.Where(w => !string.IsNullOrWhiteSpace(w.Url)))
            form.Webhooks.Add(w);

        form.Permissions.Clear();
        foreach (var permission in request.Permissions
            .Select(NormalizeDraftPermissionGrant)
            .Where(p => p.UserId != Guid.Empty)
            .GroupBy(p => p.UserId)
            .Select(g => g.First()))
        {
            form.Permissions.Add(permission);
        }

        EnsureCreatorOwnerGrant(form, user);

        await repository.SaveFormAsync(form, cancellationToken);
        logger.LogInformation("Form draft saved for FormId {FormId} by UserId {UserId}.", form.Id, user.UserId);
        metadataCache.InvalidateForms();
        return form;
    }

    public async Task<FormVersionRecord> PublishAsync(Guid formId, CancellationToken cancellationToken = default)
    {
        var form = await repository.GetFormAsync(formId, cancellationToken, includeArchived: true)
                   ?? throw new InvalidOperationException("Form not found.");
        var user = currentUserContext.GetCurrentUser();

        if (!permissionEvaluator.CanManageForm(form, user))
        {
            throw new InvalidOperationException("Current user cannot publish this form.");
        }

        if (form.IsArchived)
        {
            throw new InvalidOperationException("Archived forms cannot be published.");
        }

        NormalizeMetadataPassword(form.DraftDefinition);
        ValidateDefinitionForPublish(form.DraftDefinition);

        var nextVersion = form.Versions.Count == 0 ? 1 : form.Versions.Max(v => v.VersionNumber) + 1;
        var version = new FormVersionRecord
        {
            VersionNumber = nextVersion,
            DefinitionJson = serializer.Serialize(form.DraftDefinition),
            CreatedUtc = DateTimeOffset.UtcNow
        };

        form.Versions.Add(version);
        form.UpdatedUtc = DateTimeOffset.UtcNow;

        await repository.SaveFormAsync(form, cancellationToken);
        logger.LogInformation("Form published for FormId {FormId} with Version {VersionNumber} by UserId {UserId}.", form.Id, version.VersionNumber, user.UserId);
        metadataCache.InvalidateForms();
        return version;
    }

    public async Task ArchiveFormAsync(Guid formId, CancellationToken cancellationToken = default)
    {
        var user = currentUserContext.GetCurrentUser();
        var form = await repository.GetFormAsync(formId, cancellationToken, includeArchived: true)
                   ?? throw new InvalidOperationException("Form not found.");

        if (!permissionEvaluator.CanManageForm(form, user))
        {
            throw new InvalidOperationException("Current user cannot archive this form.");
        }

        if (form.IsArchived)
        {
            throw new InvalidOperationException("Form is already archived.");
        }

        var archivedUtc = DateTimeOffset.UtcNow;
        await repository.ArchiveFormAsync(formId, user.UserId, archivedUtc, cancellationToken);
        metadataCache.InvalidateForms();
        logger.LogInformation("Form archived for FormId {FormId} by UserId {UserId}.", formId, user.UserId);
    }

    public async Task RestoreFormAsync(Guid formId, CancellationToken cancellationToken = default)
    {
        var user = currentUserContext.GetCurrentUser();
        var form = await repository.GetFormAsync(formId, cancellationToken, includeArchived: true)
                   ?? throw new InvalidOperationException("Form not found.");

        if (!permissionEvaluator.CanManageForm(form, user))
        {
            throw new InvalidOperationException("Current user cannot restore this form.");
        }

        if (!form.IsArchived)
        {
            throw new InvalidOperationException("Form is not archived.");
        }

        await repository.RestoreFormAsync(formId, cancellationToken);
        metadataCache.InvalidateForms();
        logger.LogInformation("Form restored for FormId {FormId} by UserId {UserId}.", formId, user.UserId);
    }

    public async Task DeleteFormAsync(Guid formId, CancellationToken cancellationToken = default)
    {
        var user = currentUserContext.GetCurrentUser();
        var form = await repository.GetFormAsync(formId, cancellationToken, includeArchived: true)
                   ?? throw new InvalidOperationException("Form not found.");

        if (!permissionEvaluator.CanManageForm(form, user))
        {
            throw new InvalidOperationException("Current user cannot delete this form.");
        }

        // A stored path may also be held by an in-flight draft or submission.
        await repository.DeleteFormAsync(formId, cancellationToken);

        metadataCache.InvalidateForms();
        logger.LogInformation("Form deleted for FormId {FormId} by UserId {UserId}.", formId, user.UserId);
    }

    public async Task<PublishedFormViewModel?> GetPublishedFormAsync(string slug, CancellationToken cancellationToken = default)
    {
        var form = await repository.GetFormBySlugAsync(slug, cancellationToken);
        if (form is null || form.Versions.Count == 0)
        {
            return null;
        }

        var now = DateTimeOffset.UtcNow;
        var version = form.Versions.OrderByDescending(v => v.VersionNumber).First();
        var definition = serializer.Deserialize(version.DefinitionJson);

        // Scheduling and access-cap checks
        string? blockReason = null;
        if (form.Publication.OpenUtc.HasValue && now < form.Publication.OpenUtc.Value)
        {
            blockReason = !string.IsNullOrWhiteSpace(form.Publication.NotYetOpenMessage)
                ? form.Publication.NotYetOpenMessage
                : $"This form opens on {form.Publication.OpenUtc.Value:f} UTC.";
        }
        else if (form.Publication.CloseUtc.HasValue && now > form.Publication.CloseUtc.Value)
        {
            blockReason = !string.IsNullOrWhiteSpace(form.Publication.ClosedMessage)
                ? form.Publication.ClosedMessage
                : "This form is no longer accepting submissions.";
        }
        else if (form.Publication.MaxSubmissions.HasValue)
        {
            var submissionCount = await repository.QueryEntriesAsync(new EntryQueryOptions
            {
                FormId = form.Id,
                Statuses = [EntryStatus.Submitted, EntryStatus.NeedsApproval, EntryStatus.Approved, EntryStatus.Rejected],
                Limit = form.Publication.MaxSubmissions.Value + 1
            }, cancellationToken);
            if (submissionCount.Count >= form.Publication.MaxSubmissions.Value)
            {
                blockReason = !string.IsNullOrWhiteSpace(form.Publication.CapReachedMessage)
                    ? form.Publication.CapReachedMessage
                    : "This form has reached its maximum number of responses.";
            }
        }

        var requiresPassword = ReadSubmissionSettings(definition)?.PasswordProtected == true || !string.IsNullOrEmpty(form.Publication.AccessPasswordHash);
        var user = currentUserContext.GetCurrentUser();
        var canSubmit = permissionEvaluator.CanSubmitForm(form, user);
        RedactAccessPassword(definition);
        var viewModel = new PublishedFormViewModel
        {
            Form = new FormAggregate { Id = form.Id, Name = form.Name, Description = form.Description, Publication = { Slug = form.Publication.Slug, AccessMode = form.Publication.AccessMode } },
            Version = new FormVersionRecord { Id = version.Id, VersionNumber = version.VersionNumber, CreatedUtc = version.CreatedUtc, DefinitionJson = serializer.Serialize(definition) },
            Definition = definition,
            CanSubmit = canSubmit,
            RequiresPassword = requiresPassword,
            Capabilities = new FormAccessCapabilities(permissionEvaluator.CanManageForm(form, user), permissionEvaluator.CanEditForm(form, user), permissionEvaluator.CanViewBuilder(form, user), permissionEvaluator.CanViewSubmissions(form, user))
            {
                CanOpenPublished = canSubmit && !string.IsNullOrWhiteSpace(form.Publication.Slug)
            },
            IsAcceptingSubmissions = blockReason is null,
            AccessBlockReason = blockReason
        };

        await analyticsStore.TrackViewAsync(form.Id, cancellationToken);
        return viewModel;
    }

    public async Task<bool> VerifyPublishedFormPasswordAsync(Guid formId, string password, CancellationToken cancellationToken = default)
    {
        var form = await repository.GetFormAsync(formId, cancellationToken) ?? throw new InvalidOperationException("Form not found.");
        if (!permissionEvaluator.CanSubmitForm(form, currentUserContext.GetCurrentUser()))
            throw new InvalidOperationException("Current user cannot access this form.");
        var version = form.Versions.OrderByDescending(v => v.VersionNumber).FirstOrDefault()
            ?? throw new InvalidOperationException("Form has not been published.");
        var settings = ReadSubmissionSettings(serializer.Deserialize(version.DefinitionJson));
        return VerifyMetadataPassword(settings, password) &&
            (string.IsNullOrEmpty(form.Publication.AccessPasswordHash) || (!string.IsNullOrEmpty(password) && VerifyAccessPassword(password, form.Publication.AccessPasswordHash)));
    }

    public async Task<Dictionary<string, string?>> ResolvePrefillAnswersAsync(
        FormDefinition definition,
        IReadOnlyDictionary<string, string?>? existingAnswers = null,
        string? employeeEmail = null,
        CancellationToken cancellationToken = default)
    {
        return await ResolvePrefillAnswersCoreAsync(definition, existingAnswers, employeeEmail, includeClaimProviders: true, cancellationToken);
    }

    /// <summary>
    /// Resolves arbitrary prefill sources that are not bound to a single field (for example, several
    /// tokens embedded in one templated question). Results are keyed by the caller-supplied keys;
    /// sources that cannot be resolved are omitted.
    /// </summary>
    public async Task<Dictionary<string, string?>> ResolvePrefillSourcesAsync(
        FormDefinition definition,
        IReadOnlyDictionary<string, FormFieldPrefillDefinition> sources,
        IReadOnlyDictionary<string, string?>? existingAnswers = null,
        string? employeeEmail = null,
        CancellationToken cancellationToken = default)
    {
        var results = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (sources.Count == 0)
        {
            return results;
        }

        var user = currentUserContext.GetCurrentUser();
        var answers = existingAnswers ?? new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, prefill) in sources)
        {
            if (string.IsNullOrWhiteSpace(key) || prefill is null || prefill.Source == PrefillSourceKind.None)
            {
                continue;
            }

            var syntheticField = new FormFieldDefinition { Id = key, Kind = FormFieldKind.Text, Prefill = prefill };
            var value = await ResolvePrefillValueAsync(definition, syntheticField, user, answers, employeeEmail, includeClaimProviders: true, cancellationToken);
            if (!string.IsNullOrWhiteSpace(value))
            {
                results[key] = value;
            }
        }

        return results;
    }

    private static void EnsureAcceptsResponses(FormDefinition definition)
    {
        if (definition.FormType == FormType.Guide)
        {
            throw new InvalidOperationException("Instructional guides do not accept drafts or submissions.");
        }
    }

    public async Task<EntryRecord> CreateManagerPrefilledDraftAsync(Guid formId, ManagerPrefillDraftRequest request, CancellationToken cancellationToken = default)
    {
        var form = await repository.GetFormAsync(formId, cancellationToken)
                   ?? throw new InvalidOperationException("Form not found.");
        var manager = currentUserContext.GetCurrentUser();

        if (!permissionEvaluator.CanManageForm(form, manager))
        {
            throw new InvalidOperationException("Current user cannot prefill drafts for this form.");
        }

        if (string.IsNullOrWhiteSpace(request.SubmitterEmail))
        {
            throw new InvalidOperationException("Submitter email is required for manager-prefilled drafts.");
        }

        var version = form.Versions.OrderByDescending(v => v.VersionNumber).FirstOrDefault()
                      ?? throw new InvalidOperationException("Form has not been published.");
        var definition = serializer.Deserialize(version.DefinitionJson);
        EnsureAcceptsResponses(definition);
        var answers = await ResolvePrefillAnswersCoreAsync(
            definition,
            request.Answers,
            request.SubmitterEmail.Trim(),
            includeClaimProviders: false,
            cancellationToken);

        StripReservedMetadata(answers);
        if (IsTemplatedFormEnabled(definition))
        {
            var steps = GetHandoffSteps(definition);
            answers[TemplatedInitiatorEmailKey] = request.SubmitterEmail.Trim();
            answers[TemplatedInitiatorNameKey] = string.IsNullOrWhiteSpace(request.SubmitterName) ? request.SubmitterEmail.Trim() : request.SubmitterName.Trim();
            if (steps.Count > 0)
            {
                answers[HandoffStepIdKey] = steps[0];
                SetStageAssignment(answers, steps[0], request.SubmitterEmail.Trim(), answers[TemplatedInitiatorNameKey]);
            }
        }

        var entry = new EntryRecord
        {
            FormId = form.Id,
            FormVersionId = version.Id,
            SubmittedBy = string.IsNullOrWhiteSpace(request.SubmitterName) ? request.SubmitterEmail.Trim() : request.SubmitterName.Trim(),
            SubmittedByEmail = request.SubmitterEmail.Trim(),
            SubmittedUtc = DateTimeOffset.UtcNow,
            Status = EntryStatus.Draft,
            Answers = answers
        };
        var revisionNumber = entry.Revisions.Count + 1;
        RejectReservedFileFields(request.Files);
        entry.Files = EntryFileMapper.MapFiles(request.Files, manager.UserId, manager.Email, revisionNumber);
        EntryFileMapper.ApplyFileAnswers(entry.Answers, request.Files);
        entry.SearchIndex = SearchIndexBuilder.Build(definition, entry.Answers);
        entry.ApprovalSteps = request.Approvers
            .Where(approver => !string.IsNullOrWhiteSpace(approver.Email))
            .Select((approver, index) => new ApprovalStepRecord
            {
                Order = index + 1,
                ApproverId = approver.Id,
                ApproverName = !string.IsNullOrEmpty(approver.DisplayName) ? approver.DisplayName : approver.Name,
                ApproverEmail = approver.Email
            })
            .ToList();
        entry.Revisions.Add(new EntryRevisionRecord
        {
            RevisionNumber = revisionNumber,
            EditedBy = manager.DisplayName,
            EditedUtc = entry.SubmittedUtc,
            Answers = new Dictionary<string, string?>(entry.Answers, StringComparer.OrdinalIgnoreCase)
        });

        await repository.SaveEntryAsync(entry, cancellationToken);
        metadataCache.InvalidateForms();
        return entry;
    }

    public async Task<EntryRecord> SubmitEntryAsync(Guid formId, SubmitEntryRequest request, CancellationToken cancellationToken = default) =>
        (await SubmitEntryWithResultAsync(formId, request, cancellationToken)).Entry;

    public async Task<FormSubmissionResult> SubmitEntryWithResultAsync(Guid formId, SubmitEntryRequest request, CancellationToken cancellationToken = default)
    {
        var form = await repository.GetFormAsync(formId, cancellationToken)
                   ?? throw new InvalidOperationException("Form not found.");
        var user = currentUserContext.GetCurrentUser();

        if (!permissionEvaluator.CanSubmitForm(form, user))
        {
            throw new InvalidOperationException("Current user cannot submit this form.");
        }

        // ── Access guards ────────────────────────────────────────────────────
        var now = DateTimeOffset.UtcNow;
        if (form.Publication.OpenUtc.HasValue && now < form.Publication.OpenUtc.Value)
        {
            throw new InvalidOperationException(
                !string.IsNullOrWhiteSpace(form.Publication.NotYetOpenMessage)
                    ? form.Publication.NotYetOpenMessage
                    : "This form is not yet open for submissions.");
        }
        if (form.Publication.CloseUtc.HasValue && now > form.Publication.CloseUtc.Value)
        {
            throw new InvalidOperationException(
                !string.IsNullOrWhiteSpace(form.Publication.ClosedMessage)
                    ? form.Publication.ClosedMessage
                    : "This form is closed.");
        }
        // ── Password check ───────────────────────────────────────────────────
        if (!string.IsNullOrWhiteSpace(form.Publication.AccessPasswordHash))
        {
            if (string.IsNullOrWhiteSpace(request.AccessPassword))
            {
                throw new InvalidOperationException("An access password is required to submit this form.");
            }
            var supplied = request.AccessPassword;
            if (!VerifyAccessPassword(supplied, form.Publication.AccessPasswordHash))
            {
                throw new InvalidOperationException("Incorrect access password.");
            }
        }

        // ── CAPTCHA ──────────────────────────────────────────────────────────
        if (form.Publication.RequireCaptcha)
        {
            var captchaToken = request.CaptchaToken ?? string.Empty;
            var captchaValid = await captchaValidator.ValidateAsync(captchaToken, cancellationToken);
            if (!captchaValid)
            {
                throw new InvalidOperationException("CAPTCHA validation failed. Please try again.");
            }
        }

        var version = form.Versions.OrderByDescending(v => v.VersionNumber).FirstOrDefault()
                      ?? throw new InvalidOperationException("Form has not been published.");

        var definition = serializer.Deserialize(version.DefinitionJson);
        EnsureAcceptsResponses(definition);
        var submissionGuard = CreateSubmissionGuard(form, version, definition, request, user);
        var templatedEnabled = IsTemplatedFormEnabled(definition);

        EntryRecord? draft = null;
        if (request.DraftEntryId.HasValue)
        {
            EnsureWorkflowIdentity(user);
            draft = await repository.GetEntryAsync(request.DraftEntryId.Value, cancellationToken);
            if (draft is null || draft.FormId != formId || draft.Status != EntryStatus.Draft ||
                !string.Equals(draft.SubmittedByEmail, user.Email, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Draft submission was not found for current user.");
            }
        }

        var steps = templatedEnabled ? GetHandoffSteps(definition) : [];
        if (draft is not null)
        {
            EnsureWorkflowIdentity(user);
            EnsureDraftVersion(draft, version);
            if (!templatedEnabled && HasWorkflowMetadata(draft.Answers)) throw new InvalidOperationException("The draft's handoff workflow is no longer available.");
        }
        RejectReservedFileFields(request.Files);
        var expectedToken = draft?.ConcurrencyToken?.ToArray();
        if (draft is not null && (expectedToken is null || expectedToken.Length == 0))
            throw new InvalidOperationException("The draft has no concurrency token. Reload and retry.");
        if (draft is not null) EnforceRetainedWorkflowData(definition, draft, request.Answers, request.Files);
        var normalizedAnswers = draft is not null || templatedEnabled ? MergeAnswers(draft?.Answers, request.Answers) : new Dictionary<string, string?>(request.Answers, StringComparer.OrdinalIgnoreCase);
        if (templatedEnabled)
        {
            EnsureWorkflowIdentity(user);
            RestoreReservedMetadata(draft?.Answers, normalizedAnswers);
            EnsureTemplatedInitiatorMetadata(normalizedAnswers, user);
            EntryFileMapper.ApplyFileAnswers(normalizedAnswers, request.Files);
            ApplyFormulaFields(definition, normalizedAnswers);
            var actorRole = steps.Count > 0 ? ResolveHandoffStep(steps, draft?.Answers) : ResolveTemplatedActorRole(user, normalizedAnswers, draft?.Answers);
            if (steps.Count > 0)
            {
                if (draft is null || GetNextActiveHandoffStep(definition, steps, actorRole, normalizedAnswers) is not null)
                    throw new InvalidOperationException("Only the final active handoff step can submit this form.");
                EnsurePriorActiveHandoffStages(definition, steps, actorRole, normalizedAnswers);
                normalizedAnswers[HandoffStepIdKey] = actorRole;
                EnsureRequiredHandoffFields(definition, steps, actorRole, normalizedAnswers);
            }
            else
            {
                var recipientEmail = ResolveTemplatedMetadataValue(normalizedAnswers, draft?.Answers, TemplatedRecipientEmailKey);
                if (draft is null || string.IsNullOrWhiteSpace(recipientEmail) || !string.Equals(recipientEmail, user.Email, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Only the handoff recipient can submit this templated form.");
                EnsureRequiredHandoffFields(definition, steps, "Initiator", normalizedAnswers);
                ValidateDurationAnswers(definition, normalizedAnswers, "Initiator", steps);
                ValidateSelectAnswers(definition, normalizedAnswers, "Initiator", steps);
            }
            EnforceTemplatedFieldPermissions(definition, actorRole, steps, normalizedAnswers, draft?.Answers, request.Files);
            EnforceFileRemovalPermissions(definition, actorRole, steps, request.Answers, draft?.Files);
        }
        else
        {
            StripReservedMetadata(normalizedAnswers);
        }

        if (templatedEnabled && steps.Count > 0)
        {
            ValidateDurationAnswers(definition, normalizedAnswers, ResolveHandoffStep(steps, draft?.Answers), steps);
            ValidateSelectAnswers(definition, normalizedAnswers, ResolveHandoffStep(steps, draft?.Answers), steps);
        }
        else
        {
            ValidateDurationAnswers(definition, normalizedAnswers);
            ValidateSelectAnswers(definition, normalizedAnswers);
        }

        var answersChanged = draft is not null &&
            (!AnswerSetsEqual(draft.Answers, normalizedAnswers) || SubmittedFilesChanged(draft.Files, request.Files, request.Answers));
        var previousApprovalSteps = draft?.ApprovalSteps.ToList() ?? [];
        var entry = draft ?? new EntryRecord
        {
            FormId = form.Id,
            FormVersionId = version.Id,
            SubmittedBy = user.DisplayName,
            SubmittedByEmail = user.Email,
            SubmittedUtc = DateTimeOffset.UtcNow,
            Answers = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        };

        entry.FormVersionId = version.Id;
        entry.SubmittedBy = user.DisplayName;
        entry.SubmittedByEmail = user.Email;
        entry.SubmittedUtc = DateTimeOffset.UtcNow;
        entry.StartedUtc = request.StartedUtc ?? entry.StartedUtc;
        entry.Answers = new Dictionary<string, string?>(normalizedAnswers, StringComparer.OrdinalIgnoreCase);

        // ── Formula / calculated fields ──────────────────────────────────────
        ApplyFormulaFields(definition, entry.Answers);

        var approvalSteps = await BuildApprovalStepsAsync(request, definition, entry.Answers, user, cancellationToken);
        var preSubmissionSteps = approvalSteps.Where(step => step.IsPreSubmission).ToList();
        PreserveApprovalDecisions(preSubmissionSteps, previousApprovalSteps, answersChanged);
        if (preSubmissionSteps.Any(step => step.Status != ApprovalStepStatus.Approved))
        {
            entry.ApprovalSteps = preSubmissionSteps;
            entry.Status = EntryStatus.NeedsApproval;
        }
        else
        {
            entry.ApprovalSteps = preSubmissionSteps.Concat(approvalSteps.Where(step => !step.IsPreSubmission)).ToList();
            entry.Status = entry.ApprovalSteps.Any(step => !step.IsPreSubmission)
                ? EntryStatus.NeedsApproval
                : EntryStatus.Submitted;
        }
        var revisionNumber = entry.Revisions.Count + 1;

        entry.SearchIndex = SearchIndexBuilder.Build(definition, entry.Answers);
        entry.Files = draft is not null || templatedEnabled ? MergeFiles(draft?.Files, request.Files, request.Answers, user, revisionNumber) : EntryFileMapper.MapFiles(request.Files, user.UserId, user.Email, revisionNumber);
        EntryFileMapper.ApplyFileAnswers(entry.Answers, request.Files);

        entry.Revisions.Add(new EntryRevisionRecord
        {
            RevisionNumber = revisionNumber,
            EditedBy = user.DisplayName,
            EditedUtc = entry.SubmittedUtc,
            Answers = new Dictionary<string, string?>(entry.Answers, StringComparer.OrdinalIgnoreCase)
        });

        // ── Approval steps — with calculated routing ─────────────────────────

        // ── Quiz / scoring ───────────────────────────────────────────────────
        if (definition.IsQuizMode)
        {
            entry.Score = ComputeQuizScore(definition, entry.Answers);
            entry.QuizPassed = definition.PassScore.HasValue ? entry.Score >= definition.PassScore.Value : null;
        }

        if (entry.Status == EntryStatus.NeedsApproval && entry.ApprovalSteps.All(step => step.IsPreSubmission))
        {
            await repository.SaveSubmissionIfAllowedAsync(entry, expectedToken, submissionGuard, cancellationToken);
            metadataCache.InvalidateForms();
            await NotifyPendingApproverAssignmentsAsync(form, entry, cancellationToken);
            return new FormSubmissionResult
            {
                Entry = ProtectConversation(entry),
                Score = entry.Score,
                QuizPassed = entry.QuizPassed,
                ConfirmationMessage = form.Publication.ConfirmationMessage,
                ConfirmationRedirectUrl = form.Publication.ConfirmationRedirectUrl
            };
        }

        await repository.SaveSubmissionIfAllowedAsync(entry, expectedToken, submissionGuard, cancellationToken);
        metadataCache.InvalidateForms();
        if (entry.Status == EntryStatus.Submitted)
            await NotifyEntryFinalizedAsync(form, definition, entry, cancellationToken);
        await emailNotifier.NotifyManagersAsync(form, entry, cancellationToken);
        await NotifyPendingApproverAssignmentsAsync(form, entry, cancellationToken);
        await webhookDispatcher.DispatchAsync(form, WebhookTriggerEvent.EntrySubmitted, ProtectConversation(entry), cancellationToken);

        var completionTime = entry.StartedUtc.HasValue
            ? (TimeSpan?)(entry.SubmittedUtc - entry.StartedUtc.Value)
            : null;
        await analyticsStore.TrackSubmissionAsync(form.Id, completionTime, cancellationToken);

        return new FormSubmissionResult
        {
            Entry = ProtectConversation(entry),
            Score = entry.Score,
            QuizPassed = entry.QuizPassed,
            ConfirmationMessage = form.Publication.ConfirmationMessage,
            ConfirmationRedirectUrl = form.Publication.ConfirmationRedirectUrl
        };
    }

    public async Task<EntryRecord> SaveDraftSubmissionAsync(Guid formId, SaveDraftSubmissionRequest request, CancellationToken cancellationToken = default)
    {
        var form = await repository.GetFormAsync(formId, cancellationToken)
                   ?? throw new InvalidOperationException("Form not found.");
        var user = currentUserContext.GetCurrentUser();

        if (!permissionEvaluator.CanSubmitForm(form, user))
        {
            throw new InvalidOperationException("Current user cannot save draft submissions for this form.");
        }
        EnsureWorkflowIdentity(user);

        if (request.StartNew && request.DraftEntryId.HasValue)
            throw new InvalidOperationException("A new draft cannot specify an existing draft ID.");

        EntryRecord? entry;
        if (request.DraftEntryId.HasValue)
        {
            entry = await repository.GetEntryAsync(request.DraftEntryId.Value, cancellationToken)
                    ?? throw new InvalidOperationException("Draft submission not found.");
            if (entry.FormId != formId || entry.Status != EntryStatus.Draft ||
                !string.Equals(entry.SubmittedByEmail, user.Email, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Draft submission is not accessible to current user.");
            }
        }
        else
        {
            entry = request.StartNew ? null : await repository.GetDraftEntryAsync(formId, user.Email, cancellationToken);
        }

        var version = form.Versions.OrderByDescending(v => v.VersionNumber).FirstOrDefault()
                      ?? throw new InvalidOperationException("Form has not been published.");
        if (request.ExpectedFormVersionId.HasValue && request.ExpectedFormVersionId != version.Id)
            throw new InvalidOperationException("The form was published again. Reload and try again.");

        var definition = serializer.Deserialize(version.DefinitionJson);
        EnsureAcceptsResponses(definition);

        var isNewEntry = entry is null;
        entry ??= new EntryRecord
        {
            FormId = form.Id,
            FormVersionId = version.Id,
            SubmittedBy = user.DisplayName,
            SubmittedByEmail = user.Email,
            SubmittedUtc = DateTimeOffset.UtcNow,
            Answers = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase),
            Status = EntryStatus.Draft
        };

        var templatedEnabled = IsTemplatedFormEnabled(definition);

        var steps = templatedEnabled ? GetHandoffSteps(definition) : [];
        if (!isNewEntry)
        {
            EnsureWorkflowIdentity(user);
            EnsureDraftVersion(entry, version);
            if (!templatedEnabled && HasWorkflowMetadata(entry.Answers)) throw new InvalidOperationException("The draft's handoff workflow is no longer available.");
        }
        RejectReservedFileFields(request.Files);
        var expectedToken = isNewEntry ? null : entry.ConcurrencyToken?.ToArray();
        if (!isNewEntry) EnforceRetainedWorkflowData(definition, entry, request.Answers, request.Files);
        var normalizedAnswers = !isNewEntry || templatedEnabled ? MergeAnswers(entry.Answers, request.Answers) : new Dictionary<string, string?>(request.Answers, StringComparer.OrdinalIgnoreCase);
        if (templatedEnabled)
        {
            EnsureWorkflowIdentity(user);
            RestoreReservedMetadata(isNewEntry ? null : entry.Answers, normalizedAnswers);
            EnsureTemplatedInitiatorMetadata(normalizedAnswers, user);
            EntryFileMapper.ApplyFileAnswers(normalizedAnswers, request.Files);
            ApplyFormulaFields(definition, normalizedAnswers);
            var actorRole = steps.Count > 0 ? ResolveHandoffStep(steps, isNewEntry ? null : entry.Answers) : ResolveTemplatedActorRole(user, normalizedAnswers, entry.Answers);
            if (steps.Count > 0)
            {
                normalizedAnswers[HandoffStepIdKey] = actorRole;
                if (isNewEntry || !normalizedAnswers.ContainsKey(StageAssignmentEmailKey(actorRole)))
                    SetStageAssignment(normalizedAnswers, actorRole, user.Email, user.DisplayName);
                if (!normalizedAnswers.ContainsKey(StageAssignmentEmailKey(steps[0])) && normalizedAnswers.TryGetValue(TemplatedInitiatorEmailKey, out var initiatorEmail))
                    SetStageAssignment(normalizedAnswers, steps[0], initiatorEmail, normalizedAnswers.GetValueOrDefault(TemplatedInitiatorNameKey));
            }
            EnforceTemplatedFieldPermissions(definition, actorRole, steps, normalizedAnswers, isNewEntry ? null : entry.Answers, request.Files);
            EnforceFileRemovalPermissions(definition, actorRole, steps, request.Answers, isNewEntry ? null : entry.Files);
        }
        else
        {
            StripReservedMetadata(normalizedAnswers);
        }

        var answersChanged = !isNewEntry &&
            (!AnswerSetsEqual(entry.Answers, normalizedAnswers) || SubmittedFilesChanged(entry.Files, request.Files, request.Answers));
        var previousApprovalSteps = entry.ApprovalSteps.ToList();
        entry.FormVersionId = version.Id;
        entry.SubmittedBy = user.DisplayName;
        entry.SubmittedByEmail = user.Email;
        entry.SubmittedUtc = DateTimeOffset.UtcNow;
        entry.Status = EntryStatus.Draft;
        entry.Answers = new Dictionary<string, string?>(normalizedAnswers, StringComparer.OrdinalIgnoreCase);
        entry.SearchIndex = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var revisionNumber = entry.Revisions.Count + 1;

        entry.Files = !isNewEntry || templatedEnabled ? MergeFiles(entry.Files, request.Files, request.Answers, user, revisionNumber) : EntryFileMapper.MapFiles(request.Files, user.UserId, user.Email, revisionNumber);
        EntryFileMapper.ApplyFileAnswers(entry.Answers, request.Files);

        if (templatedEnabled) ApplyFormulaFields(definition, entry.Answers);
        entry.SearchIndex = SearchIndexBuilder.Build(definition, entry.Answers);

        var draftApprovalSteps = (await BuildApprovalStepsAsync(new SubmitEntryRequest { Approvers = request.Approvers }, definition, entry.Answers, user, cancellationToken, allowUnassignedStage: true))
            .Where(step => step.IsPreSubmission)
            .ToList();
        PreserveApprovalDecisions(draftApprovalSteps, previousApprovalSteps, answersChanged);
        entry.ApprovalSteps = draftApprovalSteps;

        entry.Revisions.Add(new EntryRevisionRecord
        {
            RevisionNumber = revisionNumber,
            EditedBy = user.DisplayName,
            EditedUtc = entry.SubmittedUtc,
            Answers = new Dictionary<string, string?>(entry.Answers, StringComparer.OrdinalIgnoreCase)
        });

        if (!isNewEntry) await SaveWorkflowDraftAsync(entry, expectedToken, cancellationToken);
        else await repository.SaveEntryAsync(entry, cancellationToken);
        metadataCache.InvalidateForms();
        if (entry.ApprovalSteps.Count > 0)
        {
            await NotifyPendingApproverAssignmentsAsync(form, entry, cancellationToken);
        }
        return ProtectConversation(entry);
    }

    public async Task<EntryRecord> TransferDraftSubmissionAsync(Guid formId, TransferDraftSubmissionRequest request, CancellationToken cancellationToken = default) =>
        (await TransferDraftSubmissionWithResultAsync(formId, request, cancellationToken)).Draft;

    public async Task<DraftTransferResult> TransferDraftSubmissionWithResultAsync(Guid formId, TransferDraftSubmissionRequest request, CancellationToken cancellationToken = default)
    {
        var form = await repository.GetFormAsync(formId, cancellationToken)
                   ?? throw new InvalidOperationException("Form not found.");
        var user = currentUserContext.GetCurrentUser();

        if (!permissionEvaluator.CanSubmitForm(form, user))
        {
            throw new InvalidOperationException("Current user cannot transfer draft submissions for this form.");
        }

        var version = form.Versions.OrderByDescending(v => v.VersionNumber).FirstOrDefault()
                      ?? throw new InvalidOperationException("Form has not been published.");
        var definition = serializer.Deserialize(version.DefinitionJson);
        EnsureAcceptsResponses(definition);
        if (!IsTemplatedFormEnabled(definition))
        {
            throw new InvalidOperationException("Draft handoff is only available when templated mode is enabled.");
        }

        var draft = await repository.GetEntryAsync(request.DraftEntryId, cancellationToken)
                    ?? throw new InvalidOperationException("Draft submission not found.");

        if (draft.FormId != formId || draft.Status != EntryStatus.Draft ||
            !string.Equals(draft.SubmittedByEmail, user.Email, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Draft submission is not accessible to current user.");
        }

        var expectedToken = draft.ConcurrencyToken?.ToArray();
        EnsureWorkflowIdentity(user);
        EnsureDraftVersion(draft, version);
        var steps = GetHandoffSteps(definition);
        var currentStep = steps.Count > 0 ? ResolveHandoffStep(steps, draft.Answers) : null;
        var stepIndex = currentStep is null ? -1 : steps.IndexOf(currentStep);
        var returning = !string.IsNullOrWhiteSpace(request.TargetStageId);
        var targetStep = returning ? request.TargetStageId : currentStep is null ? null : GetNextActiveHandoffStep(definition, steps, currentStep, draft.Answers);
        var targetIndex = targetStep is null ? -1 : steps.IndexOf(targetStep);
        if (returning && (steps.Count == 0 || targetIndex < 0 || targetIndex >= stepIndex))
            throw new InvalidOperationException("The return stage must be a previous handoff stage.");
        if (!returning && steps.Count > 0 && targetIndex < 0)
            throw new InvalidOperationException("There are no further active handoff stages.");
        if (!returning)
        {
            if (steps.Count > 0)
            {
                EnsurePriorActiveHandoffStages(definition, steps, currentStep!, draft.Answers);
                EnsureRequiredHandoffFields(definition, steps, currentStep!, draft.Answers);
            }
            ValidateDurationAnswers(definition, draft.Answers, currentStep ?? "Initiator", steps);
            ValidateSelectAnswers(definition, draft.Answers, currentStep ?? "Initiator", steps);
        }

        var recipientEmail = (request.RecipientEmail ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(recipientEmail) || !recipientEmail.Contains('@'))
        {
            throw new InvalidOperationException("A valid recipient email is required.");
        }

        recipientEmail = recipientEmail.ToLowerInvariant();
        if (string.Equals(recipientEmail, user.Email, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Recipient must be a different user.");
        }

        draft.Answers ??= new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        EnsureTemplatedInitiatorMetadata(draft.Answers, user);
        if (steps.Count > 0)
        {
            if (returning)
            {
                ClearStageAssignmentsAfter(draft.Answers, steps, targetIndex);
                InvalidateDraftApprovals(draft);
            }
            else
            {
                foreach (var skipped in steps.Skip(stepIndex + 1).Take(targetIndex - stepIndex - 1))
                    ClearStageAssignment(draft.Answers, skipped);
            }
            draft.Answers[HandoffStepIdKey] = steps[targetIndex];
            SetStageAssignment(draft.Answers, steps[targetIndex], recipientEmail, request.RecipientDisplayName);
        }
        draft.Answers[TemplatedRecipientEmailKey] = recipientEmail;
        draft.Answers["__templated.recipientName"] = string.IsNullOrWhiteSpace(request.RecipientDisplayName)
            ? recipientEmail
            : request.RecipientDisplayName.Trim();
        draft.Answers["__templated.handoffUtc"] = DateTimeOffset.UtcNow.ToString("O");

        draft.SubmittedByEmail = recipientEmail;
        draft.SubmittedBy = string.IsNullOrWhiteSpace(request.RecipientDisplayName)
            ? recipientEmail
            : request.RecipientDisplayName.Trim();
        draft.SubmittedUtc = DateTimeOffset.UtcNow;

        draft.Revisions.Add(new EntryRevisionRecord
        {
            RevisionNumber = draft.Revisions.Count + 1,
            EditedBy = user.DisplayName,
            EditedUtc = draft.SubmittedUtc,
            Answers = new Dictionary<string, string?>(draft.Answers, StringComparer.OrdinalIgnoreCase)
        });

        await SaveWorkflowDraftAsync(draft, expectedToken, cancellationToken);
        metadataCache.InvalidateForms();
        HandoffNotificationOutcome outcome;
        try
        {
            outcome = await emailNotifier.NotifyDraftHandedOffWithResultAsync(form, draft, recipientEmail, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Draft {DraftId} was transferred but the handoff notification could not be delivered.", draft.Id);
            outcome = HandoffNotificationOutcome.Failed;
        }
        return new DraftTransferResult { Draft = ProtectConversation(draft), NotificationOutcome = outcome };
    }

    public async Task<EntryRecord?> GetDraftSubmissionAsync(Guid formId, CancellationToken cancellationToken = default)
    {
        var form = await repository.GetFormAsync(formId, cancellationToken)
                   ?? throw new InvalidOperationException("Form not found.");
        var user = currentUserContext.GetCurrentUser();
        if (!permissionEvaluator.CanSubmitForm(form, user) || !user.IsAuthenticated || string.IsNullOrWhiteSpace(user.Email))
        {
            throw new InvalidOperationException("Current user cannot access draft submissions for this form.");
        }

        var draft = await repository.GetDraftEntryAsync(formId, user.Email, cancellationToken);
        return draft is null ? null : ProtectConversation(draft);
    }

    public async Task<EntryRecord?> GetDraftSubmissionAsync(Guid formId, Guid draftEntryId, CancellationToken cancellationToken = default)
    {
        var form = await repository.GetFormAsync(formId, cancellationToken)
                   ?? throw new InvalidOperationException("Form not found.");
        var user = currentUserContext.GetCurrentUser();
        if (!permissionEvaluator.CanSubmitForm(form, user) || !user.IsAuthenticated || string.IsNullOrWhiteSpace(user.Email))
            throw new InvalidOperationException("Current user cannot access draft submissions for this form.");
        var draft = await repository.GetEntryAsync(draftEntryId, cancellationToken);
        if (draft is null || draft.FormId != formId || draft.Status != EntryStatus.Draft ||
            !string.Equals(draft.SubmittedByEmail, user.Email, StringComparison.OrdinalIgnoreCase))
            return null;
        return ProtectConversation(draft);
    }

    /// <summary>Resolve an explicit draft link without trusting its possibly stale or reassigned slug.</summary>
    public Task<DraftRoute?> ResolveDraftRouteAsync(Guid draftId, CancellationToken cancellationToken = default) =>
        ResolveDraftRouteCoreAsync(draftId, handoffOnly: false, cancellationToken);

    /// <summary>Resolve an existing handoff link without trusting its possibly stale or reassigned slug.</summary>
    public async Task<HandoffDraftRoute?> ResolveHandoffDraftRouteAsync(Guid draftId, CancellationToken cancellationToken = default)
    {
        var route = await ResolveDraftRouteCoreAsync(draftId, handoffOnly: true, cancellationToken);
        return route is null ? null : new HandoffDraftRoute { FormId = route.FormId, Slug = route.Slug };
    }

    private async Task<DraftRoute?> ResolveDraftRouteCoreAsync(Guid draftId, bool handoffOnly, CancellationToken cancellationToken)
    {
        var user = currentUserContext.GetCurrentUser();
        if (!user.IsAuthenticated || string.IsNullOrWhiteSpace(user.Email)) return null;
        var draft = await repository.GetEntryAsync(draftId, cancellationToken);
        if (draft is null || draft.Status != EntryStatus.Draft ||
            !string.Equals(draft.SubmittedByEmail, user.Email, StringComparison.OrdinalIgnoreCase)) return null;
        var form = await repository.GetFormAsync(draft.FormId, cancellationToken);
        if (form is null || form.Versions.Count == 0 || !permissionEvaluator.CanSubmitForm(form, user) ||
            string.IsNullOrWhiteSpace(form.Publication.Slug)) return null;
        var draftVersion = form.Versions.FirstOrDefault(v => v.Id == draft.FormVersionId);
        if (draftVersion is null) return null;
        try
        {
            if (handoffOnly && !IsTemplatedFormEnabled(serializer.Deserialize(draftVersion.DefinitionJson))) return null;
        }
        catch (InvalidOperationException) { return null; }
        catch (JsonException) { return null; }
        var published = await repository.GetFormBySlugAsync(form.Publication.Slug, cancellationToken);
        if (published is null || published.Id != form.Id || published.Versions.Count == 0) return null;
        return new DraftRoute { FormId = form.Id, Slug = form.Publication.Slug };
    }

    public Task<DraftUpgradeResult> UpgradeHandoffDraftAsync(Guid formId, Guid draftId, Guid expectedVersionId, CancellationToken cancellationToken = default) =>
        UpgradeDraftCoreAsync(formId, draftId, expectedVersionId, handoff: true, cancellationToken);

    /// <summary>Safely upgrades an authenticated owner's ordinary draft to the expected published version.</summary>
    public Task<DraftUpgradeResult> UpgradeDraftAsync(Guid formId, Guid draftId, Guid expectedVersionId, CancellationToken cancellationToken = default) =>
        UpgradeDraftCoreAsync(formId, draftId, expectedVersionId, handoff: false, cancellationToken);

    private async Task<DraftUpgradeResult> UpgradeDraftCoreAsync(Guid formId, Guid draftId, Guid expectedVersionId, bool handoff, CancellationToken cancellationToken)
    {
        var form = await repository.GetFormAsync(formId, cancellationToken)
                   ?? throw new InvalidOperationException("Form not found.");
        var user = currentUserContext.GetCurrentUser();
        if (!permissionEvaluator.CanSubmitForm(form, user))
            throw new InvalidOperationException("Current user cannot access draft submissions for this form.");
        EnsureWorkflowIdentity(user);
        var draft = await repository.GetEntryAsync(draftId, cancellationToken);
        if (draft is null || draft.FormId != formId || draft.Status != EntryStatus.Draft ||
            !string.Equals(draft.SubmittedByEmail, user.Email, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Draft submission is not accessible to current user.");

        var version = form.Versions.OrderByDescending(v => v.VersionNumber).FirstOrDefault()
                      ?? throw new InvalidOperationException("Form has not been published.");
        if (version.Id != expectedVersionId)
            throw new InvalidOperationException("The form was published again. Reload and try again.");
        var previousVersion = form.Versions.FirstOrDefault(v => v.Id == draft.FormVersionId);
        if (previousVersion is null)
            return new DraftUpgradeResult { IncompatibilityReason = "The previous form version is unavailable." };

        var previous = serializer.Deserialize(previousVersion.DefinitionJson);
        var current = serializer.Deserialize(version.DefinitionJson);
        if (IsTemplatedFormEnabled(previous) != handoff || IsTemplatedFormEnabled(current) != handoff ||
            (!handoff && HasWorkflowMetadata(draft.Answers)))
            return new DraftUpgradeResult { IncompatibilityReason = "The draft's workflow type has changed or does not match the upgrade operation." };
        if (current.FormType == FormType.Guide)
            return new DraftUpgradeResult { IncompatibilityReason = "The updated form no longer accepts responses." };
        if (draft.FormVersionId == version.Id) return new DraftUpgradeResult { Draft = ProtectConversation(draft) };
        var upgradedAnswers = new Dictionary<string, string?>(draft.Answers, StringComparer.OrdinalIgnoreCase);
        var fieldRenames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var reason = handoff
            ? GetHandoffUpgradeIncompatibility(previous, current, draft, user, upgradedAnswers, fieldRenames)
            : GetOrdinaryUpgradeIncompatibility(previous, current, draft, upgradedAnswers, fieldRenames);
        if (reason is not null) return new DraftUpgradeResult { IncompatibilityReason = reason };

        var token = draft.ConcurrencyToken?.ToArray();
        var latestRevision = draft.Revisions.OrderByDescending(r => r.RevisionNumber).FirstOrDefault();
        if (latestRevision is null || !AnswerSetsEqual(latestRevision.Answers, draft.Answers))
            draft.Revisions.Add(new EntryRevisionRecord
            {
                RevisionNumber = draft.Revisions.Count + 1,
                EditedBy = user.DisplayName,
                EditedUtc = DateTimeOffset.UtcNow,
                Answers = new Dictionary<string, string?>(draft.Answers, StringComparer.OrdinalIgnoreCase)
            });
        draft.FormVersionId = version.Id;
        draft.SubmittedUtc = DateTimeOffset.UtcNow;
        draft.Answers = upgradedAnswers;
        foreach (var file in draft.Files)
            if (fieldRenames.TryGetValue(file.FieldId, out var newFieldId)) file.FieldId = newFieldId;
        draft.SearchIndex = SearchIndexBuilder.Build(current, draft.Answers);
        draft.Revisions.Add(new EntryRevisionRecord
        {
            RevisionNumber = draft.Revisions.Count + 1,
            EditedBy = user.DisplayName,
            EditedUtc = draft.SubmittedUtc,
            Answers = new Dictionary<string, string?>(draft.Answers, StringComparer.OrdinalIgnoreCase)
        });
        await SaveWorkflowDraftAsync(draft, token, cancellationToken);
        metadataCache.InvalidateForms();
        return new DraftUpgradeResult { Draft = ProtectConversation(draft) };
    }

    public async Task<EntryRecord?> GetLatestUserEntryAsync(Guid formId, CancellationToken cancellationToken = default)
    {
        var form = await repository.GetFormAsync(formId, cancellationToken)
                   ?? throw new InvalidOperationException("Form not found.");
        var user = currentUserContext.GetCurrentUser();
        if (!permissionEvaluator.CanSubmitForm(form, user) || !user.IsAuthenticated || string.IsNullOrWhiteSpace(user.Email))
        {
            throw new InvalidOperationException("Current user cannot access submission history for this form.");
        }

        var entries = await repository.QueryEntriesAsync(new EntryQueryOptions
        {
            FormId = formId
        }, cancellationToken);

        var latest = entries
            .Where(e => string.Equals(e.SubmittedByEmail, user.Email, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(e => e.SubmittedUtc)
            .FirstOrDefault();
        return latest is null ? null : ProtectConversation(latest);
    }

    public async Task<EntryRecord> ReviseEntryAsync(Guid entryId, Dictionary<string, string?> answers, CancellationToken cancellationToken = default)
    {
        var entry = await repository.GetEntryAsync(entryId, cancellationToken)
                    ?? throw new InvalidOperationException("Entry not found.");
        var user = currentUserContext.GetCurrentUser();

        var form = await repository.GetFormAsync(entry.FormId, cancellationToken)
                   ?? throw new InvalidOperationException("Form not found.");

        var isSubmitter = user.IsAuthenticated && !string.IsNullOrWhiteSpace(user.Email) &&
            string.Equals(entry.SubmittedByEmail, user.Email, StringComparison.OrdinalIgnoreCase);
        if (!permissionEvaluator.CanManageForm(form, user) && !(isSubmitter && permissionEvaluator.CanSubmitForm(form, user)))
            throw new InvalidOperationException("Current user cannot revise this submission.");

        var version = form.Versions.FirstOrDefault(v => v.Id == entry.FormVersionId)
                      ?? throw new InvalidOperationException("Form version not found for entry.");

        var definition = serializer.Deserialize(version.DefinitionJson);
        if (entry.Status == EntryStatus.Draft)
            throw new InvalidOperationException("Drafts must be edited through the draft workflow.");
        if (IsTemplatedFormEnabled(definition) || HasWorkflowMetadata(entry.Answers))
        {
            EnsureWorkflowIdentity(user);
            if (!permissionEvaluator.CanSubmitForm(form, user) || !string.Equals(entry.SubmittedByEmail, user.Email, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Current user cannot revise this workflow submission.");
            answers = PrepareWorkflowRevision(definition, entry, user, answers);
        }
        else StripReservedMetadata(answers);

        ValidateDurationAnswers(definition, answers);

        ValidateSelectAnswers(definition, answers);
        entry.Answers = new Dictionary<string, string?>(answers, StringComparer.OrdinalIgnoreCase);
        entry.SearchIndex = SearchIndexBuilder.Build(definition, entry.Answers);

        entry.Revisions.Add(new EntryRevisionRecord
        {
            RevisionNumber = entry.Revisions.Count + 1,
            EditedBy = user.DisplayName,
            EditedUtc = DateTimeOffset.UtcNow,
            Answers = new Dictionary<string, string?>(answers, StringComparer.OrdinalIgnoreCase)
        });

        if (form.Publication.EditMode == SubmissionEditMode.OverwriteLatest)
        {
            var latest = entry.Revisions.OrderByDescending(r => r.RevisionNumber).First();
            entry.Answers = new Dictionary<string, string?>(latest.Answers, StringComparer.OrdinalIgnoreCase);
            entry.Revisions =
            [
                new EntryRevisionRecord
                {
                    RevisionNumber = 1,
                    EditedBy = latest.EditedBy,
                    EditedUtc = latest.EditedUtc,
                    Answers = new Dictionary<string, string?>(latest.Answers, StringComparer.OrdinalIgnoreCase)
                }
            ];
        }

        await repository.SaveEntryAsync(entry, cancellationToken);
        metadataCache.InvalidateForms();
        return ProtectConversation(entry);
    }

    public async Task<EntryRecord> ApproveStepAsync(Guid entryId, Guid stepId, string signature, CancellationToken cancellationToken = default)
    {
        var entry = await repository.GetEntryAsync(entryId, cancellationToken)
                    ?? throw new InvalidOperationException("Entry not found.");
        var guard = await ApprovalStepGuard.ValidateAsync(entry, stepId, repository, currentUserContext, permissionEvaluator, cancellationToken);
        var step = guard.Step;
        var form = guard.Form;
        var user = guard.User;
        var version = form.Versions.FirstOrDefault(candidate => candidate.Id == entry.FormVersionId);
        var definition = version is null ? null : serializer.Deserialize(version.DefinitionJson);
        if ((step.RequireSignature || (definition is not null && IsApproverSignatureRequired(definition, step.ApproverId))) &&
            string.IsNullOrWhiteSpace(signature))
            throw new InvalidOperationException("A signature is required for this approval step.");

        var expectedToken = entry.ConcurrencyToken?.ToArray();
        step.Status = ApprovalStepStatus.Approved;
        step.Signature = signature;
        step.RejectionReason = null;
        step.CompletedUtc = DateTimeOffset.UtcNow;
        entry.ApprovalAuditTrail.Add(new ApprovalAuditEvent
        {
            Action = ApprovalAuditAction.StepApproved,
            ApprovalStepId = step.Id,
            ActorUserId = user.UserId,
            ActorDisplayName = user.DisplayName,
            Signature = signature,
            OccurredUtc = DateTimeOffset.UtcNow
        });

        if (entry.ApprovalSteps.All(candidate => candidate.Status == ApprovalStepStatus.Approved))
        {
            entry.Status = entry.ApprovalSteps.Count > 0 && entry.ApprovalSteps.All(candidate => candidate.IsPreSubmission)
                ? EntryStatus.Draft
                : EntryStatus.Approved;
        }

        if (expectedToken is { Length: > 0 })
            await repository.SaveDraftEntryIfUnchangedAsync(entry, expectedToken, cancellationToken);
        else
            await repository.SaveEntryAsync(entry, cancellationToken);
        metadataCache.InvalidateForms();
        if (entry.Status == EntryStatus.Approved)
        {
            if (definition is not null)
                await NotifyEntryFinalizedAsync(form, definition, entry, cancellationToken);
            else
                logger.LogError("Finalized entry {EntryId} has no matching form version {FormVersionId}; finalization notifications were not sent.", entry.Id, entry.FormVersionId);
        }
        await webhookDispatcher.DispatchAsync(form, WebhookTriggerEvent.StepApproved, ProtectConversation(entry), cancellationToken);

        if (entry.Status == EntryStatus.Approved)
        {
            await webhookDispatcher.DispatchAsync(form, WebhookTriggerEvent.EntryApproved, ProtectConversation(entry), cancellationToken);
            await emailNotifier.NotifyEntryApprovedAsync(form, entry, cancellationToken);
        }
        else if (entry.Status == EntryStatus.Draft)
        {
            try { await emailNotifier.NotifyDraftHandedOffWithResultAsync(form, entry, entry.SubmittedByEmail, cancellationToken); }
            catch (Exception ex) { logger.LogError(ex, "Approved draft {EntryId} could not be returned to its submitter by email.", entry.Id); }
        }

        return ProtectConversation(entry);
    }

    public async Task<EntryRecord> RejectStepAsync(Guid entryId, Guid stepId, string reason, CancellationToken cancellationToken = default)
    {
        var entry = await repository.GetEntryAsync(entryId, cancellationToken)
                    ?? throw new InvalidOperationException("Entry not found.");

        if (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length > 2000)
        {
            throw new InvalidOperationException("Rejection reason must contain between 1 and 2000 characters.");
        }

        var guard = await ApprovalStepGuard.ValidateAsync(entry, stepId, repository, currentUserContext, permissionEvaluator, cancellationToken);
        var step = guard.Step;
        var form = guard.Form;
        var user = guard.User;
        var expectedToken = entry.ConcurrencyToken?.ToArray();
        if (step.IsPreSubmission)
            throw new InvalidOperationException("Draft approvals must be returned to a selected handoff participant.");

        step.Status = ApprovalStepStatus.Rejected;
        step.RejectionReason = reason.Trim();
        step.Signature = null;
        step.CompletedUtc = DateTimeOffset.UtcNow;
        entry.Status = EntryStatus.Rejected;
        entry.ApprovalAuditTrail.Add(new ApprovalAuditEvent
        {
            Action = ApprovalAuditAction.StepRejected,
            ApprovalStepId = step.Id,
            ActorUserId = user.UserId,
            ActorDisplayName = user.DisplayName,
            Reason = step.RejectionReason,
            OccurredUtc = DateTimeOffset.UtcNow
        });

        if (expectedToken is { Length: > 0 })
            await repository.SaveDraftEntryIfUnchangedAsync(entry, expectedToken, cancellationToken);
        else
            await repository.SaveEntryAsync(entry, cancellationToken);
        metadataCache.InvalidateForms();
        await webhookDispatcher.DispatchAsync(form, WebhookTriggerEvent.StepRejected, ProtectConversation(entry), cancellationToken);
        await webhookDispatcher.DispatchAsync(form, WebhookTriggerEvent.EntryRejected, ProtectConversation(entry), cancellationToken);
        await emailNotifier.NotifyEntryRejectedAsync(form, entry, step, cancellationToken);
        return ProtectConversation(entry);
    }

    public async Task<EntryRecord> RejectDraftApprovalAsync(Guid entryId, Guid stepId, RejectDraftApprovalRequest request, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Trim().Length > 2000)
            throw new InvalidOperationException("Rejection reason must contain between 1 and 2000 characters.");
        var entry = await repository.GetEntryAsync(entryId, cancellationToken) ?? throw new InvalidOperationException("Entry not found.");
        var guard = await ApprovalStepGuard.ValidateAsync(entry, stepId, repository, currentUserContext, permissionEvaluator, cancellationToken);
        var step = guard.Step;
        if (!step.IsPreSubmission) throw new InvalidOperationException("Only pre-submission approvals can return a draft.");
        var user = guard.User;
        var form = guard.Form;
        var version = form.Versions.FirstOrDefault(candidate => candidate.Id == entry.FormVersionId)
                      ?? throw new InvalidOperationException("Form version not found for entry.");
        var definition = serializer.Deserialize(version.DefinitionJson);
        EnsureWorkflowIdentity(user);
        var recipientEmail = (request.RecipientEmail ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(recipientEmail) || !recipientEmail.Contains('@'))
            throw new InvalidOperationException("A valid return recipient email is required.");
        recipientEmail = recipientEmail.ToLowerInvariant();
        if (string.Equals(recipientEmail, user.Email, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The return recipient must be different from the acting approver.");
        var templatedEnabled = IsTemplatedFormEnabled(definition);
        var steps = templatedEnabled ? GetHandoffSteps(definition) : [];
        if (steps.Count > 0)
        {
            var currentStage = ResolveHandoffStep(steps, entry.Answers);
            var targetIndex = steps.IndexOf(request.TargetStageId);
            if (targetIndex < 0 || targetIndex > steps.IndexOf(currentStage))
                throw new InvalidOperationException("The return stage must be the current or a previous handoff stage.");
        }
        var expectedToken = entry.ConcurrencyToken?.ToArray();
        step.Status = ApprovalStepStatus.Rejected;
        step.RejectionReason = request.Reason.Trim();
        step.Signature = null;
        step.CompletedUtc = DateTimeOffset.UtcNow;
        entry.ApprovalAuditTrail.Add(new ApprovalAuditEvent
        {
            Action = ApprovalAuditAction.StepRejected,
            ApprovalStepId = step.Id,
            ActorUserId = user.UserId,
            ActorDisplayName = user.DisplayName,
            Reason = step.RejectionReason,
            OccurredUtc = DateTimeOffset.UtcNow
        });
        if (templatedEnabled)
        {
            entry.Answers[TemplatedRecipientEmailKey] = recipientEmail;
            entry.Answers["__templated.recipientName"] = string.IsNullOrWhiteSpace(request.RecipientDisplayName) ? recipientEmail : request.RecipientDisplayName.Trim();
            entry.Answers["__templated.handoffUtc"] = DateTimeOffset.UtcNow.ToString("O");
            if (steps.Count > 0)
            {
                ClearStageAssignmentsAfter(entry.Answers, steps, steps.IndexOf(request.TargetStageId));
                entry.Answers[HandoffStepIdKey] = request.TargetStageId;
                SetStageAssignment(entry.Answers, request.TargetStageId, recipientEmail, request.RecipientDisplayName);
            }
        }
        InvalidateDraftApprovals(entry);
        if (steps.Count > 0 && IsConversationEnabled(definition, request.TargetStageId))
            AddConversationMessage(entry, request.TargetStageId, user, request.Reason);
        entry.SubmittedByEmail = recipientEmail;
        entry.SubmittedBy = string.IsNullOrWhiteSpace(request.RecipientDisplayName) ? recipientEmail : request.RecipientDisplayName.Trim();
        entry.SubmittedUtc = DateTimeOffset.UtcNow;
        entry.Status = EntryStatus.Draft;
        entry.Revisions.Add(new EntryRevisionRecord
        {
            RevisionNumber = entry.Revisions.Count + 1,
            EditedBy = user.DisplayName,
            EditedUtc = entry.SubmittedUtc,
            Answers = new Dictionary<string, string?>(entry.Answers, StringComparer.OrdinalIgnoreCase)
        });
        if (expectedToken is not { Length: > 0 }) throw new InvalidOperationException("The draft has no concurrency token. Reload and retry.");
        await repository.SaveDraftEntryIfUnchangedAsync(entry, expectedToken, cancellationToken);
        metadataCache.InvalidateForms();
        try { await emailNotifier.NotifyDraftHandedOffWithResultAsync(form, entry, recipientEmail, cancellationToken); }
        catch (Exception ex) { logger.LogError(ex, "Rejected draft {EntryId} was returned but its notification could not be delivered.", entry.Id); }
        return ProtectConversation(entry);
    }

    public async Task<EntryRecord> ResubmitEntryAsync(Guid entryId, ResubmitEntryRequest request, CancellationToken cancellationToken = default)
    {
        var entry = await repository.GetEntryAsync(entryId, cancellationToken)
                    ?? throw new InvalidOperationException("Entry not found.");
        if (entry.Status != EntryStatus.Rejected)
        {
            throw new InvalidOperationException("Only rejected entries can be resubmitted.");
        }

        var user = currentUserContext.GetCurrentUser();
        if (!string.Equals(entry.SubmittedByEmail, user.Email, StringComparison.OrdinalIgnoreCase) &&
            !user.Roles.Contains(FormPermissionRole.Admin))
        {
            throw new InvalidOperationException("Current user cannot resubmit this entry.");
        }

        var form = await repository.GetFormAsync(entry.FormId, cancellationToken)
                   ?? throw new InvalidOperationException("Form not found.");
        var version = form.Versions.FirstOrDefault(v => v.Id == entry.FormVersionId)
                      ?? throw new InvalidOperationException("Form version not found for entry.");
        var definition = serializer.Deserialize(version.DefinitionJson);
        if (IsTemplatedFormEnabled(definition) || HasWorkflowMetadata(entry.Answers))
        {
            EnsureWorkflowIdentity(user);
            if (!permissionEvaluator.CanSubmitForm(form, user) || !string.Equals(entry.SubmittedByEmail, user.Email, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Current user cannot resubmit this workflow submission.");
            request.Answers = PrepareWorkflowRevision(definition, entry, user, request.Answers);
        }
        else StripReservedMetadata(request.Answers);

        ApplyFormulaFields(definition, request.Answers);
        ValidateDurationAnswers(definition, request.Answers);
        ValidateSelectAnswers(definition, request.Answers);
        entry.Answers = new Dictionary<string, string?>(request.Answers, StringComparer.OrdinalIgnoreCase);
        entry.SearchIndex = SearchIndexBuilder.Build(definition, entry.Answers);

        var participant = new UserProfile { IsAuthenticated = !string.IsNullOrWhiteSpace(entry.SubmittedByEmail), Email = entry.SubmittedByEmail, DisplayName = entry.SubmittedBy };
        var approvalSteps = await BuildApprovalStepsAsync(new SubmitEntryRequest { Approvers = request.Approvers }, definition, entry.Answers, participant, cancellationToken);
        var preSubmissionSteps = approvalSteps.Where(step => step.IsPreSubmission).ToList();
        entry.ApprovalSteps = preSubmissionSteps.Count > 0
            ? preSubmissionSteps
            : approvalSteps;
        entry.Status = entry.ApprovalSteps.Count > 0 ? EntryStatus.NeedsApproval : EntryStatus.Submitted;
        entry.Revisions.Add(new EntryRevisionRecord
        {
            RevisionNumber = entry.Revisions.Count + 1,
            EditedBy = user.DisplayName,
            EditedUtc = DateTimeOffset.UtcNow,
            Answers = new Dictionary<string, string?>(entry.Answers, StringComparer.OrdinalIgnoreCase)
        });
        entry.ApprovalAuditTrail.Add(new ApprovalAuditEvent
        {
            Action = ApprovalAuditAction.Resubmitted,
            ActorUserId = user.UserId,
            ActorDisplayName = user.DisplayName,
            OccurredUtc = DateTimeOffset.UtcNow
        });

        await repository.SaveEntryAsync(entry, cancellationToken);
        metadataCache.InvalidateForms();
        if (entry.Status == EntryStatus.Submitted)
            await NotifyEntryFinalizedAsync(form, definition, entry, cancellationToken);
        await webhookDispatcher.DispatchAsync(form, WebhookTriggerEvent.EntryResubmitted, ProtectConversation(entry), cancellationToken);

        if (entry.ApprovalSteps.Count > 0)
        {
            await NotifyPendingApproverAssignmentsAsync(form, entry, cancellationToken);
        }

        return ProtectConversation(entry);
    }

    public async Task<int> SendApprovalRemindersAsync(Guid formId, CancellationToken cancellationToken = default)
    {
        var form = await repository.GetFormAsync(formId, cancellationToken)
                   ?? throw new InvalidOperationException("Form not found.");
        var user = currentUserContext.GetCurrentUser();
        if (!permissionEvaluator.CanManageForm(form, user) && !user.Roles.Contains(FormPermissionRole.Admin))
        {
            throw new InvalidOperationException("Current user cannot send approval reminders for this form.");
        }

        var entries = await repository.QueryEntriesAsync(new EntryQueryOptions
        {
            FormId = formId,
            Status = EntryStatus.NeedsApproval
        }, cancellationToken);

        var sent = 0;
        foreach (var entry in entries)
        {
            var pending = entry.ApprovalSteps
                .Where(s => s.Status == ApprovalStepStatus.Pending)
                .OrderBy(s => s.Order)
                .FirstOrDefault();

            if (pending is null)
            {
                continue;
            }

            var key = $"reminder:{entry.Id}:{pending.Id}:{DateTimeOffset.UtcNow:yyyyMMdd}";
            var correlationId = await emailNotifier.NotifyApproverReminderAsync(form, entry, pending, key, cancellationToken);
            if (!string.IsNullOrWhiteSpace(correlationId))
            {
                entry.ApprovalAuditTrail.Add(new ApprovalAuditEvent
                {
                    Action = ApprovalAuditAction.GraphApproverReminder,
                    ApprovalStepId = pending.Id,
                    ActorUserId = user.UserId,
                    ActorDisplayName = user.DisplayName,
                    CorrelationId = correlationId,
                    OccurredUtc = DateTimeOffset.UtcNow
                });
                await repository.SaveEntryAsync(entry, cancellationToken);
                metadataCache.InvalidateForms();
            }
            sent++;
        }

        return sent;
    }

    /// <summary>
    /// Sends a test delivery to a single webhook on the specified form and returns the result.
    /// The caller must be a manager or admin for the form.
    /// </summary>
    public async Task<WebhookTestResult> SendTestWebhookAsync(Guid formId, Guid webhookId, CancellationToken cancellationToken = default)
    {
        var form = await repository.GetFormAsync(formId, cancellationToken)
                   ?? throw new InvalidOperationException("Form not found.");
        var user = currentUserContext.GetCurrentUser();
        if (!permissionEvaluator.CanManageForm(form, user) && !user.Roles.Contains(FormPermissionRole.Admin))
        {
            throw new InvalidOperationException("Current user cannot send test webhooks for this form.");
        }

        var webhook = form.Webhooks.FirstOrDefault(w => w.Id == webhookId)
                      ?? throw new InvalidOperationException($"Webhook {webhookId} not found on form {formId}.");

        return await webhookDispatcher.SendTestDeliveryAsync(form, webhook, cancellationToken);
    }

    public async Task<IReadOnlyList<string>> GetResponseFieldIdsAsync(Guid formId, CancellationToken cancellationToken = default)
        => (await GetResponseFieldsAsync(formId, cancellationToken)).Select(field => field.Id).ToList();

    public async Task<IReadOnlyList<ResponseFieldInfo>> GetResponseFieldsAsync(Guid formId, CancellationToken cancellationToken = default)
    {
        var form = await repository.GetFormAsync(formId, cancellationToken)
            ?? throw new InvalidOperationException("Form not found.");
        if (!permissionEvaluator.CanViewSubmissions(form, currentUserContext.GetCurrentUser()))
            throw new InvalidOperationException("Current user cannot view submissions for this form.");
        return form.DraftDefinition.EnumerateFields()
            .Where(field => !string.IsNullOrWhiteSpace(field.Id))
            .DistinctBy(field => field.Id, StringComparer.OrdinalIgnoreCase)
            .Select(field => new ResponseFieldInfo(field.Id, field.Label ?? string.Empty)).ToList();
    }

    public async Task<SubmissionEligibilitySnapshot> GetSubmissionEligibilityAsync(Guid formId, CancellationToken cancellationToken = default)
    {
        var form = await repository.GetFormAsync(formId, cancellationToken)
            ?? throw new InvalidOperationException("Form not found.");
        var user = currentUserContext.GetCurrentUser();
        if (!permissionEvaluator.CanSubmitForm(form, user))
            throw new InvalidOperationException("Current user cannot submit this form.");

        var entries = await repository.GetEntriesAsync(formId, null, cancellationToken);
        var submitted = entries.Where(entry => entry.Status != EntryStatus.Draft).ToList();
        return new SubmissionEligibilitySnapshot
        {
            TotalSubmissions = submitted.Count,
            UserSubmissions = user.IsAuthenticated && !string.IsNullOrWhiteSpace(user.Email)
                ? submitted.Where(entry => string.Equals(entry.SubmittedByEmail, user.Email, StringComparison.OrdinalIgnoreCase))
                    .Select(entry => new SubmissionHistoryItem(entry.FormVersionId, entry.SubmittedUtc)).ToList()
                : []
        };
    }

    public async Task<IReadOnlyList<EntryRecord>> SearchEntriesAsync(Guid? formId, string? search, CancellationToken cancellationToken = default)
    {
        var entries = await repository.GetEntriesAsync(formId, search, cancellationToken);
        return await FilterVisibleEntriesAsync(entries, cancellationToken);
    }

    public async Task<IReadOnlyList<EntryRecord>> QueryEntriesAsync(EntryQueryOptions options, CancellationToken cancellationToken = default)
    {
        var entries = await repository.QueryEntriesAsync(NormalizeQueryOptions(options), cancellationToken);
        return await FilterVisibleEntriesAsync(entries, cancellationToken);
    }

    public async Task<VisibleEntryPage> GetVisibleEntryPageAsync(Guid? formId, string? search, int offset, int pageSize, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (pageSize is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(pageSize));

        var user = currentUserContext.GetCurrentUser();
        if (!user.IsAuthenticated) return new VisibleEntryPage([], null);

        var forms = new Dictionary<Guid, FormAggregate?>();
        var visible = new List<EntryRecord>(pageSize);
        const int batchSize = 100;
        while (true)
        {
            var batch = await repository.QueryEntriesAsync(new EntryQueryOptions
            {
                FormId = formId, Search = search, Offset = offset, Limit = batchSize
            }, cancellationToken);
            foreach (var entry in batch)
            {
                if (!forms.TryGetValue(entry.FormId, out var form))
                {
                    form = await repository.GetFormAsync(entry.FormId, cancellationToken);
                    forms.Add(entry.FormId, form);
                }
                if (form is not null && permissionEvaluator.CanViewEntry(form, entry, user))
                {
                    if (visible.Count == pageSize) return new VisibleEntryPage(visible, offset);
                    visible.Add(ProtectConversation(entry));
                }
                offset = checked(offset + 1);
            }
            if (batch.Count < batchSize) return new VisibleEntryPage(visible, null);
        }
    }

    private async Task<IReadOnlyList<EntryRecord>> FilterVisibleEntriesAsync(IReadOnlyList<EntryRecord> entries, CancellationToken cancellationToken)
    {
        var user = currentUserContext.GetCurrentUser();
        if (!user.IsAuthenticated) return [];

        var forms = new Dictionary<Guid, FormAggregate?>();
        var visible = new List<EntryRecord>();
        foreach (var entry in entries)
        {
            if (!forms.TryGetValue(entry.FormId, out var form))
            {
                form = await repository.GetFormAsync(entry.FormId, cancellationToken);
                forms.Add(entry.FormId, form);
            }
            if (form is not null && permissionEvaluator.CanViewEntry(form, entry, user))
                visible.Add(ProtectConversation(entry));
        }
        return visible;
    }

    public async Task<EntryDetailViewModel?> GetEntryDetailAsync(Guid entryId, CancellationToken cancellationToken = default)
    {
        var entry = await repository.GetEntryAsync(entryId, cancellationToken);
        if (entry is null)
        {
            return null;
        }

        var form = await repository.GetFormAsync(entry.FormId, cancellationToken);
        if (form is null)
        {
            return null;
        }

        FormDefinition definition;
        string? warning = null;

        var version = form.Versions.FirstOrDefault(candidate => candidate.Id == entry.FormVersionId);
        if (version is null)
        {
            definition = form.DraftDefinition;
            warning = "Historical form version was not found. Showing current draft definition for diagnostics.";
        }
        else
        {
            try
            {
                definition = serializer.Deserialize(version.DefinitionJson);
            }
            catch
            {
                definition = form.DraftDefinition;
                warning = "Historical form version is unavailable or invalid. Showing current draft definition for diagnostics.";
            }
        }

        var user = currentUserContext.GetCurrentUser();
        if (!permissionEvaluator.CanViewEntry(form, entry, user))
        {
            return null;
        }

        var canManage = permissionEvaluator.CanManageForm(form, user);
        if (!canManage)
        {
            definition = serializer.Deserialize(serializer.Serialize(definition));
            RedactAccessPassword(definition);
        }

        return new EntryDetailViewModel
        {
            Form = canManage ? form : new FormAggregate { Id = form.Id, Name = form.Name, Description = form.Description, Publication = { Slug = form.Publication.Slug, AccessMode = form.Publication.AccessMode } },
            Entry = ProtectConversation(entry, CanReviewConversation(form, user)),
            Definition = definition,
            CanView = true,
            Capabilities = new FormAccessCapabilities(canManage, permissionEvaluator.CanEditForm(form, user),
                permissionEvaluator.CanViewBuilder(form, user), permissionEvaluator.CanViewSubmissions(form, user))
            {
                CanOpenPublished = form.Versions.Count > 0 && !string.IsNullOrWhiteSpace(form.Publication.Slug) && permissionEvaluator.CanSubmitForm(form, user)
            },
            CanReviewConversation = CanReviewConversation(form, user),
            HistoricalRenderWarning = warning
        };
    }

    public async Task<StoredFile> StoreFileAsync(FileUploadRequest request, CancellationToken cancellationToken = default)
    {
        var user = currentUserContext.GetCurrentUser();
        try
        {
            await antiAbuseGuard.CheckUploadAllowedAsync(user, request, cancellationToken);
            var stored = await fileStorage.SaveAsync(request, cancellationToken);
            telemetry.TrackUpload("forms-service", stored.Length, success: true);
            return stored;
        }
        catch
        {
            telemetry.TrackUpload("forms-service", request.Content.LongLength, success: false);
            telemetry.TrackFailure("forms", "upload", "store-file-failed");
            throw;
        }
    }

    public async Task<StoredFile> StoreFileStreamAsync(FileUploadRequest request, Stream content, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(content);
        if (request.Content.Length != 0) throw new ArgumentException("Streaming uploads must not include byte-array content.", nameof(request));
        try
        {
            await antiAbuseGuard.CheckStreamingUploadAllowedAsync(currentUserContext.GetCurrentUser(), request, cancellationToken);
            var stored = await fileStorage.SaveStreamAsync(request, content, cancellationToken);
            telemetry.TrackUpload("forms-service", stored.Length, success: true);
            return stored;
        }
        catch
        {
            telemetry.TrackUpload("forms-service", 0, success: false);
            telemetry.TrackFailure("forms", "upload", "store-file-failed");
            throw;
        }
    }

    public async Task<StoredFile?> StoreFileStreamIfCurrentAsync(FileUploadRequest request, Stream content, Func<bool> isCurrent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(isCurrent);
        if (request.Content.Length != 0) throw new ArgumentException("Streaming uploads must not include byte-array content.", nameof(request));
        try
        {
            await antiAbuseGuard.CheckStreamingUploadAllowedAsync(currentUserContext.GetCurrentUser(), request, cancellationToken);
            var stored = unpublishedUploadStore is null
                ? await fileStorage.SaveStreamAsync(request, content, cancellationToken)
                : await unpublishedUploadStore.SaveIfCurrentAsync(fileStorage, request, content, isCurrent, cancellationToken);
            telemetry.TrackUpload("forms-service", stored?.Length ?? 0, success: stored is not null);
            return stored;
        }
        catch
        {
            telemetry.TrackUpload("forms-service", 0, success: false);
            telemetry.TrackFailure("forms", "upload", "store-file-failed");
            throw;
        }
    }

    public Task<StoredFile> StoreFileAsync(FileUploadInput input, CancellationToken cancellationToken = default)
        => StoreFileAsync(input.Request, cancellationToken);

    public async Task<EntryFileDownload> OpenEntryFileAsync(Guid entryId, Guid fileId, CancellationToken cancellationToken = default)
    {
        var entry = await repository.GetEntryAsync(entryId, cancellationToken)
                    ?? throw new InvalidOperationException("Entry not found.");
        var form = await repository.GetFormAsync(entry.FormId, cancellationToken)
                   ?? throw new InvalidOperationException("Form not found.");
        var user = currentUserContext.GetCurrentUser();

        if (!permissionEvaluator.CanViewEntry(form, entry, user))
        {
            throw new InvalidOperationException("Current user cannot view files for this entry.");
        }

        var file = entry.Files.FirstOrDefault(f => f.Id == fileId)
                   ?? throw new InvalidOperationException("File not found for entry.");

        var content = await fileStorage.OpenReadAsync(file.RelativePath, cancellationToken);
        return new EntryFileDownload
        {
            FileName = file.FileName,
            ContentType = file.ContentType,
            Content = content
        };
    }

    public async Task<FileCleanupResult> CleanupStaleDraftFilesAsync(TimeSpan draftAgeThreshold, CancellationToken cancellationToken = default)
    {
        if (draftAgeThreshold <= TimeSpan.Zero)
        {
            throw new InvalidOperationException("Draft age threshold must be greater than zero.");
        }

        var cutoffUtc = DateTimeOffset.UtcNow.Subtract(draftAgeThreshold);
        // Draft file references can be concurrently reused; age alone does not make the bytes orphaned.
        var deletedDraftEntries = await repository.DeleteDraftEntriesOlderThanAsync(cutoffUtc, cancellationToken);
        if (deletedDraftEntries > 0)
        {
            metadataCache.InvalidateForms();
            logger.LogWarning("Removed {DeletedDraftEntries} stale drafts; any attachment files remain in storage.", deletedDraftEntries);
        }
        return new FileCleanupResult
        {
            DeletedDraftEntries = deletedDraftEntries,
            DeletedFiles = 0
        };
    }

    public async Task<EntryPdfExport> ExportEntryPdfAsync(Guid entryId, CancellationToken cancellationToken = default)
    {
        var entry = await repository.GetEntryAsync(entryId, cancellationToken)
                    ?? throw new InvalidOperationException("Entry not found.");
        var form = await repository.GetFormAsync(entry.FormId, cancellationToken)
                   ?? throw new InvalidOperationException("Form not found.");
        var user = currentUserContext.GetCurrentUser();
        if (!permissionEvaluator.CanViewEntry(form, entry, user))
        {
            throw new InvalidOperationException("Current user cannot export this entry.");
        }

        byte[] bytes;
        try
        {
            bytes = await pdfExporter.ExportEntryAsync(form, ProtectConversation(entry, CanReviewConversation(form, user)), cancellationToken);
            telemetry.TrackPdfExport("forms-service", bytes.LongLength, success: true);
        }
        catch
        {
            telemetry.TrackPdfExport("forms-service", 0, success: false);
            telemetry.TrackFailure("forms", "pdf-export", "export-failed");
            throw;
        }
        return new EntryPdfExport
        {
            FileName = $"entry-{entry.Id:N}.pdf",
            ContentType = "application/pdf",
            Content = bytes
        };
    }

    public async Task<FormInvitation> CreateInvitationAsync(CreateInvitationRequest request, CancellationToken cancellationToken = default)
    {
        var user = currentUserContext.GetCurrentUser();
        var form = await repository.GetFormAsync(request.FormId, cancellationToken)
                   ?? throw new InvalidOperationException("Form not found.");

        if (!permissionEvaluator.CanManageForm(form, user))
        {
            throw new InvalidOperationException("Current user cannot manage invitations for this form.");
        }

        var existingInvitations = await repository.GetInvitationsAsync(request.FormId, cancellationToken);
        var duplicatePending = existingInvitations.Any(i =>
            i.Status == InvitationStatus.Pending &&
            i.ExpiresUtc > DateTimeOffset.UtcNow &&
            i.Role == request.Role &&
            string.Equals(i.Email, request.Email, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(i.ScopeType, request.ScopeType, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(i.ScopeValue ?? string.Empty, request.ScopeValue ?? string.Empty, StringComparison.OrdinalIgnoreCase));

        if (duplicatePending)
        {
            throw new InvalidOperationException("A pending invitation already exists for this user and scope.");
        }

        if (string.IsNullOrWhiteSpace(request.Email))
        {
            throw new InvalidOperationException("Invitation email is required.");
        }

        if (request.ValidFor <= TimeSpan.Zero || request.ValidFor > TimeSpan.FromDays(30))
        {
            throw new InvalidOperationException("Invitation validity must be between 1 second and 30 days.");
        }

        var invitation = new FormInvitation
        {
            FormId = request.FormId,
            Email = request.Email.Trim(),
            Role = request.Role,
            ScopeType = string.IsNullOrWhiteSpace(request.ScopeType) ? "Form" : request.ScopeType,
            ScopeValue = request.ScopeValue,
            Token = Convert.ToBase64String(Guid.NewGuid().ToByteArray())
                .Replace('+', '-')
                .Replace('/', '_')
                .TrimEnd('='),
            ExpiresUtc = DateTimeOffset.UtcNow.Add(request.ValidFor),
            Status = InvitationStatus.Pending,
            CreatedByUserId = user.UserId,
            CreatedUtc = DateTimeOffset.UtcNow
        };

        await repository.SaveInvitationAsync(invitation, cancellationToken);
        metadataCache.InvalidateForms();
        await emailNotifier.NotifyInvitationCreatedAsync(form, invitation, cancellationToken);
        return invitation;
    }

    public Task<IReadOnlyList<FormInvitation>> GetInvitationsAsync(Guid formId, CancellationToken cancellationToken = default) =>
        repository.GetInvitationsAsync(formId, cancellationToken);

    public async Task<FormInvitation> AcceptInvitationAsync(string token, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new InvalidOperationException("Invitation token is required.");
        }

        var user = currentUserContext.GetCurrentUser();
        if (!user.IsAuthenticated)
        {
            throw new InvalidOperationException("Current user must be authenticated to accept invitations.");
        }

        var invitation = await repository.GetInvitationByTokenAsync(token, cancellationToken)
                         ?? throw new InvalidOperationException("Invitation not found.");

        if (invitation.Status != InvitationStatus.Pending)
        {
            throw new InvalidOperationException("Invitation is no longer pending.");
        }

        if (invitation.ExpiresUtc <= DateTimeOffset.UtcNow)
        {
            invitation.Status = InvitationStatus.Expired;
            invitation.UpdatedUtc = DateTimeOffset.UtcNow;
            invitation.UpdatedByUserId = user.UserId;
            await repository.SaveInvitationAsync(invitation, cancellationToken);
            metadataCache.InvalidateForms();
            throw new InvalidOperationException("Invitation has expired.");
        }

        var form = await repository.GetFormAsync(invitation.FormId, cancellationToken)
                   ?? throw new InvalidOperationException("Form not found.");

        var existing = form.Permissions.FirstOrDefault(p => p.UserId == user.UserId);
        if (existing is null)
        {
            form.Permissions.Add(new FormPermissionGrant
            {
                UserId = user.UserId,
                DisplayName = user.DisplayName,
                Role = invitation.Role,
                ScopeType = invitation.ScopeType,
                ScopeValue = invitation.ScopeValue
            });
        }
        else
        {
            existing.Role = invitation.Role;
            existing.ScopeType = invitation.ScopeType;
            existing.ScopeValue = invitation.ScopeValue;
        }

        await repository.SaveFormAsync(form, cancellationToken);
        metadataCache.InvalidateForms();

        invitation.Status = InvitationStatus.Accepted;
        invitation.UpdatedUtc = DateTimeOffset.UtcNow;
        invitation.UpdatedByUserId = user.UserId;
        await repository.SaveInvitationAsync(invitation, cancellationToken);
        metadataCache.InvalidateForms();
        await emailNotifier.NotifyInvitationAcceptedAsync(form, invitation, cancellationToken);
        return invitation;
    }

    public async Task<FormInvitation> RevokeInvitationAsync(Guid invitationId, CancellationToken cancellationToken = default)
    {
        var user = currentUserContext.GetCurrentUser();
        var invitation = await repository.GetInvitationAsync(invitationId, cancellationToken)
                         ?? throw new InvalidOperationException("Invitation not found.");

        var form = await repository.GetFormAsync(invitation.FormId, cancellationToken)
                   ?? throw new InvalidOperationException("Form not found.");
        if (!permissionEvaluator.CanManageForm(form, user))
        {
            throw new InvalidOperationException("Current user cannot revoke invitations for this form.");
        }

        invitation.Status = InvitationStatus.Revoked;
        invitation.UpdatedByUserId = user.UserId;
        invitation.UpdatedUtc = DateTimeOffset.UtcNow;
        await repository.SaveInvitationAsync(invitation, cancellationToken);
        metadataCache.InvalidateForms();
        await emailNotifier.NotifyInvitationRevokedAsync(form, invitation, cancellationToken);
        return invitation;
    }

    private static FormPermissionGrant NormalizeDraftPermissionGrant(FormPermissionGrant grant)
    {
        var normalizedScopeType = NormalizePermissionScopeType(grant.ScopeType);
        var normalizedScopeValue = (grant.ScopeValue ?? string.Empty).Trim();
        var normalizedDisplayName = (grant.DisplayName ?? string.Empty).Trim();
        var normalizedUserId = grant.UserId;

        if (normalizedScopeType.Equals("UserEmail", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(normalizedScopeValue) || !normalizedScopeValue.Contains('@'))
            {
                throw new InvalidOperationException("A valid email address is required for user permission grants.");
            }

            normalizedScopeValue = normalizedScopeValue.ToLowerInvariant();
            normalizedUserId = CreateSyntheticScopeUserId(normalizedScopeType, normalizedScopeValue);
            if (string.IsNullOrWhiteSpace(normalizedDisplayName))
            {
                normalizedDisplayName = normalizedScopeValue;
            }
        }
        else if (normalizedScopeType.Equals("Division", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(normalizedScopeValue))
            {
                throw new InvalidOperationException("Division code or name is required for division permission grants.");
            }

            normalizedUserId = CreateSyntheticScopeUserId(normalizedScopeType, normalizedScopeValue);
            if (string.IsNullOrWhiteSpace(normalizedDisplayName))
            {
                normalizedDisplayName = $"Division: {normalizedScopeValue}";
            }
        }
        else if (normalizedUserId == Guid.Empty)
        {
            throw new InvalidOperationException("User id is required for this permission scope.");
        }

        if (string.IsNullOrWhiteSpace(normalizedDisplayName))
        {
            normalizedDisplayName = normalizedUserId.ToString("D");
        }

        return new FormPermissionGrant
        {
            UserId = normalizedUserId,
            DisplayName = normalizedDisplayName,
            Role = grant.Role,
            ScopeType = normalizedScopeType,
            ScopeValue = normalizedScopeValue
        };
    }

    private static void EnsureCreatorOwnerGrant(FormAggregate form, UserProfile user)
    {
        var creatorGrant = form.Permissions.FirstOrDefault(p => p.UserId == form.OwnerUserId);
        if (creatorGrant is not null)
        {
            creatorGrant.Role = FormPermissionRole.Owner;
            creatorGrant.ScopeType = "Form";
            creatorGrant.ScopeValue = null;
            return;
        }

        form.Permissions.Add(new FormPermissionGrant
        {
            UserId = form.OwnerUserId,
            DisplayName = string.IsNullOrWhiteSpace(user.DisplayName) ? "Form owner" : user.DisplayName,
            Role = FormPermissionRole.Owner,
            ScopeType = "Form"
        });
    }

    private static string NormalizePermissionScopeType(string? scopeType)
    {
        var value = string.IsNullOrWhiteSpace(scopeType) ? "Form" : scopeType.Trim();
        if (value.Equals("Form", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("Global", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("UserEmail", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("Division", StringComparison.OrdinalIgnoreCase))
        {
            return value;
        }

        throw new InvalidOperationException($"Unsupported permission scope '{value}'.");
    }

    private static Guid CreateSyntheticScopeUserId(string scopeType, string scopeValue)
    {
        var bytes = MD5.HashData(Encoding.UTF8.GetBytes($"formscope:{scopeType}:{scopeValue.ToLowerInvariant()}"));
        return new Guid(bytes);
    }

    private static FormAggregate CreateEmptyForm(UserProfile user)
    {
        if (!user.IsAuthenticated)
        {
            throw new InvalidOperationException("Anonymous users cannot create forms.");
        }

        var form = new FormAggregate
        {
            OwnerUserId = user.UserId,
            Name = "",
            Description = "",
            Key = $"form-{Guid.NewGuid():N}"
        };

        form.Publication.Slug = form.Key;
        form.DraftDefinition = DemoFormFactory.CreateDefaultDefinition();
        return form;
    }

    private async Task<Dictionary<string, string?>> ResolvePrefillAnswersCoreAsync(
        FormDefinition definition,
        IReadOnlyDictionary<string, string?>? existingAnswers,
        string? subjectEmail,
        bool includeClaimProviders,
        CancellationToken cancellationToken)
    {
        var user = currentUserContext.GetCurrentUser();
        var answers = existingAnswers is null
            ? new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string?>(existingAnswers, StringComparer.OrdinalIgnoreCase);

        foreach (var field in definition.EnumerateFields().Where(field => field.Kind != FormFieldKind.Group))
        {
            if (field.Prefill.ApplyWhenEmpty &&
                answers.TryGetValue(field.Id, out var existingValue) &&
                !string.IsNullOrWhiteSpace(existingValue))
            {
                continue;
            }

            var value = await ResolvePrefillValueAsync(definition, field, user, answers, subjectEmail, includeClaimProviders, cancellationToken);
            if (!string.IsNullOrWhiteSpace(value))
            {
                answers[field.Id] = value;
            }
        }

        return answers;
    }

    private async Task<string?> ResolvePrefillValueAsync(
        FormDefinition definition,
        FormFieldDefinition field,
        UserProfile user,
        IReadOnlyDictionary<string, string?> answers,
        string? subjectEmail,
        bool includeClaimProviders,
        CancellationToken cancellationToken)
    {
        if (!includeClaimProviders && field.Prefill.Source == PrefillSourceKind.Claim)
        {
            return null;
        }

        var provider = prefillProviders.FirstOrDefault(provider =>
            ProviderMatches(field.Prefill, provider) &&
            provider.CanResolve(field.Prefill));

        if (provider is null)
        {
            return null;
        }

        return await provider.ResolveAsync(new FormPrefillRequest
        {
            Definition = definition,
            Field = field,
            Requester = user,
            SubjectEmail = subjectEmail,
            ExistingAnswers = answers
        }, cancellationToken);
    }

    private static bool ProviderMatches(FormFieldPrefillDefinition prefill, IFormPrefillProvider provider)
    {
        if (prefill.Source == PrefillSourceKind.Custom)
        {
            return !string.IsNullOrWhiteSpace(prefill.ProviderKey) &&
                   string.Equals(prefill.ProviderKey, provider.ProviderKey, StringComparison.OrdinalIgnoreCase);
        }

        return string.IsNullOrWhiteSpace(prefill.ProviderKey) ||
               string.Equals(prefill.ProviderKey, provider.ProviderKey, StringComparison.OrdinalIgnoreCase);
    }

    private void ValidateDefinitionForPublish(FormDefinition definition)
    {
        if (definition.SchemaVersion <= 0 || definition.SchemaVersion > FormDefinition.CurrentSchemaVersion)
        {
            throw new InvalidOperationException("Draft definition schema version is invalid for publish.");
        }

        ValidateLocalizationPayload(definition);
        SanitizeAndValidateBranding(definition.Branding);
        if (IsTemplatedFormEnabled(definition))
            GetHandoffSteps(definition);
        var actions = WorkflowActionConfiguration.Read(definition);
        if (actions.Count > 0)
        {
            if (workflowActionDispatcher is null)
                throw new InvalidOperationException("Workflow action validation is not configured.");
            workflowActionDispatcher.Validate(actions, definition);
        }

        if (definition.Sections.Count == 0)
        {
            throw new InvalidOperationException("At least one section is required before publish.");
        }

        var sectionIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var fieldIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var section in definition.Sections)
        {
            if (string.IsNullOrWhiteSpace(section.Id))
            {
                throw new InvalidOperationException("Section id is required.");
            }

            if (!sectionIds.Add(section.Id))
            {
                throw new InvalidOperationException($"Duplicate section id '{section.Id}' found.");
            }

            if (!Enum.IsDefined(section.TitleSize) || !Enum.IsDefined(section.TitleAlignment))
            {
                throw new InvalidOperationException($"Section '{section.Title}' has invalid title formatting.");
            }

            if (section.Fields.Count == 0)
            {
                throw new InvalidOperationException($"Section '{section.Title}' must include at least one field.");
            }

            foreach (var field in section.EnumerateFields())
            {
                if (string.IsNullOrWhiteSpace(field.Id))
                {
                    throw new InvalidOperationException("Field id is required.");
                }

                if (!fieldIds.Add(field.Id))
                {
                    throw new InvalidOperationException($"Duplicate field id '{field.Id}' found.");
                }

                if (field.Kind == FormFieldKind.Group && field.Fields.Count == 0)
                {
                    throw new InvalidOperationException($"Group '{field.Label}' must include at least one child field.");
                }

                if (field.Kind != FormFieldKind.Group && field.Fields.Count > 0)
                {
                    throw new InvalidOperationException($"Field '{field.Label}' cannot contain child fields unless it is a Group.");
                }

                if (definition.FormType == FormType.Guide && field.Kind is FormFieldKind.Signature or FormFieldKind.File)
                {
                    throw new InvalidOperationException($"Field '{field.Label}' cannot be a {field.Kind} field because instructional guides do not collect responses.");
                }

                if (!string.IsNullOrWhiteSpace(field.RegexPattern))
                {
                    try
                    {
                        _ = new Regex(field.RegexPattern);
                    }
                    catch (ArgumentException)
                    {
                        throw new InvalidOperationException($"Field '{field.Label}' has an invalid regex pattern.");
                    }
                }

                if (field.Kind == FormFieldKind.RepeatableList)
                {
                    if (field.MinItems is < 0)
                    {
                        throw new InvalidOperationException($"Field '{field.Label}' minimum item count cannot be negative.");
                    }

                    if (field.MaxItems is < 1)
                    {
                        throw new InvalidOperationException($"Field '{field.Label}' maximum item count must be at least one.");
                    }

                    if (field.DefaultItems is < 0)
                    {
                        throw new InvalidOperationException($"Field '{field.Label}' default item count cannot be negative.");
                    }

                    if (field.MinItems.HasValue && field.MaxItems.HasValue && field.MinItems.Value > field.MaxItems.Value)
                    {
                        throw new InvalidOperationException($"Field '{field.Label}' minimum item count cannot exceed maximum item count.");
                    }

                    if (field.DefaultItems.HasValue && field.MaxItems.HasValue && field.DefaultItems.Value > field.MaxItems.Value)
                    {
                        throw new InvalidOperationException($"Field '{field.Label}' default item count cannot exceed maximum item count.");
                    }

                    if (field.RepeatableColumnsPerItem is < 1)
                    {
                        throw new InvalidOperationException($"Field '{field.Label}' columns per item must be at least one.");
                    }

                    if (field.RepeatableColumns.Count > 0)
                    {
                        if (field.RepeatableColumnsPerItem.HasValue && field.RepeatableColumnsPerItem.Value > field.RepeatableColumns.Count)
                        {
                            throw new InvalidOperationException($"Field '{field.Label}' columns per item cannot exceed total repeatable columns.");
                        }

                        var columnIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var column in field.RepeatableColumns)
                        {
                            if (string.IsNullOrWhiteSpace(column.Id))
                            {
                                throw new InvalidOperationException($"Field '{field.Label}' contains a repeatable column with an empty id.");
                            }

                            if (!columnIds.Add(column.Id))
                            {
                                throw new InvalidOperationException($"Field '{field.Label}' contains duplicate repeatable column id '{column.Id}'.");
                            }

                            if (string.IsNullOrWhiteSpace(column.Label))
                            {
                                throw new InvalidOperationException($"Field '{field.Label}' column '{column.Id}' must have a label.");
                            }

                            if (column.WidthUnits is < 1 or > 12)
                            {
                                throw new InvalidOperationException($"Field '{field.Label}' column '{column.Label}' width must be between 1 and 12.");
                            }

                            if (column.Kind == RepeatableColumnKind.Select)
                            {
                                if (column.Options.Count == 0)
                                {
                                    throw new InvalidOperationException($"Field '{field.Label}' select column '{column.Label}' must define at least one option.");
                                }

                                var optionValues = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                                foreach (var option in column.Options)
                                {
                                    if (string.IsNullOrWhiteSpace(option.Value))
                                    {
                                        throw new InvalidOperationException($"Field '{field.Label}' select column '{column.Label}' includes an option with empty value.");
                                    }

                                    if (!optionValues.Add(option.Value))
                                    {
                                        throw new InvalidOperationException($"Field '{field.Label}' select column '{column.Label}' contains duplicate option values.");
                                    }
                                }
                            }
                        }
                    }
                }

                if (field.Kind == FormFieldKind.RankedChoice)
                {
                    if (field.Options.Count < 2)
                    {
                        throw new InvalidOperationException($"Field '{field.Label}' must define at least two options for ranked choice.");
                    }

                    var rankedOptionValues = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var option in field.Options)
                    {
                        if (string.IsNullOrWhiteSpace(option.Value))
                        {
                            throw new InvalidOperationException($"Field '{field.Label}' includes a ranked choice option with an empty value.");
                        }

                        if (!rankedOptionValues.Add(option.Value))
                        {
                            throw new InvalidOperationException($"Field '{field.Label}' contains duplicate ranked choice option values.");
                        }
                    }

                    if (field.RankCount.HasValue)
                    {
                        if (field.RankCount.Value < 1)
                        {
                            throw new InvalidOperationException($"Field '{field.Label}' rank count must be at least one.");
                        }

                        if (field.RankCount.Value > field.Options.Count)
                        {
                            throw new InvalidOperationException($"Field '{field.Label}' rank count cannot exceed the number of options.");
                        }
                    }
                }

                if (field.Kind == FormFieldKind.Number)
                {
                    if (field.NumberDisplayKind == NumberDisplayKind.Unit && string.IsNullOrWhiteSpace(field.NumberUnit))
                    {
                        throw new InvalidOperationException($"Field '{field.Label}' number unit label is required when display kind is Unit.");
                    }

                    if (field.MinValue.HasValue && field.MaxValue.HasValue && field.MinValue.Value > field.MaxValue.Value)
                    {
                        throw new InvalidOperationException($"Field '{field.Label}' minimum value cannot exceed maximum value.");
                    }

                    if (field.NumberStep.HasValue && field.NumberStep.Value <= 0)
                    {
                        throw new InvalidOperationException($"Field '{field.Label}' number step must be greater than zero.");
                    }
                }

                if ((field.Prefill.Source is PrefillSourceKind.Claim or PrefillSourceKind.Employee) && string.IsNullOrWhiteSpace(field.Prefill.Key))
                {
                    throw new InvalidOperationException($"Field '{field.Label}' prefill key is required.");
                }

                if (field.Prefill.Source == PrefillSourceKind.Custom && string.IsNullOrWhiteSpace(field.Prefill.ProviderKey))
                {
                    throw new InvalidOperationException($"Field '{field.Label}' custom prefill provider key is required.");
                }

                if ((field.Kind is FormFieldKind.Select or FormFieldKind.Radio) && !SelectAnswer.IsEmployeeChoices(field))
                {
                    if (field.Options.Count == 0)
                    {
                        throw new InvalidOperationException($"Field '{field.Label}' must define at least one option.");
                    }

                    var optionValues = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var option in field.Options)
                    {
                        if (string.IsNullOrWhiteSpace(option.Value))
                        {
                            throw new InvalidOperationException($"Field '{field.Label}' includes an option with empty value.");
                        }

                        if (!optionValues.Add(option.Value))
                        {
                            throw new InvalidOperationException($"Field '{field.Label}' contains duplicate option values.");
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(field.DefaultValue) && !SelectAnswer.IsEmployeeChoices(field) &&
                        (field.MultiSelect ? SelectAnswer.Parse(field.DefaultValue).Any(value => !optionValues.Contains(value)) : !optionValues.Contains(field.DefaultValue)))
                    {
                        throw new InvalidOperationException($"Field '{field.Label}' default value must match an option value.");
                    }
                }

                if (field.Kind is FormFieldKind.MatrixSingle or FormFieldKind.MatrixMulti)
                {
                    if (field.MatrixRows.Count == 0)
                    {
                        throw new InvalidOperationException($"Field '{field.Label}' must define at least one matrix row.");
                    }

                    if (field.MatrixColumns.Count == 0)
                    {
                        throw new InvalidOperationException($"Field '{field.Label}' must define at least one matrix column.");
                    }

                    var rowIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var row in field.MatrixRows)
                    {
                        if (string.IsNullOrWhiteSpace(row.Id))
                        {
                            throw new InvalidOperationException($"Field '{field.Label}' includes a matrix row with empty id.");
                        }

                        if (!rowIds.Add(row.Id))
                        {
                            throw new InvalidOperationException($"Field '{field.Label}' contains duplicate matrix row ids.");
                        }

                        if (string.IsNullOrWhiteSpace(row.Label))
                        {
                            throw new InvalidOperationException($"Field '{field.Label}' row '{row.Id}' must have a label.");
                        }
                    }

                    var columnValues = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var column in field.MatrixColumns)
                    {
                        if (string.IsNullOrWhiteSpace(column.Value))
                        {
                            throw new InvalidOperationException($"Field '{field.Label}' includes a matrix column with empty value.");
                        }

                        if (!columnValues.Add(column.Value))
                        {
                            throw new InvalidOperationException($"Field '{field.Label}' contains duplicate matrix column values.");
                        }

                        if (string.IsNullOrWhiteSpace(column.Label))
                        {
                            throw new InvalidOperationException($"Field '{field.Label}' matrix column '{column.Value}' must have a label.");
                        }
                    }
                }

                if (field.Kind == FormFieldKind.Custom)
                {
                    if (string.IsNullOrWhiteSpace(field.CustomKind))
                    {
                        throw new InvalidOperationException($"Field '{field.Label}' must specify a CustomKind when Kind is Custom.");
                    }

                    var handler = customFieldHandlers.FirstOrDefault(h =>
                        string.Equals(h.Kind, field.CustomKind, StringComparison.OrdinalIgnoreCase));
                    handler?.ValidateDefinition(field);
                }
            }
        }

        var handoffStages = IsTemplatedFormEnabled(definition) ? GetHandoffSteps(definition) : [];
        foreach (var section in definition.Sections)
        {
            ValidateVisibilityStageRules(section.VisibilityCondition, section.VisibilityRules, handoffStages);
            foreach (var sectionRef in GetConditionReferences(section.VisibilityCondition, section.VisibilityRules))
            {
                if (!fieldIds.Contains(sectionRef) && !string.Equals(sectionRef, VisibilityEvaluationHelper.CurrentHandoffStageFieldId, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException($"Section '{section.Title}' visibility condition references unknown field '{sectionRef}'.");
                }
            }

            foreach (var field in section.EnumerateFields())
            {
                ValidateVisibilityStageRules(field.VisibilityCondition, field.VisibilityRules, handoffStages);
                foreach (var fieldRef in GetConditionReferences(field.VisibilityCondition, field.VisibilityRules))
                {
                    if (!fieldIds.Contains(fieldRef) && !string.Equals(fieldRef, VisibilityEvaluationHelper.CurrentHandoffStageFieldId, StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException($"Field '{field.Label}' visibility condition references unknown field '{fieldRef}'.");
                    }
                }
            }
        }
    }

    private static void ValidateVisibilityStageRules(string? legacyCondition, VisibilityConditionDefinition? condition, IReadOnlyList<string> stages)
    {
        foreach (var rule in condition?.Rules ?? [])
        {
            if (!string.Equals(rule.FieldId, VisibilityEvaluationHelper.CurrentHandoffStageFieldId, StringComparison.Ordinal)) continue;
            if (rule.Operator is not (VisibilityRuleOperator.Equals or VisibilityRuleOperator.NotEquals) ||
                !stages.Contains(rule.Value, StringComparer.Ordinal))
                throw new InvalidOperationException("Current handoff stage conditions must compare against an existing handoff stage using equals or not equals.");
        }
        var parts = legacyCondition?.Split('=', 2, StringSplitOptions.TrimEntries);
        if (parts?.Length == 2 && parts[0] == VisibilityEvaluationHelper.CurrentHandoffStageFieldId && !stages.Contains(parts[1], StringComparer.Ordinal))
            throw new InvalidOperationException("Current handoff stage conditions must reference an existing handoff stage.");
    }

    private static IEnumerable<string> GetConditionReferences(string? condition, VisibilityConditionDefinition? rules) =>
        ConditionReferenceHelper.GetConditionReferences(condition, rules);

    private static void ValidateLocalizationPayload(FormDefinition definition)
    {
        if (string.IsNullOrWhiteSpace(definition.DefaultCulture))
        {
            throw new InvalidOperationException("Default culture is required.");
        }

        EnsureValidCulture(definition.DefaultCulture, "Default culture");
        ValidateLocalizationMap(definition.LocalizedTitles, "Form localized titles");
        ValidateLocalizationMap(definition.LocalizedDescriptions, "Form localized descriptions");

        foreach (var section in definition.Sections)
        {
            ValidateLocalizationMap(section.LocalizedTitles, $"Section '{section.Title}' localized titles");
            ValidateLocalizationMap(section.LocalizedDescriptions, $"Section '{section.Title}' localized descriptions");

            foreach (var field in section.EnumerateFields())
            {
                ValidateLocalizationMap(field.LocalizedLabels, $"Field '{field.Label}' localized labels");
                ValidateLocalizationMap(field.LocalizedPlaceholders, $"Field '{field.Label}' localized placeholders");
                ValidateLocalizationMap(field.LocalizedHelpTexts, $"Field '{field.Label}' localized help texts");
                ValidateLocalizationMap(field.LocalizedValidationHints, $"Field '{field.Label}' localized validation hints");

                foreach (var option in SelectAnswer.IsEmployeeChoices(field) ? [] : field.Options)
                {
                    ValidateLocalizationMap(option.LocalizedLabels, $"Field '{field.Label}' option '{option.Value}' localized labels");
                }

                foreach (var matrixRow in field.MatrixRows)
                {
                    ValidateLocalizationMap(matrixRow.LocalizedLabels, $"Field '{field.Label}' matrix row '{matrixRow.Id}' localized labels");
                }

                foreach (var matrixColumn in field.MatrixColumns)
                {
                    ValidateLocalizationMap(matrixColumn.LocalizedLabels, $"Field '{field.Label}' matrix column '{matrixColumn.Value}' localized labels");
                }

                foreach (var column in field.RepeatableColumns)
                {
                    ValidateLocalizationMap(column.LocalizedLabels, $"Field '{field.Label}' column '{column.Id}' localized labels");
                    ValidateLocalizationMap(column.LocalizedPlaceholders, $"Field '{field.Label}' column '{column.Id}' localized placeholders");
                }
            }
        }
    }

    private static void ValidateLocalizationMap(IReadOnlyDictionary<string, string> map, string scope)
    {
        foreach (var pair in map)
        {
            if (string.IsNullOrWhiteSpace(pair.Key))
            {
                throw new InvalidOperationException($"{scope} contains an empty culture key.");
            }

            EnsureValidCulture(pair.Key, $"{scope} culture '{pair.Key}'");

            if (string.IsNullOrWhiteSpace(pair.Value))
            {
                throw new InvalidOperationException($"{scope} has empty localized text for culture '{pair.Key}'.");
            }
        }
    }

    private static void EnsureValidCulture(string culture, string scope)
    {
        try
        {
            _ = CultureInfo.GetCultureInfo(culture);
        }
        catch (CultureNotFoundException)
        {
            throw new InvalidOperationException($"{scope} is not a valid culture.");
        }
    }

    private static void SanitizeAndValidateBranding(BrandingDefinition branding)
    {
        branding.LogoUrl = NormalizeHttpAssetUrl(branding.LogoUrl, "Branding logo URL");
        branding.HeroImageUrl = NormalizeHttpAssetUrl(branding.HeroImageUrl, "Branding hero image URL");
        branding.LogoFileRef = NormalizeFileRef(branding.LogoFileRef, "Branding logo file ref");
        branding.HeroImageFileRef = NormalizeFileRef(branding.HeroImageFileRef, "Branding hero image file ref");
        branding.AccentColor = NormalizeColorToken(branding.AccentColor, "Branding accent color", "#0f766e");
        branding.SurfaceColor = NormalizeColorToken(branding.SurfaceColor, "Branding surface color", "#ffffff");
        branding.TextColor = NormalizeColorToken(branding.TextColor, "Branding text color", "#124040");
        branding.ButtonRadius = NormalizeRadiusToken(branding.ButtonRadius, "Branding button radius");
        branding.HeroText = (branding.HeroText ?? string.Empty).Trim();
    }

    private static string NormalizeHttpAssetUrl(string? raw, string scope)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var value = raw.Trim();
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            throw new InvalidOperationException($"{scope} must be an absolute http/https URL.");
        }

        return uri.ToString();
    }

    private static string NormalizeFileRef(string? raw, string scope)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var value = raw.Trim();
        if (value.Length > 256 || value.Contains("..", StringComparison.Ordinal) || value.StartsWith('/'))
        {
            throw new InvalidOperationException($"{scope} is invalid.");
        }

        if (!Regex.IsMatch(value, "^[A-Za-z0-9_./-]+$"))
        {
            throw new InvalidOperationException($"{scope} can only include letters, numbers, underscore, dot, slash, and dash.");
        }

        return value;
    }

    private static string NormalizeColorToken(string? raw, string scope, string fallback)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return fallback;
        }

        var value = raw.Trim();
        if (!Regex.IsMatch(value, "^#[0-9a-fA-F]{6}$"))
        {
            throw new InvalidOperationException($"{scope} must be a 6-digit hex color (for example #0f766e).");
        }

        return value.ToLowerInvariant();
    }

    private static string NormalizeRadiusToken(string? raw, string scope)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "999px";
        }

        var value = raw.Trim().ToLowerInvariant();
        if (!Regex.IsMatch(value, "^(0|[0-9]{1,3}(px|rem|%))$"))
        {
            throw new InvalidOperationException($"{scope} must be 0 or a numeric px/rem/% value.");
        }

        return value;
    }

    private static EntryQueryOptions NormalizeQueryOptions(EntryQueryOptions options)
    {
        options.Offset = Math.Max(0, options.Offset);
        if (options.Limit <= 0)
        {
            options.Limit = DefaultAdminEntryPageSize;
        }
        else
        {
            options.Limit = Math.Min(options.Limit, 500);
        }

        return options;
    }

    private async Task NotifyPendingApproverAssignmentsAsync(FormAggregate form, EntryRecord entry, CancellationToken cancellationToken)
    {
        if (entry.Status != EntryStatus.NeedsApproval)
        {
            return;
        }

        var pending = entry.ApprovalSteps
            .Where(s => s.Status == ApprovalStepStatus.Pending)
            .OrderBy(s => s.Order)
            .FirstOrDefault();

        if (pending is null)
        {
            return;
        }

        var key = $"assigned:{entry.Id}:{pending.Id}";
        var correlationId = await emailNotifier.NotifyApproverAssignedAsync(form, entry, pending, key, cancellationToken);
        if (!string.IsNullOrWhiteSpace(correlationId))
        {
            var user = currentUserContext.GetCurrentUser();
            entry.ApprovalAuditTrail.Add(new ApprovalAuditEvent
            {
                Action = ApprovalAuditAction.GraphApproverAssigned,
                ApprovalStepId = pending.Id,
                ActorUserId = user.UserId,
                ActorDisplayName = user.DisplayName,
                CorrelationId = correlationId,
                OccurredUtc = DateTimeOffset.UtcNow
            });
            await repository.SaveEntryAsync(entry, cancellationToken);
            metadataCache.InvalidateForms();
        }
    }

    // ── Analytics ─────────────────────────────────────────────────────────────

    public async Task TrackFormAnalyticsAsync(TrackFormAnalyticsRequest request, CancellationToken cancellationToken = default)
    {
        switch (request.Event)
        {
            case FormAnalyticsEvent.View:
                await analyticsStore.TrackViewAsync(request.FormId, cancellationToken);
                break;
            case FormAnalyticsEvent.Start:
                await analyticsStore.TrackStartAsync(request.FormId, cancellationToken);
                break;
            case FormAnalyticsEvent.Submission:
                var completionTime = request.CompletionSeconds.HasValue
                    ? (TimeSpan?)TimeSpan.FromSeconds(request.CompletionSeconds.Value)
                    : null;
                await analyticsStore.TrackSubmissionAsync(request.FormId, completionTime, cancellationToken);
                break;
            case FormAnalyticsEvent.Abandon:
                await analyticsStore.TrackAbandonAsync(request.FormId, cancellationToken);
                break;
        }
    }

    public async Task<FormAnalyticsViewModel?> GetFormAnalyticsAsync(Guid formId, CancellationToken cancellationToken = default)
    {
        var form = await repository.GetFormAsync(formId, cancellationToken, includeArchived: true);
        if (form is null || form.IsArchived)
        {
            return null;
        }
        var user = currentUserContext.GetCurrentUser();
        if (!permissionEvaluator.CanManageForm(form, user) && !user.Roles.Contains(FormPermissionRole.Admin))
        {
            return null;
        }
        var summary = await analyticsStore.GetSummaryAsync(formId, cancellationToken);
        return new FormAnalyticsViewModel { Form = form, Summary = summary };
    }

    private const string FormSettingsMetadataKey = "form.settings";
    private const string FieldSettingsMetadataKey = "field.settings";
    private const string TemplatedInitiatorEmailKey = "__templated.initiatorEmail";
    private const string TemplatedInitiatorNameKey = "__templated.initiatorName";
    private const string TemplatedRecipientEmailKey = "__templated.recipientEmail";
    private static readonly string[] TemplatedMetadataKeys =
    [
        TemplatedInitiatorEmailKey,
        TemplatedInitiatorNameKey,
        TemplatedRecipientEmailKey,
        "__templated.recipientName",
        "__templated.handoffUtc"
    ];

    private static bool IsTemplatedFormEnabled(FormDefinition definition)
    {
        if (!definition.Metadata.TryGetValue(FormSettingsMetadataKey, out var settingsJson) || string.IsNullOrWhiteSpace(settingsJson)) return false;
        try
        {
            using var doc = JsonDocument.Parse(settingsJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new InvalidOperationException("Invalid form settings configuration.");
            if (!root.TryGetProperty("templatedFormEnabled", out var flag) && !root.TryGetProperty("TemplatedFormEnabled", out flag)) return false;
            if (flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new InvalidOperationException("Invalid templated form setting.");
            return flag.ValueKind == JsonValueKind.True;
        }
        catch (JsonException ex) { throw new InvalidOperationException("Invalid form settings configuration.", ex); }
    }

    private static string GetFieldEditableBy(FormFieldDefinition field)
    {
        if (field.Metadata is null || !field.Metadata.TryGetValue(FieldSettingsMetadataKey, out var json) || string.IsNullOrWhiteSpace(json)) return "Any";
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new InvalidOperationException("Invalid field settings configuration.");
            if (!root.TryGetProperty("editableBy", out var value) && !root.TryGetProperty("EditableBy", out value)) return "Any";
            if (value.ValueKind != JsonValueKind.String) throw new InvalidOperationException("Invalid field editableBy configuration.");
            var role = value.GetString();
            return string.IsNullOrWhiteSpace(role) ? "Any" : role.Trim();
        }
        catch (JsonException ex) { throw new InvalidOperationException("Invalid field settings configuration.", ex); }
    }

    private const string HandoffStepIdKey = VisibilityEvaluationHelper.CurrentHandoffStageFieldId;

    private static string StageAssignmentEmailKey(string stageId) => HandoffAssignments.EmailKey(stageId);
    private static string StageAssignmentNameKey(string stageId) => HandoffAssignments.NameKey(stageId);

    private static void SetStageAssignment(IDictionary<string, string?> answers, string stageId, string? email, string? name)
    {
        if (string.IsNullOrWhiteSpace(email)) throw new InvalidOperationException("A stage assignment requires an email address.");
        answers[StageAssignmentEmailKey(stageId)] = email.Trim();
        answers[StageAssignmentNameKey(stageId)] = string.IsNullOrWhiteSpace(name) ? email.Trim() : name.Trim();
    }

    private static void ClearStageAssignment(IDictionary<string, string?> answers, string stageId)
    {
        answers.Remove(StageAssignmentEmailKey(stageId));
        answers.Remove(StageAssignmentNameKey(stageId));
    }

    private static void ClearStageAssignmentsAfter(IDictionary<string, string?> answers, IReadOnlyList<string> steps, int targetIndex)
    {
        foreach (var stage in steps.Skip(targetIndex + 1)) ClearStageAssignment(answers, stage);
    }

    private static void InvalidateDraftApprovals(EntryRecord entry)
    {
        foreach (var step in entry.ApprovalSteps.Where(step => step.IsPreSubmission && step.Status == ApprovalStepStatus.Approved))
        {
            step.Status = ApprovalStepStatus.Pending;
            step.Signature = null;
            step.CompletedUtc = null;
        }
    }

    private static bool IsReservedMetadata(string key) =>
        key.StartsWith("__handoff.", StringComparison.OrdinalIgnoreCase) || key.StartsWith("__templated.", StringComparison.OrdinalIgnoreCase);

    private static void RejectReservedFileFields(IReadOnlyList<SubmittedFileInput> files)
    {
        if (files.Any(f => !string.IsNullOrWhiteSpace(f.FieldId) && IsReservedMetadata(f.FieldId)))
            throw new InvalidOperationException("File field IDs cannot use reserved handoff metadata prefixes.");
    }

    private static void StripReservedMetadata(IDictionary<string, string?> answers)
    {
        foreach (var key in answers.Keys.Where(IsReservedMetadata).ToList()) answers.Remove(key);
    }

    private static void RestoreReservedMetadata(IReadOnlyDictionary<string, string?>? stored, IDictionary<string, string?> answers)
    {
        StripReservedMetadata(answers);
        if (stored is null) return;
        foreach (var item in stored.Where(item => IsReservedMetadata(item.Key))) answers[item.Key] = item.Value;
    }

    private static bool HasWorkflowMetadata(IReadOnlyDictionary<string, string?> answers) => answers.Keys.Any(IsReservedMetadata);

    private static Dictionary<string, string?> MergeAnswers(IReadOnlyDictionary<string, string?>? stored, IReadOnlyDictionary<string, string?> incoming)
    {
        var result = stored is null ? new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) : new Dictionary<string, string?>(stored, StringComparer.OrdinalIgnoreCase);
        foreach (var item in incoming) result[item.Key] = item.Value;
        return result;
    }

    private static List<EntryFileRecord> MergeFiles(IReadOnlyList<EntryFileRecord>? stored, IReadOnlyList<SubmittedFileInput> incoming, IReadOnlyDictionary<string, string?> incomingAnswers, UserProfile user, int revision)
    {
        var replacedFields = incoming.Where(f => !string.IsNullOrWhiteSpace(f.FieldId)).Select(f => f.FieldId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var clearedFields = incomingAnswers.Where(a => string.IsNullOrWhiteSpace(a.Value)).Select(a => a.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = stored?.Where(f => !replacedFields.Contains(f.FieldId) && !clearedFields.Contains(f.FieldId)).ToList() ?? [];
        result.AddRange(EntryFileMapper.MapFiles(incoming, user.UserId, user.Email, revision));
        return result;
    }

    private static void EnforceFileRemovalPermissions(FormDefinition definition, string actor, IReadOnlyList<string> steps, IReadOnlyDictionary<string, string?> incoming, IReadOnlyList<EntryFileRecord>? stored)
    {
        foreach (var file in stored ?? [])
        {
            var clear = incoming.Any(a => string.Equals(a.Key, file.FieldId, StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(a.Value));
            if (!clear) continue;
            var field = definition.EnumerateFields().FirstOrDefault(f => string.Equals(f.Id, file.FieldId, StringComparison.OrdinalIgnoreCase));
            if (field is null || !CanEditFieldForRole(GetFieldEditableBy(field), actor, steps))
                throw new InvalidOperationException("File field is not editable by the current user in templated workflow.");
        }
    }

    private Task SaveWorkflowDraftAsync(EntryRecord entry, byte[]? expectedToken, CancellationToken cancellationToken)
    {
        if (expectedToken is null || expectedToken.Length == 0)
            throw new InvalidOperationException("The draft has no concurrency token. Reload and retry.");
        return repository.SaveDraftEntryIfUnchangedAsync(entry, expectedToken, cancellationToken);
    }

    private static void EnsureWorkflowIdentity(UserProfile user)
    {
        if (!user.IsAuthenticated || string.IsNullOrWhiteSpace(user.Email)) throw new InvalidOperationException("An authenticated email is required for handoff workflows.");
    }

    private static void EnsureDraftVersion(EntryRecord draft, FormVersionRecord version)
    {
        if (draft.FormVersionId != version.Id) throw new InvalidOperationException("This workflow draft belongs to an earlier published form version and cannot be changed.");
    }

    private string? GetHandoffUpgradeIncompatibility(FormDefinition previous, FormDefinition current, EntryRecord draft, UserProfile user,
        Dictionary<string, string?> upgradedAnswers, Dictionary<string, string> fieldRenames)
    {
        try
        {
            if (!IsTemplatedFormEnabled(previous) || !IsTemplatedFormEnabled(current))
                return "The handoff workflow is no longer available.";
            var oldSteps = GetHandoffSteps(previous);
            var newSteps = GetHandoffSteps(current);
            if (!oldSteps.SequenceEqual(newSteps, StringComparer.Ordinal))
                return "The handoff stages or their conditions have changed.";
            if (draft.ApprovalSteps.Any(step => step.Status == ApprovalStepStatus.Approved) &&
                !string.Equals(GetApprovalConfigurationFingerprint(previous), GetApprovalConfigurationFingerprint(current), StringComparison.Ordinal))
                return "Approval routing changed after a draft approval.";
            var actor = oldSteps.Count > 0
                ? ResolveHandoffStep(oldSteps, draft.Answers)
                : ResolveTemplatedActorRole(user, draft.Answers, draft.Answers);

            var oldFields = previous.EnumerateFields().ToList();
            var newFields = current.EnumerateFields().ToList();
            if (oldFields.Any(f => string.IsNullOrWhiteSpace(f.Id)) || newFields.Any(f => string.IsNullOrWhiteSpace(f.Id)) ||
                oldFields.Select(f => f.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != oldFields.Count ||
                newFields.Select(f => f.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != newFields.Count)
                return "The form contains invalid or duplicate field identifiers.";
            var conversionError = PrepareHandoffUpgradeAnswers(draft, oldFields, newFields, upgradedAnswers, fieldRenames);
            if (conversionError is not null) return conversionError;
            var oldConditions = ReadHandoffConditions(previous, oldSteps);
            var newConditions = ReadHandoffConditions(current, newSteps);
            foreach (var (stage, condition) in oldConditions)
            {
                var wasActive = conditionEvaluator.IsVisible(condition, draft.Answers);
                foreach (var rule in condition.Rules)
                {
                    var oldField = oldFields.First(f => string.Equals(f.Id, rule.FieldId, StringComparison.OrdinalIgnoreCase));
                    if (fieldRenames.TryGetValue(rule.FieldId, out var renamed)) rule.FieldId = renamed;
                    var newField = newFields.FirstOrDefault(f => string.Equals(f.Id, rule.FieldId, StringComparison.OrdinalIgnoreCase));
                    if (newField is not null && rule.Value is not null &&
                        (rule.Operator is VisibilityRuleOperator.Equals or VisibilityRuleOperator.NotEquals) &&
                        (oldField.Kind is FormFieldKind.Select or FormFieldKind.Radio) && !oldField.MultiSelect &&
                        (newField.Kind is FormFieldKind.Select or FormFieldKind.Radio) && !newField.MultiSelect &&
                        oldField.Options.Any(o => string.Equals(o.Value, rule.Value, StringComparison.Ordinal)) &&
                        TryConvertUpgradeAnswer(oldField, newField, rule.Value, draft.FormId.ToString("N")[^6..] + "-", out var convertedRule))
                        rule.Value = convertedRule;
                }
                if (!newConditions.TryGetValue(stage, out var newCondition) ||
                    JsonSerializer.Serialize(condition) != JsonSerializer.Serialize(newCondition) ||
                    wasActive != conditionEvaluator.IsVisible(newCondition, upgradedAnswers))
                    return "The handoff stages or their conditions have changed.";
            }
            if (oldConditions.Count != newConditions.Count) return "The handoff stages or their conditions have changed.";
            var beforeFormulas = new Dictionary<string, string?>(upgradedAnswers, StringComparer.OrdinalIgnoreCase);
            ApplyFormulaFields(current, upgradedAnswers);
            foreach (var field in newFields.Where(IsFormulaField))
                if (beforeFormulas.TryGetValue(field.Id, out var oldValue) && !string.IsNullOrWhiteSpace(oldValue) &&
                    !string.Equals(oldValue, upgradedAnswers.GetValueOrDefault(field.Id), StringComparison.Ordinal))
                    return $"The calculated question '{field.Label}' would overwrite an existing answer.";
            foreach (var (stage, condition) in ReadHandoffConditions(previous, oldSteps))
                if (conditionEvaluator.IsVisible(condition, draft.Answers) != conditionEvaluator.IsVisible(newConditions[stage], upgradedAnswers))
                    return "The updated answers would change handoff routing.";
            if (draft.ApprovalSteps.Any(step => step.Status == ApprovalStepStatus.Approved) &&
                (!AnswerSetsEqual(draft.Answers, upgradedAnswers) || !ApprovedUpgradeFieldsMatch(previous, current)))
                return "The draft has an approval and its questions or answers would change during upgrade.";

            var existingFieldIds = oldFields.Select(f => fieldRenames.GetValueOrDefault(f.Id, f.Id)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            bool ExistingField(FormFieldDefinition field) => existingFieldIds.Contains(field.Id);
            if (oldSteps.Count > 0)
            {
                var previousConditions = ReadHandoffConditions(previous, oldSteps);
                foreach (var completedStep in oldSteps.Take(oldSteps.IndexOf(actor)))
                {
                    if (HandoffAssignments.Find(draft.Answers, completedStep, oldSteps[0]) is not null ||
                        !previousConditions.TryGetValue(completedStep, out var condition) ||
                        conditionEvaluator.IsVisible(condition, draft.Answers))
                    {
                        EnsureRequiredHandoffFields(current, newSteps, completedStep, upgradedAnswers, ExistingField);
                        ValidateDurationAnswers(current, upgradedAnswers, completedStep, newSteps, ExistingField);
                        ValidateSelectAnswers(current, upgradedAnswers, completedStep, newSteps, ExistingField);
                    }
                }
            }
            else if (actor == "Recipient")
            {
                // Legacy two-party workflows have no return-to-initiator operation.
                EnsureRequiredHandoffFields(current, newSteps, "Initiator", upgradedAnswers);
                ValidateDurationAnswers(current, upgradedAnswers, "Initiator", newSteps);
                ValidateSelectAnswers(current, upgradedAnswers, "Initiator", newSteps);
            }
            return null;
        }
        catch (InvalidOperationException)
        {
            return "The updated form has an invalid handoff configuration or requires answers from an earlier participant.";
        }
    }

    private static string GetApprovalConfigurationFingerprint(FormDefinition definition)
    {
        var approvers = definition.Metadata.GetValueOrDefault("approvers") ?? string.Empty;
        var conditions = string.Empty;
        var assignments = string.Empty;
        if (definition.Metadata.TryGetValue(FormSettingsMetadataKey, out var settingsJson) && !string.IsNullOrWhiteSpace(settingsJson))
        {
            using var settings = JsonDocument.Parse(settingsJson);
            if ((settings.RootElement.TryGetProperty("approverConditionsJson", out var configuredConditions) ||
                 settings.RootElement.TryGetProperty("ApproverConditionsJson", out configuredConditions)) &&
                configuredConditions.ValueKind == JsonValueKind.Object)
                conditions = configuredConditions.GetRawText();
            if ((settings.RootElement.TryGetProperty("approverAssignmentStageIds", out var configuredAssignments) ||
                 settings.RootElement.TryGetProperty("ApproverAssignmentStageIds", out configuredAssignments)) &&
                configuredAssignments.ValueKind == JsonValueKind.Object)
                assignments = configuredAssignments.GetRawText();
        }
        return $"{approvers}\n{conditions}\n{assignments}\n{JsonSerializer.Serialize(definition.ApprovalWorkflow)}";
    }

    private Dictionary<string, string?> PrepareWorkflowRevision(FormDefinition definition, EntryRecord entry, UserProfile user, IReadOnlyDictionary<string, string?> incoming)
    {
        if (!IsTemplatedFormEnabled(definition)) throw new InvalidOperationException("The submission's handoff workflow is no longer available.");
        var steps = GetHandoffSteps(definition);
        EnforceRetainedWorkflowData(definition, entry, incoming);
        var answers = MergeAnswers(entry.Answers, incoming);
        RestoreReservedMetadata(entry.Answers, answers);
        ApplyFormulaFields(definition, answers);
        var actor = steps.Count > 0 ? ResolveHandoffStep(steps, entry.Answers) : ResolveTemplatedActorRole(user, answers, entry.Answers);
        if ((steps.Count > 0 && GetNextActiveHandoffStep(definition, steps, actor, answers) is not null) || (steps.Count == 0 && actor != "Recipient"))
            throw new InvalidOperationException("Only the final active handoff recipient can revise this submission.");
        EnforceTemplatedFieldPermissions(definition, actor, steps, answers, entry.Answers, []);
        return answers;
    }

    private static List<string> GetHandoffSteps(FormDefinition definition)
    {
        if (definition.EnumerateFields().Any(f => IsReservedMetadata(f.Id)))
            throw new InvalidOperationException("Field IDs cannot use reserved handoff metadata prefixes.");
        WorkflowStageReferenceValidator.Validate(definition);
        if (!definition.Metadata.TryGetValue(FormSettingsMetadataKey, out var json) || string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("handoffSteps", out var array)) return [];
            if (array.ValueKind != JsonValueKind.Array) throw new InvalidOperationException("Invalid handoff steps configuration.");
            if (array.GetArrayLength() == 0) return [];
            var ids = new List<string>();
            foreach (var step in array.EnumerateArray())
            {
                if (step.ValueKind != JsonValueKind.Object || !step.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String ||
                    !step.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(id.GetString()) || string.IsNullOrWhiteSpace(name.GetString()) ||
                    id.GetString() != id.GetString()!.Trim() || ids.Contains(id.GetString()!, StringComparer.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Invalid handoff steps configuration.");
                var conversationProperties = step.EnumerateObject().Where(property => string.Equals(property.Name, "conversationEnabled", StringComparison.OrdinalIgnoreCase)).ToList();
                if (conversationProperties.Count > 1 || (conversationProperties.Count == 1 && conversationProperties[0].Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)))
                    throw new InvalidOperationException("Invalid stage conversation setting.");
                var typeProperties = step.EnumerateObject().Where(property => string.Equals(property.Name, "type", StringComparison.OrdinalIgnoreCase)).ToList();
                if (typeProperties.Count > 1) throw new InvalidOperationException("Invalid workflow stage type.");
                if (typeProperties.Count == 1)
                {
                    var type = typeProperties[0].Value;
                    if (type.ValueKind != JsonValueKind.String ||
                        !string.Equals(type.GetString(), nameof(WorkflowStageType.Handoff), StringComparison.OrdinalIgnoreCase))
                    {
                        if (type.ValueKind == JsonValueKind.String && string.Equals(type.GetString(), nameof(WorkflowStageType.Approver), StringComparison.OrdinalIgnoreCase))
                            throw new InvalidOperationException("Approver workflow stages are not supported yet. Use the existing approval configuration.");
                        throw new InvalidOperationException("Invalid workflow stage type.");
                    }
                }
                ids.Add(id.GetString()!);
            }
            if (ids.Count < 2) throw new InvalidOperationException("At least two handoff steps are required.");
            return ids;
        }
        catch (JsonException ex) { throw new InvalidOperationException("Invalid handoff steps configuration.", ex); }
    }

    private static Dictionary<string, VisibilityConditionDefinition> ReadHandoffConditions(FormDefinition definition, IReadOnlyList<string> steps)
    {
        var result = new Dictionary<string, VisibilityConditionDefinition>(StringComparer.Ordinal);
        if (!definition.Metadata.TryGetValue(FormSettingsMetadataKey, out var json) || string.IsNullOrWhiteSpace(json)) return result;
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("handoffSteps", out var array)) return result;
        var fieldIds = definition.EnumerateFields().Select(field => field.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var stage in array.EnumerateArray())
        {
            var id = stage.GetProperty("id").GetString()!;
            if (!stage.TryGetProperty("condition", out var element) || element.ValueKind == JsonValueKind.Null) continue;
            var condition = JsonSerializer.Deserialize<VisibilityConditionDefinition>(element.GetRawText(), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                ?? throw new InvalidOperationException("Invalid handoff routing condition.");
            if (condition.Rules is null || !Enum.IsDefined(condition.Join) || condition.Rules.Any(rule => rule is null || !fieldIds.Contains(rule.FieldId) || !Enum.IsDefined(rule.Operator)))
                throw new InvalidOperationException("Invalid handoff routing condition.");
            if (condition.Rules.Count == 0) continue;
            if (id == steps[0]) throw new InvalidOperationException("The first handoff stage cannot have a routing condition.");
            result.Add(id, condition);
        }
        return result;
    }

    private string? GetNextActiveHandoffStep(FormDefinition definition, IReadOnlyList<string> steps, string currentStep, IReadOnlyDictionary<string, string?> answers)
    {
        var conditions = ReadHandoffConditions(definition, steps);
        var stages = steps.Select(id => new WorkflowStageDefinition
        {
            Id = id,
            Condition = conditions.GetValueOrDefault(id)
        }).ToList();
        return WorkflowStageRouter.FindNext(stages, currentStep, answers, conditionEvaluator)?.Id;
    }

    private void EnsurePriorActiveHandoffStages(FormDefinition definition, IReadOnlyList<string> steps, string currentStep, IReadOnlyDictionary<string, string?> answers)
    {
        var conditions = ReadHandoffConditions(definition, steps);
        var currentIndex = steps.ToList().IndexOf(currentStep);
        if (currentIndex < 0) throw new InvalidOperationException("The draft has an invalid handoff stage.");
        foreach (var stage in steps.Take(currentIndex))
        {
            if (conditions.TryGetValue(stage, out var condition) && !conditionEvaluator.IsVisible(condition, answers)) continue;
            if (condition is not null && HandoffAssignments.Find(answers, stage, steps[0]) is null)
                throw new InvalidOperationException($"An earlier handoff stage '{stage}' now applies. Return the draft to that stage before continuing.");
            EnsureRequiredHandoffFields(definition, steps, stage, answers);
            ValidateDurationAnswers(definition, answers, stage, steps);
            ValidateSelectAnswers(definition, answers, stage, steps);
        }
    }

    private static string ResolveHandoffStep(List<string> steps, IReadOnlyDictionary<string, string?>? stored)
    {
        if (stored is null) return steps[0];
        if (!stored.TryGetValue(HandoffStepIdKey, out var id) || id is null || !steps.Contains(id, StringComparer.Ordinal))
            throw new InvalidOperationException("The draft has an invalid or missing handoff step.");
        return id;
    }

    private static string ResolveTemplatedMetadataValue(IReadOnlyDictionary<string, string?> primary, IReadOnlyDictionary<string, string?>? fallback, string key)
    {
        if (primary.TryGetValue(key, out var primaryValue) && !string.IsNullOrWhiteSpace(primaryValue))
        {
            return primaryValue.Trim();
        }

        if (fallback is not null && fallback.TryGetValue(key, out var fallbackValue) && !string.IsNullOrWhiteSpace(fallbackValue))
        {
            return fallbackValue.Trim();
        }

        return string.Empty;
    }

    private static void EnsureTemplatedInitiatorMetadata(IDictionary<string, string?> answers, UserProfile user)
    {
        if (!answers.TryGetValue(TemplatedInitiatorEmailKey, out var initiatorEmail) || string.IsNullOrWhiteSpace(initiatorEmail))
        {
            answers[TemplatedInitiatorEmailKey] = user.Email;
        }

        if (!answers.TryGetValue(TemplatedInitiatorNameKey, out var initiatorName) || string.IsNullOrWhiteSpace(initiatorName))
        {
            answers[TemplatedInitiatorNameKey] = user.DisplayName;
        }
    }

    private static string ResolveTemplatedActorRole(UserProfile user, IReadOnlyDictionary<string, string?> incomingAnswers, IReadOnlyDictionary<string, string?>? baselineAnswers)
    {
        var recipientEmail = ResolveTemplatedMetadataValue(incomingAnswers, baselineAnswers, TemplatedRecipientEmailKey);
        if (!string.IsNullOrWhiteSpace(recipientEmail) && string.Equals(recipientEmail, user.Email, StringComparison.OrdinalIgnoreCase))
        {
            return "Recipient";
        }

        return "Initiator";
    }

    private void ValidateSelectAnswers(FormDefinition definition, IReadOnlyDictionary<string, string?> answers,
        string? actorRole = null, IReadOnlyList<string>? steps = null, Func<FormFieldDefinition, bool>? include = null)
    {
        var visibilityAnswers = actorRole is not null && steps?.Count > 0
            ? VisibilityEvaluationHelper.WithHandoffStage(answers, actorRole) : answers;
        foreach (var section in definition.Sections.Where(section => VisibilityEvaluationHelper.IsSectionVisible(conditionEvaluator, section, visibilityAnswers)))
        foreach (var field in VisibilityEvaluationHelper.EnumerateVisibleFields(conditionEvaluator, section, visibilityAnswers)
            .Where(field => field.Kind == FormFieldKind.Select && field.MultiSelect && field.Required && !field.ReadOnly
                && (include is null || include(field))
                && (actorRole is null || CanEditFieldForRole(GetFieldEditableBy(field), actorRole, steps ?? []))))
        {
            answers.TryGetValue(field.Id, out var value);
            if (SelectAnswer.Parse(value).Count == 0)
                throw new InvalidOperationException($"Required field '{field.Label}' must be completed.");
        }
    }

    private void ValidateDurationAnswers(FormDefinition definition, IReadOnlyDictionary<string, string?> answers,
        string? actorRole = null, IReadOnlyList<string>? steps = null, Func<FormFieldDefinition, bool>? include = null)
    {
        var visibilityAnswers = actorRole is not null && steps?.Count > 0
            ? VisibilityEvaluationHelper.WithHandoffStage(answers, actorRole) : answers;
        foreach (var section in definition.Sections.Where(section => VisibilityEvaluationHelper.IsSectionVisible(conditionEvaluator, section, visibilityAnswers)))
        {
            foreach (var field in VisibilityEvaluationHelper.EnumerateVisibleFields(conditionEvaluator, section, visibilityAnswers)
                .Where(field => field.Kind == FormFieldKind.Duration
                    && (include is null || include(field))
                    && (actorRole is null || CanEditFieldForRole(GetFieldEditableBy(field), actorRole, steps ?? []))))
            {
                answers.TryGetValue(field.Id, out var value);
                if (string.IsNullOrWhiteSpace(value) && (!field.Required || field.ReadOnly)) continue;
                if (!DateRangeValue.TryParse(value, out var range) || !range.IsComplete)
                    throw new InvalidOperationException($"Duration '{field.Label}' requires valid start and end dates; end cannot precede start.");
            }
        }
    }

    private void EnsureRequiredHandoffFields(FormDefinition definition, IReadOnlyList<string> steps, string actor, IReadOnlyDictionary<string, string?> answers,
        Func<FormFieldDefinition, bool>? include = null)
    {
        var visibilityAnswers = steps.Count > 0 ? VisibilityEvaluationHelper.WithHandoffStage(answers, actor) : answers;
        foreach (var section in definition.Sections)
        {
            if (!VisibilityEvaluationHelper.IsSectionVisible(conditionEvaluator, section, visibilityAnswers)) continue;
            foreach (var field in VisibilityEvaluationHelper.EnumerateVisibleFields(conditionEvaluator, section, visibilityAnswers))
            {
                if (field.Kind == FormFieldKind.Group) continue;
                var informationField = field.Kind == FormFieldKind.Custom &&
                    (string.IsNullOrWhiteSpace(field.CustomKind) || string.Equals(field.CustomKind.Trim(), "information", StringComparison.OrdinalIgnoreCase));
                if ((include is not null && !include(field)) || !field.Required || field.ReadOnly || field.Kind == FormFieldKind.Checkbox || informationField ||
                    !CanEditFieldForRole(GetFieldEditableBy(field), actor, steps)) continue;
                if (!answers.TryGetValue(field.Id, out var value) || string.IsNullOrWhiteSpace(value)
                    || (field.Kind == FormFieldKind.Duration && (!DateRangeValue.TryParse(value, out var range) || !range.IsComplete))
                    || (field.Kind == FormFieldKind.Select && field.MultiSelect && SelectAnswer.Parse(value).Count == 0))
                    throw new InvalidOperationException($"Required field '{field.Label}' must be completed before advancing the handoff.");
            }
        }
    }

    private static bool CanEditFieldForRole(string editableBy, string actorRole, IReadOnlyList<string> steps)
    {
        if (string.Equals(editableBy, "Any", StringComparison.OrdinalIgnoreCase)) return true;
        if (steps.Count == 0) return string.Equals(editableBy, actorRole, StringComparison.OrdinalIgnoreCase);
        if (string.Equals(editableBy, "Initiator", StringComparison.OrdinalIgnoreCase)) return actorRole == steps[0];
        if (string.Equals(editableBy, "Recipient", StringComparison.OrdinalIgnoreCase)) return actorRole == steps[^1];
        return editableBy.StartsWith("Step:", StringComparison.OrdinalIgnoreCase) && string.Equals(editableBy[5..], actorRole, StringComparison.Ordinal);
    }

    private static string? NormalizeFieldValue(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static void EnforceTemplatedFieldPermissions(
        FormDefinition definition,
        string actorRole,
        IReadOnlyList<string> steps,
        IReadOnlyDictionary<string, string?> incomingAnswers,
        IReadOnlyDictionary<string, string?>? baselineAnswers,
        IReadOnlyList<SubmittedFileInput> files)
    {
        var fields = definition.EnumerateFields().Where(field => field.Kind != FormFieldKind.Group).ToList();
        foreach (var file in files)
        {
            var field = fields.FirstOrDefault(f => string.Equals(f.Id, file.FieldId, StringComparison.OrdinalIgnoreCase));
            if (field is null || IsReservedMetadata(field.Id) || IsFormulaField(field) || !CanEditFieldForRole(GetFieldEditableBy(field), actorRole, steps))
                throw new InvalidOperationException("File field is not editable by the current user in templated workflow.");
        }
        foreach (var field in fields)
        {
            if (IsFormulaField(field) || CanEditFieldForRole(GetFieldEditableBy(field), actorRole, steps)) continue;
            incomingAnswers.TryGetValue(field.Id, out var incomingValue);
            string? baselineValue = null;
            if (baselineAnswers is not null) baselineAnswers.TryGetValue(field.Id, out baselineValue);
            if (!string.Equals(NormalizeFieldValue(incomingValue), NormalizeFieldValue(baselineValue), StringComparison.Ordinal))
            {
                var label = string.IsNullOrWhiteSpace(field.Label) ? field.Id : field.Label;
                throw new InvalidOperationException($"Field '{label}' is not editable by the current user in templated workflow.");
            }
        }
    }

    // ── Formula field helpers ────────────────────────────────────────────────

    private static bool IsFormulaField(FormFieldDefinition field) =>
        (field.Kind == FormFieldKind.Calculated || field.Kind == FormFieldKind.Hidden) && !string.IsNullOrWhiteSpace(field.FormulaExpression);

    private void ApplyFormulaFields(FormDefinition definition, Dictionary<string, string?> answers)
    {
        foreach (var field in definition.EnumerateFields().Where(field => field.Kind != FormFieldKind.Group))
        {
            if (IsFormulaField(field))
            {
                answers[field.Id] = formulaEvaluator.Evaluate(field.FormulaExpression!, answers);
            }
        }
    }

    // ── Quiz / scoring helpers ───────────────────────────────────────────────

    private static decimal ComputeQuizScore(FormDefinition definition, IReadOnlyDictionary<string, string?> answers)
    {
        var total = 0m;
        foreach (var field in definition.EnumerateFields().Where(field => field.Kind != FormFieldKind.Group))
        {
            if (!answers.TryGetValue(field.Id, out var answer) || answer is null)
            {
                continue;
            }

            // Per-option points (Radio, Select, Checkbox)
            var selected = field.Kind == FormFieldKind.Select
                ? (field.MultiSelect ? SelectAnswer.Parse(answer) : [answer])
                : answer.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            foreach (var option in SelectAnswer.IsEmployeeChoices(field) ? [] : field.Options)
            {
                if (option.Points.HasValue &&
                    selected.Any(v => string.Equals(v, option.Value, StringComparison.OrdinalIgnoreCase)))
                {
                    total += option.Points.Value * field.ScoreWeight;
                }
            }

            // Field-level correct answer
            if (!SelectAnswer.IsEmployeeChoices(field) && !string.IsNullOrWhiteSpace(field.CorrectAnswer) && field.Options.Count == 0)
            {
                if (string.Equals(answer, field.CorrectAnswer, StringComparison.OrdinalIgnoreCase))
                {
                    total += 1m * field.ScoreWeight;
                }
            }
        }
        return total;
    }

    // ── Approval step builder (with calculated routing) ──────────────────────

    private static bool AnswerSetsEqual(IReadOnlyDictionary<string, string?> first, IReadOnlyDictionary<string, string?> second) =>
        first.Count == second.Count && first.All(item => second.TryGetValue(item.Key, out var value) && string.Equals(item.Value, value, StringComparison.Ordinal));

    private static bool SubmittedFilesChanged(IReadOnlyList<EntryFileRecord>? current, IReadOnlyList<SubmittedFileInput> incoming, IReadOnlyDictionary<string, string?> incomingAnswers)
    {
        var files = current ?? [];
        foreach (var upload in incoming)
        {
            var existing = files.FirstOrDefault(file => string.Equals(file.FieldId, upload.FieldId, StringComparison.OrdinalIgnoreCase));
            if (existing is null || !string.Equals(existing.Sha256, upload.File.Sha256, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return incomingAnswers.Any(answer => string.IsNullOrWhiteSpace(answer.Value) &&
            files.Any(file => string.Equals(file.FieldId, answer.Key, StringComparison.OrdinalIgnoreCase)));
    }

    private static void PreserveApprovalDecisions(List<ApprovalStepRecord> configured, IReadOnlyList<ApprovalStepRecord> previous, bool answersChanged)
    {
        foreach (var step in configured)
        {
            var prior = previous.FirstOrDefault(candidate => candidate.IsPreSubmission == step.IsPreSubmission &&
                string.Equals(candidate.WorkflowStageId, step.WorkflowStageId, StringComparison.Ordinal) &&
                string.Equals(candidate.ApproverId, step.ApproverId, StringComparison.Ordinal));
            if (prior is null) continue;
            if (!answersChanged && prior.Status == ApprovalStepStatus.Approved &&
                string.Equals(prior.ApproverEmail, step.ApproverEmail, StringComparison.OrdinalIgnoreCase))
            {
                step.Id = prior.Id;
                step.Status = prior.Status;
                step.Signature = prior.Signature;
                step.CompletedUtc = prior.CompletedUtc;
                step.DelegatedToEmail = prior.DelegatedToEmail;
                step.DelegatedToName = prior.DelegatedToName;
                step.DelegatedUtc = prior.DelegatedUtc;
            }
            else
            {
                step.Status = ApprovalStepStatus.Pending;
                step.Signature = null;
                step.RejectionReason = null;
                step.CompletedUtc = null;
            }
        }
    }

    private async Task<List<ApproverInput?>> ResolveConfiguredApproversAsync(FormDefinition definition, IReadOnlyDictionary<string, string?> answers, IReadOnlyList<ApproverInput> requested, UserProfile participant, CancellationToken cancellationToken, bool allowUnassignedStage)
    {
        if (!definition.Metadata.TryGetValue("approvers", out var configuredJson) || string.IsNullOrWhiteSpace(configuredJson))
            return requested.Where(approver => !string.IsNullOrWhiteSpace(approver.Email)).Cast<ApproverInput?>().ToList();

        var requestedById = requested.GroupBy(approver => approver.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Last(), StringComparer.OrdinalIgnoreCase);
        using var configuredDocument = JsonDocument.Parse(configuredJson);
        if (configuredDocument.RootElement.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("Invalid approver configuration.");
        var conditions = ReadApproverConditions(definition);
        var assignmentStages = ReadApproverAssignmentStages(definition);
        var result = new List<ApproverInput?>();
        foreach (var item in configuredDocument.RootElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) throw new InvalidOperationException("Invalid approver configuration.");
            var id = ReadJsonString(item, "id");
            if (string.IsNullOrWhiteSpace(id)) throw new InvalidOperationException("Invalid approver configuration.");
            if (conditions.TryGetValue(id, out var condition) && !conditionEvaluator.IsVisible(condition, answers)) continue;
            requestedById.TryGetValue(id, out var supplied);
            var name = ReadJsonString(item, "label") ?? supplied?.Name ?? id;
            var displayName = ReadJsonString(item, "approverDisplayName") ?? supplied?.DisplayName ?? name;
            var configuredEmail = ReadJsonString(item, "approverEmail");
            var email = !string.IsNullOrWhiteSpace(configuredEmail)
                ? configuredEmail
                : !string.IsNullOrWhiteSpace(ReadJsonString(item, "employeeId")) ? string.Empty : supplied?.Email ?? string.Empty;
            var assignmentKind = ReadJsonString(item, "assignmentKind") ?? "SelectedEmployee";
            if (assignmentKind is not ("SelectedEmployee" or "Manager" or "Director"))
                throw new InvalidOperationException($"Approver '{name}' has an invalid assignment type.");
            var timing = ReadJsonString(item, "approvalTiming");
            var isPreSubmission = string.Equals(timing, "BeforeSubmission", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(timing, "Before", StringComparison.OrdinalIgnoreCase);
            if (assignmentKind is "Manager" or "Director")
            {
                if (assignmentStages.ContainsKey(id))
                    throw new InvalidOperationException($"Approver '{name}' has conflicting assignments.");
                if (allowUnassignedStage && !isPreSubmission)
                {
                    // Keep the workflow index for any later pre-submission approver.
                    result.Add(null);
                    continue;
                }
                if (managementApproverResolver is null)
                    throw new InvalidOperationException("Management approval routing is not available on this server.");
                var resolved = await managementApproverResolver.ResolveAsync(participant, assignmentKind, cancellationToken);
                if (string.IsNullOrWhiteSpace(resolved.Email))
                    throw new InvalidOperationException($"Approver '{name}' could not be resolved to an employee with an email address.");
                email = resolved.Email;
                displayName = resolved.Name;
            }
            else if (assignmentStages.TryGetValue(id, out var stageId))
            {
                if (!IsTemplatedFormEnabled(definition) || !GetHandoffSteps(definition).Contains(stageId, StringComparer.Ordinal))
                    throw new InvalidOperationException("An approver references an invalid handoff stage.");
                if (!answers.TryGetValue(StageAssignmentEmailKey(stageId), out email) || string.IsNullOrWhiteSpace(email))
                {
                    if (allowUnassignedStage) continue;
                    throw new InvalidOperationException($"The handoff stage '{stageId}' has no recorded participant assignment.");
                }
                displayName = answers.GetValueOrDefault(StageAssignmentNameKey(stageId)) ?? email;
            }
            if (string.IsNullOrWhiteSpace(email)) continue;
            result.Add(new ApproverInput
            {
                Id = id,
                Name = name,
                DisplayName = displayName,
                Email = email.Trim(),
                IsPreSubmission = isPreSubmission,
                RequireSignature = ReadJsonBoolean(item, "requireSignature")
            });
        }
        return result;
    }

    private static Dictionary<string, string> ReadApproverAssignmentStages(FormDefinition definition)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!definition.Metadata.TryGetValue(FormSettingsMetadataKey, out var json) || string.IsNullOrWhiteSpace(json)) return result;
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("approverAssignmentStageIds", out var mappings) &&
            !document.RootElement.TryGetProperty("ApproverAssignmentStageIds", out mappings)) return result;
        if (mappings.ValueKind != JsonValueKind.Object) throw new InvalidOperationException("Invalid approver assignment configuration.");
        foreach (var mapping in mappings.EnumerateObject())
        {
            if (mapping.Value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(mapping.Value.GetString()))
                throw new InvalidOperationException("Invalid approver assignment configuration.");
            result.Add(mapping.Name, mapping.Value.GetString()!);
        }
        return result;
    }

    private static Dictionary<string, VisibilityConditionDefinition> ReadApproverConditions(FormDefinition definition)
    {
        var result = new Dictionary<string, VisibilityConditionDefinition>(StringComparer.OrdinalIgnoreCase);
        if (!definition.Metadata.TryGetValue(FormSettingsMetadataKey, out var settingsJson) || string.IsNullOrWhiteSpace(settingsJson)) return result;
        using var settingsDocument = JsonDocument.Parse(settingsJson);
        if (!settingsDocument.RootElement.TryGetProperty("approverConditionsJson", out var conditions) &&
            !settingsDocument.RootElement.TryGetProperty("ApproverConditionsJson", out conditions)) return result;
        if (conditions.ValueKind != JsonValueKind.Object) throw new InvalidOperationException("Invalid approver routing configuration.");
        foreach (var condition in conditions.EnumerateObject())
        {
            if (condition.Value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(condition.Value.GetString())) continue;
            var parsed = JsonSerializer.Deserialize<VisibilityConditionDefinition>(condition.Value.GetString()!, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (parsed is not null && parsed.Rules.Count > 0) result[condition.Name] = parsed;
        }
        return result;
    }

    private static string? ReadJsonString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool ReadJsonBoolean(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.True;

    private static bool IsApproverSignatureRequired(FormDefinition definition, string approverId)
    {
        if (!definition.Metadata.TryGetValue("approvers", out var json) || string.IsNullOrWhiteSpace(json)) return false;
        using var document = JsonDocument.Parse(json);
        return document.RootElement.ValueKind == JsonValueKind.Array && document.RootElement.EnumerateArray().Any(item =>
            string.Equals(ReadJsonString(item, "id"), approverId, StringComparison.OrdinalIgnoreCase) && ReadJsonBoolean(item, "requireSignature"));
    }

    private async Task<List<ApprovalStepRecord>> BuildApprovalStepsAsync(
        SubmitEntryRequest request,
        FormDefinition definition,
        IReadOnlyDictionary<string, string?> answers,
        UserProfile participant,
        CancellationToken cancellationToken,
        bool allowUnassignedStage = false)
    {
        // If the form definition has a workflow, resolve calculated expressions first
        var workflowSteps = definition.ApprovalWorkflow?.Steps ?? [];
        var approvers = await ResolveConfiguredApproversAsync(definition, answers, request.Approvers, participant, cancellationToken, allowUnassignedStage);
        var assignmentStages = ReadApproverAssignmentStages(definition);
        var managementAssignments = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (definition.Metadata.TryGetValue("approvers", out var configuredJson) && !string.IsNullOrWhiteSpace(configuredJson))
        {
            using var configured = JsonDocument.Parse(configuredJson);
            foreach (var item in configured.RootElement.EnumerateArray())
                if (ReadJsonString(item, "assignmentKind") is "Manager" or "Director")
                    managementAssignments.Add(ReadJsonString(item, "id")!);
        }

        var steps = approvers
            .Select((approver, index) => (approver, index))
            .Where(item => item.approver is not null)
            .Select(item =>
            {
                var approver = item.approver!;
                var index = item.index;
                var workflowStep = index < workflowSteps.Count ? workflowSteps[index] : null;

                // Calculated routing: expression overrides the static approver from the request
                var resolvedEmail = approver.Email;
                var resolvedName = !string.IsNullOrEmpty(approver.DisplayName) ? approver.DisplayName : approver.Name;
                if (workflowStep is not null && !assignmentStages.ContainsKey(approver.Id) && !managementAssignments.Contains(approver.Id))
                {
                    if (!string.IsNullOrWhiteSpace(workflowStep.ApproverEmailExpression))
                    {
                        resolvedEmail = formulaEvaluator.Evaluate(workflowStep.ApproverEmailExpression, answers)
                                        ?? approver.Email;
                    }
                    if (!string.IsNullOrWhiteSpace(workflowStep.ApproverNameExpression))
                    {
                        resolvedName = formulaEvaluator.Evaluate(workflowStep.ApproverNameExpression, answers)
                                       ?? resolvedName;
                    }
                }

                return new ApprovalStepRecord
                {
                    Order = index + 1,
                    ApproverId = approver.Id,
                    ApproverName = resolvedName,
                    ApproverEmail = resolvedEmail,
                    Instructions = workflowStep?.Instructions ?? string.Empty,
                    IsPreSubmission = approver.IsPreSubmission,
                    RequireSignature = approver.RequireSignature,
                    AcceptorMode = !managementAssignments.Contains(approver.Id) && request.StepAcceptors.ContainsKey(index)
                        ? ApprovalStepAcceptorMode.AnyOf
                        : ApprovalStepAcceptorMode.Single,
                    Acceptors = !managementAssignments.Contains(approver.Id) && request.StepAcceptors.TryGetValue(index, out var acceptors)
                        ? acceptors.Select(a => new ApprovalAcceptor { Id = a.Id, Name = a.Name, Email = a.Email }).ToList()
                        : []
                };
            })
            .ToList();

        return steps;
    }

    // ── Password hashing ─────────────────────────────────────────────────────

    private const int PasswordSaltSize = 16;
    private const int PasswordHashSize = 32;
    private const int PasswordIterations = 200_000;
    private static readonly HashAlgorithmName PasswordHashAlgorithm = HashAlgorithmName.SHA256;

    // Stored format: "v1:<base64-salt>:<base64-hash>"
    private static string HashAccessPassword(string plainText)
    {
        var salt = RandomNumberGenerator.GetBytes(PasswordSaltSize);
        var hash = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(plainText),
            salt,
            PasswordIterations,
            PasswordHashAlgorithm,
            PasswordHashSize);
        return $"v1:{Convert.ToBase64String(salt)}:{Convert.ToBase64String(hash)}";
    }

    private static bool VerifyAccessPassword(string plainText, string storedHash)
    {
        // Legacy unsalted SHA-256 format (hex string, no "v1:" prefix)
        if (!storedHash.StartsWith("v1:", StringComparison.Ordinal))
        {
            var legacyBytes = Encoding.UTF8.GetBytes(plainText);
            var legacyHash = SHA256.HashData(legacyBytes);
            var legacyHex = Convert.ToHexString(legacyHash).ToLowerInvariant();
            return CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(legacyHex),
                Encoding.UTF8.GetBytes(storedHash));
        }

        var parts = storedHash.Split(':');
        if (parts.Length != 3)
        {
            return false;
        }

        var salt = Convert.FromBase64String(parts[1]);
        var expected = Convert.FromBase64String(parts[2]);
        var actual = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(plainText),
            salt,
            PasswordIterations,
            PasswordHashAlgorithm,
            PasswordHashSize);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }
}
