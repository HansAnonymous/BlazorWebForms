using BlazorWebForms.Core.Models;

namespace BlazorWebForms.Core.Abstractions;

public interface IFormDefinitionSerializer
{
    string Serialize(FormDefinition definition);
    FormDefinition Deserialize(string json);
}

public interface IConditionEvaluator
{
    bool IsVisible(string? expression, IReadOnlyDictionary<string, string?> answers);
    bool IsVisible(VisibilityConditionDefinition? condition, IReadOnlyDictionary<string, string?> answers);
}

public interface IFileStorage
{
    Task<StoredFile> SaveAsync(FileUploadRequest request, CancellationToken cancellationToken = default);
    /// <summary>Stores an upload without taking ownership of the stream. Implementations must enforce size limits while reading and remove partial files on failure.</summary>
    Task<StoredFile> SaveStreamAsync(FileUploadRequest request, Stream content, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Streaming uploads are not supported by this file storage implementation.");
    Task<Stream> OpenReadAsync(string relativePath, CancellationToken cancellationToken = default);
    Task DeleteAsync(string relativePath, CancellationToken cancellationToken = default);
}

/// <summary>Completes a streaming upload before its metadata is exposed to the caller.</summary>
public interface IUnpublishedUploadStore
{
    /// <remarks>The callback must not receive upload metadata. Deletion is permitted only for an exclusively owned new file when it returns false; otherwise retain the file. A true result transfers the metadata and irrevocably forbids cleanup by this operation.</remarks>
    Task<StoredFile?> SaveIfCurrentAsync(IFileStorage storage, FileUploadRequest request, Stream content, Func<bool> isCurrent, CancellationToken cancellationToken = default);
}

public interface IPdfExporter
{
    Task<byte[]> ExportEntryAsync(FormAggregate form, EntryRecord entry, CancellationToken cancellationToken = default);
}

public interface IEmailNotifier
{
    Task NotifyManagersAsync(FormAggregate form, EntryRecord entry, CancellationToken cancellationToken = default);
    Task<string?> NotifyApproverAssignedAsync(FormAggregate form, EntryRecord entry, ApprovalStepRecord step, string idempotencyKey, CancellationToken cancellationToken = default);
    Task<string?> NotifyApproverReminderAsync(FormAggregate form, EntryRecord entry, ApprovalStepRecord step, string idempotencyKey, CancellationToken cancellationToken = default);
    Task NotifyEntryApprovedAsync(FormAggregate form, EntryRecord entry, CancellationToken cancellationToken = default);
    Task NotifyEntryRejectedAsync(FormAggregate form, EntryRecord entry, ApprovalStepRecord step, CancellationToken cancellationToken = default);
    Task NotifyInvitationCreatedAsync(FormAggregate form, FormInvitation invitation, CancellationToken cancellationToken = default);
    Task NotifyInvitationAcceptedAsync(FormAggregate form, FormInvitation invitation, CancellationToken cancellationToken = default);
    Task NotifyInvitationRevokedAsync(FormAggregate form, FormInvitation invitation, CancellationToken cancellationToken = default);
    Task NotifyDraftHandedOffAsync(FormAggregate form, EntryRecord draft, string recipientEmail, CancellationToken cancellationToken = default);
    async Task<HandoffNotificationOutcome> NotifyDraftHandedOffWithResultAsync(FormAggregate form, EntryRecord draft, string recipientEmail, CancellationToken cancellationToken = default)
    {
        await NotifyDraftHandedOffAsync(form, draft, recipientEmail, cancellationToken);
        return HandoffNotificationOutcome.Unknown;
    }
}

/// <summary>
/// Handles a persisted entry submitted without pending approvals or fully approved.
/// The definition is the entry's published version. Handler failures are logged and do not roll back the entry.
/// </summary>
public interface IEntryFinalizationHandler
{
    Task HandleAsync(FormAggregate form, FormDefinition definition, EntryRecord entry, CancellationToken cancellationToken = default);
}

/// <summary>Implements a server-registered workflow action type.</summary>
public interface IWorkflowActionHandler
{
    string Type { get; }
    void Validate(WorkflowActionDefinition action, FormDefinition definition);
    Task ExecuteAsync(WorkflowActionDefinition action, WorkflowActionContext context, CancellationToken cancellationToken = default);
}

public interface ICurrentUserContext
{
    UserProfile GetCurrentUser();
}

/// <summary>Resolves a participant's management-chain approver using trusted directory data.</summary>
public interface IManagementApproverResolver
{
    Task<ManagementApprover> ResolveAsync(UserProfile participant, string assignmentKind, CancellationToken cancellationToken = default);
}

public sealed record ManagementApprover(string Name, string Email);

public interface IEmployeePrefillProvider
{
    Task<IReadOnlyDictionary<string, string?>> GetEmployeeDataAsync(UserProfile requester, string employeeEmail, CancellationToken cancellationToken = default);
}

public interface IFormPrefillProvider
{
    string ProviderKey { get; }
    bool CanResolve(FormFieldPrefillDefinition prefill);
    Task<string?> ResolveAsync(FormPrefillRequest request, CancellationToken cancellationToken = default);
}

public interface IEmailIntegration
{
    Task SendAsync(string to, string subject, string body, CancellationToken cancellationToken = default);
}

public interface IGraphIntegration
{
    Task<GraphIntegrationResult> ExecuteAsync(string operation, IReadOnlyDictionary<string, string?> parameters, CancellationToken cancellationToken = default);
    Task<GraphIntegrationResult> SendApprovalReminderAsync(FormAggregate form, EntryRecord entry, ApprovalStepRecord step, CancellationToken cancellationToken = default);
    Task<GraphIntegrationResult> SendInvitationAsync(FormAggregate form, FormInvitation invitation, CancellationToken cancellationToken = default);
}

public interface IPdfIntegration
{
    Task<byte[]> RenderAsync(string title, IReadOnlyDictionary<string, string?> fields, CancellationToken cancellationToken = default);
}

public interface IAntiAbuseGuard
{
    Task CheckUploadAllowedAsync(UserProfile user, FileUploadRequest request, CancellationToken cancellationToken = default);
    /// <summary>Checks metadata for an upload supplied separately as a stream. Content is empty; guards requiring content inspection must reject streaming unless they enforce it elsewhere.</summary>
    Task CheckStreamingUploadAllowedAsync(UserProfile user, FileUploadRequest request, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Streaming uploads are not supported by this anti-abuse guard.");
    Task CheckOutboundNotificationAllowedAsync(string channel, string recipient, CancellationToken cancellationToken = default);
}

public interface IOperationalTelemetry
{
    void TrackUpload(string source, long bytes, bool success);
    void TrackPdfExport(string source, long bytes, bool success);
    void TrackEmailDelivery(string channel, bool success);
    void TrackFailure(string area, string operation, string reason);
}

public sealed class GraphIntegrationResult
{
    public bool Success { get; init; }
    public string Message { get; init; } = string.Empty;
    public Dictionary<string, string?> Data { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}

public interface IPermissionEvaluator
{
    bool CanManageForm(FormAggregate form, UserProfile user);
    bool CanSubmitForm(FormAggregate form, UserProfile user);
    bool CanViewEntry(FormAggregate form, EntryRecord entry, UserProfile user);
    bool CanCreateForm(UserProfile user) => user.IsAuthenticated;
    bool CanEditForm(FormAggregate form, UserProfile user) => CanManageForm(form, user);
    bool CanViewBuilder(FormAggregate form, UserProfile user) => CanEditForm(form, user);
    bool CanViewSubmissions(FormAggregate form, UserProfile user) => CanManageForm(form, user);

    /// <summary>Allows administrators and form owners, but not managers, to review workflow conversations.</summary>
    bool CanReviewWorkflowConversation(FormAggregate form, UserProfile user) =>
        user.IsAuthenticated && (user.Roles.Contains(FormPermissionRole.Admin) || user.Roles.Contains(FormPermissionRole.Owner) ||
            (user.UserId != Guid.Empty && (form.OwnerUserId == user.UserId ||
                form.Permissions.Any(permission => permission.UserId == user.UserId && permission.Role == FormPermissionRole.Owner &&
                    (string.IsNullOrWhiteSpace(permission.ScopeType) || permission.ScopeType.Equals("Form", StringComparison.OrdinalIgnoreCase) || permission.ScopeType.Equals("Global", StringComparison.OrdinalIgnoreCase))))));
}

public interface IFormsRepository
{
    Task SeedAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<FormAggregate>> GetFormsAsync(CancellationToken cancellationToken = default, bool includeArchived = false);
    Task<FormAggregate?> GetFormAsync(Guid formId, CancellationToken cancellationToken = default, bool includeArchived = false);
    Task<FormAggregate?> GetFormBySlugAsync(string slug, CancellationToken cancellationToken = default, bool includeArchived = false);
    Task SaveFormAsync(FormAggregate form, CancellationToken cancellationToken = default);
    Task ArchiveFormAsync(Guid formId, Guid archivedByUserId, DateTimeOffset archivedUtc, CancellationToken cancellationToken = default);
    Task RestoreFormAsync(Guid formId, CancellationToken cancellationToken = default);
    Task DeleteFormAsync(Guid formId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<StoredFile>> GetStoredFilesAsync(Guid formId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<EntryRecord>> GetEntriesAsync(Guid? formId, string? search, CancellationToken cancellationToken = default);
    /// <summary>Applies filters, then orders by submitted time descending and ID ascending before applying offset and limit.</summary>
    Task<IReadOnlyList<EntryRecord>> QueryEntriesAsync(EntryQueryOptions options, CancellationToken cancellationToken = default);
    Task<EntryRecord?> GetEntryAsync(Guid entryId, CancellationToken cancellationToken = default);
    Task<EntryRecord?> GetDraftEntryAsync(Guid formId, string submittedByEmail, CancellationToken cancellationToken = default);
    Task SaveEntryAsync(EntryRecord entry, CancellationToken cancellationToken = default);
    /// <summary>Checks submission restrictions and saves in one transaction, including draft concurrency when a token is supplied.</summary>
    Task SaveSubmissionIfAllowedAsync(EntryRecord entry, byte[]? expectedToken, SubmissionCommitGuard guard, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This repository does not support atomic submission restrictions.");
    /// <summary>Atomically saves an existing draft only if its repository-issued token still matches; updates the token on success.</summary>
    Task SaveDraftEntryIfUnchangedAsync(EntryRecord entry, byte[] expectedToken, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This repository does not support atomic draft concurrency checks.");
    /// <summary>Saves an entry and an immutable workflow event in the same transaction. An expected token enforces draft concurrency.</summary>
    Task SaveEntryAndEnqueueWorkflowEventAsync(EntryRecord entry, WorkflowEventRecord workflowEvent, byte[]? expectedToken = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This repository does not support transactional workflow events.");
    /// <summary>Returns files attached to old drafts. Despite the historical name, these files are not proven orphaned or safe to delete.</summary>
    Task<IReadOnlyList<EntryFileRecord>> GetOrphanedFilesAsync(DateTimeOffset olderThanUtc, CancellationToken cancellationToken = default);
    Task<int> DeleteDraftEntriesOlderThanAsync(DateTimeOffset olderThanUtc, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<FormInvitation>> GetInvitationsAsync(Guid formId, CancellationToken cancellationToken = default);
    Task<FormInvitation?> GetInvitationAsync(Guid invitationId, CancellationToken cancellationToken = default);
    Task<FormInvitation?> GetInvitationByTokenAsync(string token, CancellationToken cancellationToken = default);
    Task SaveInvitationAsync(FormInvitation invitation, CancellationToken cancellationToken = default);
}

public interface ICustomFieldHandler
{
    string Kind { get; }
    void ValidateDefinition(FormFieldDefinition field);
}

/// <summary>Dispatches webhook payloads to configured endpoint URLs on form lifecycle events.</summary>
public interface IWebhookDispatcher
{
    /// <summary>
    /// Dispatches a webhook for the given <paramref name="triggerEvent"/> to all matching,
    /// enabled endpoints on <paramref name="form"/>. Implementations are expected to be
    /// fire-and-forget; failures should be logged but must not propagate.
    /// </summary>
    Task DispatchAsync(
        FormAggregate form,
        WebhookTriggerEvent triggerEvent,
        EntryRecord entry,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends a test delivery to a single <paramref name="webhook"/> endpoint and returns
    /// a result indicating whether the delivery succeeded. Unlike <see cref="DispatchAsync"/>
    /// this method propagates errors to the caller so they can be surfaced in the UI.
    /// </summary>
    Task<WebhookTestResult> SendTestDeliveryAsync(
        FormAggregate form,
        FormWebhookDefinition webhook,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Evaluates formula expressions that reference form field values.
/// The default implementation handles basic arithmetic (<c>+</c> <c>-</c> <c>*</c> <c>/</c>) and
/// field references (<c>{fieldId}</c>). Replace with a full expression engine via DI for advanced use.
/// </summary>
public interface IFormulaEvaluator
{
    /// <summary>
    /// Evaluates <paramref name="expression"/> against the provided <paramref name="answers"/> dictionary.
    /// Returns the result as a string, or <c>null</c> if the expression cannot be evaluated.
    /// </summary>
    string? Evaluate(string expression, IReadOnlyDictionary<string, string?> answers);
}

/// <summary>
/// Validates a CAPTCHA token supplied by the client. The default implementation rejects validation
/// until a real provider (reCAPTCHA, hCaptcha, Turnstile) is registered via DI.
/// </summary>
public interface ICaptchaValidator
{
    Task<bool> ValidateAsync(string token, CancellationToken cancellationToken = default);
}

/// <summary>
/// Persists and retrieves form-level analytics counters. The default implementation is a no-op.
/// Replace via DI with a real store (SQL, Redis, Application Insights, etc.).
/// </summary>
public interface IFormAnalyticsStore
{
    /// <summary>Increments the view counter for a form (called when the published form page is rendered).</summary>
    Task TrackViewAsync(Guid formId, CancellationToken cancellationToken = default);
    /// <summary>Increments the start counter (called when a draft is first saved or the first field is answered).</summary>
    Task TrackStartAsync(Guid formId, CancellationToken cancellationToken = default);
    /// <summary>Increments the submission counter and records the completion duration.</summary>
    Task TrackSubmissionAsync(Guid formId, TimeSpan? completionTime, CancellationToken cancellationToken = default);
    /// <summary>Increments the abandon counter (called when a draft ages out without a corresponding submission).</summary>
    Task TrackAbandonAsync(Guid formId, CancellationToken cancellationToken = default);
    /// <summary>Returns the aggregated analytics summary for a form.</summary>
    Task<FormAnalyticsSummary> GetSummaryAsync(Guid formId, CancellationToken cancellationToken = default);
}
