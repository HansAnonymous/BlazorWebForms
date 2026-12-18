using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

namespace BlazorWebForms.Infrastructure.SqlServer;

public class FormEntity
{
    public Guid Id { get; init; }
    [MaxLength(100)]
    public string Key { get; set; } = string.Empty;
    [MaxLength(100)]
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public Guid OwnerUserId { get; set; }
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? ArchivedUtc { get; set; }
    public Guid? ArchivedByUserId { get; set; }
    public string? DraftDefinitionJson { get; set; }
    [MaxLength(50)]
    public string PublicationSlug { get; set; } = string.Empty;
    [MaxLength(40)]
    public string PublicationDomain { get; set; } = string.Empty;
    public int PublicationAccessMode { get; set; }
    public bool PublicationSendSubmissionCopyToSubmitter { get; set; }
    public int PublicationEditMode { get; set; }
    public DateTimeOffset? PublicationOpenUtc { get; set; }
    public DateTimeOffset? PublicationCloseUtc { get; set; }
    public string PublicationNotYetOpenMessage { get; set; } = string.Empty;
    public string PublicationClosedMessage { get; set; } = string.Empty;
    public int? PublicationMaxSubmissions { get; set; }
    public string PublicationCapReachedMessage { get; set; } = string.Empty;
    public string PublicationConfirmationMessage { get; set; } = string.Empty;
    public string PublicationConfirmationRedirectUrl { get; set; } = string.Empty;
    public string PublicationAccessPasswordHash { get; set; } = string.Empty;
    public bool PublicationRequireCaptcha { get; set; }
    public int? PublicationAutoSaveIntervalSeconds { get; set; }
    public byte[] RowVersion { get; init; } = Array.Empty<byte>();

    public ICollection<FormVersionEntity> Versions { get; set; } = new List<FormVersionEntity>();
    public ICollection<FormPermissionEntity> Permissions { get; set; } = new List<FormPermissionEntity>();
    public ICollection<FormNotificationEntity> Notifications { get; set; } = new List<FormNotificationEntity>();
    public ICollection<FormWebhookEntity> Webhooks { get; set; } = new List<FormWebhookEntity>();
}

public class FormVersionEntity
{
    public Guid Id { get; set; }
    public Guid FormId { get; set; }
    public FormEntity? Form { get; set; }
    public int VersionNumber { get; set; }
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public string DefinitionJson { get; set; } = string.Empty;
}

public class FormPermissionEntity
{
    public Guid Id { get; set; }
    public Guid FormId { get; set; }
    public FormEntity? Form { get; set; }
    public Guid UserId { get; set; }
    public string DisplayName { get; set; } = string.Empty;
    public int Role { get; set; }
    public string ScopeType { get; set; } = "Form";
    public string? ScopeValue { get; set; }
    public Guid UpdatedByUserId { get; set; }
    public DateTimeOffset UpdatedUtc { get; set; } = DateTimeOffset.UtcNow;
}

public class FormNotificationEntity
{
    public Guid Id { get; set; }
    public Guid FormId { get; set; }
    public FormEntity? Form { get; set; }
    public string Email { get; set; } = string.Empty;
    public bool OnSubmission { get; set; } = true;
    public bool OnApproval { get; set; } = true;
}

public class EntryEntity
{
    public Guid Id { get; set; }
    public Guid FormId { get; set; }
    public FormEntity? Form { get; set; }
    public Guid FormVersionId { get; set; }
    public string SubmittedBy { get; set; } = string.Empty;
    public string SubmittedByEmail { get; set; } = string.Empty;
    public DateTimeOffset SubmittedUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? StartedUtc { get; set; }
    public int Status { get; set; }
    public Dictionary<string, string?> Answers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> SearchIndex { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public decimal? Score { get; set; }
    public bool? QuizPassed { get; set; }
    public byte[] RowVersion { get; set; } = Array.Empty<byte>();

    public ICollection<EntryRevisionEntity> Revisions { get; set; } = new List<EntryRevisionEntity>();
    public ICollection<ApprovalStepEntity> ApprovalSteps { get; set; } = new List<ApprovalStepEntity>();
    public ICollection<ApprovalAuditEventEntity> ApprovalAuditTrail { get; set; } = new List<ApprovalAuditEventEntity>();
    public ICollection<WorkflowConversationMessageEntity> ConversationMessages { get; set; } = new List<WorkflowConversationMessageEntity>();
    public ICollection<EntrySearchIndexEntity> SearchIndexEntries { get; set; } = new List<EntrySearchIndexEntity>();
    public ICollection<EntryFileMetadataEntity> Files { get; set; } = new List<EntryFileMetadataEntity>();
}

public class WorkflowConversationMessageEntity
{
    public Guid Id { get; set; }
    public Guid EntryId { get; set; }
    public EntryEntity? Entry { get; set; }
    public string StageId { get; set; } = string.Empty;
    public string AuthorEmail { get; set; } = string.Empty;
    public string AuthorName { get; set; } = string.Empty;
    public string Body { get; set; } = string.Empty;
    public DateTimeOffset CreatedUtc { get; set; }
}

public class EntryRevisionEntity
{
    public Guid Id { get; set; }
    public Guid EntryId { get; set; }
    public EntryEntity? Entry { get; set; }
    public int RevisionNumber { get; set; }
    public string EditedBy { get; set; } = string.Empty;
    public DateTimeOffset EditedUtc { get; set; } = DateTimeOffset.UtcNow;
    public Dictionary<string, string?> Answers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public class ApprovalStepEntity
{
    public Guid Id { get; set; }
    public Guid EntryId { get; set; }
    public EntryEntity? Entry { get; set; }
    public int Order { get; set; }
    public string? WorkflowStageId { get; set; }
    public string ApproverId { get; set; } = string.Empty;
    public string ApproverName { get; set; } = string.Empty;
    public string ApproverEmail { get; set; } = string.Empty;
    public int AcceptorMode { get; set; }
    public string AcceptorsJson { get; set; } = "[]";
    public string Instructions { get; set; } = string.Empty;
    public bool IsPreSubmission { get; set; }
    public bool RequireSignature { get; set; }
    public int Status { get; set; }
    public string? Signature { get; set; }
    public string? RejectionReason { get; set; }
    public DateTimeOffset? CompletedUtc { get; set; }
    public string? DelegatedToEmail { get; set; }
    public string? DelegatedToName { get; set; }
    public DateTimeOffset? DelegatedUtc { get; set; }
}

public class ApprovalAuditEventEntity
{
    public Guid Id { get; set; }
    public Guid EntryId { get; set; }
    public EntryEntity? Entry { get; set; }
    public int Action { get; set; }
    public Guid? ApprovalStepId { get; set; }
    public Guid ActorUserId { get; set; }
    public string ActorDisplayName { get; set; } = string.Empty;
    public string? Signature { get; set; }
    public string? Reason { get; set; }
    public string? CorrelationId { get; set; }
    public DateTimeOffset OccurredUtc { get; set; } = DateTimeOffset.UtcNow;
}

public class EntrySearchIndexEntity
{
    public Guid Id { get; set; }
    public Guid EntryId { get; set; }
    public EntryEntity? Entry { get; set; }
    public string Key { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
}

public class EntryFileMetadataEntity
{
    public Guid Id { get; set; }
    public Guid EntryId { get; set; }
    public EntryEntity? Entry { get; set; }
    public string FieldId { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string ContentType { get; set; } = "application/octet-stream";
    public long Length { get; set; }
    public string RelativePath { get; set; } = string.Empty;
    public string Sha256 { get; set; } = string.Empty;
    public Guid UploadedByUserId { get; set; }
    public string UploadedByEmail { get; set; } = string.Empty;
    public int RevisionNumber { get; set; }
    public DateTimeOffset UploadedUtc { get; set; } = DateTimeOffset.UtcNow;
}

public class FormInvitationEntity
{
    public Guid Id { get; set; }
    public Guid FormId { get; set; }
    public FormEntity? Form { get; set; }
    public string Email { get; set; } = string.Empty;
    public int Role { get; set; }
    public string ScopeType { get; set; } = "Form";
    public string? ScopeValue { get; set; }
    public string Token { get; set; } = string.Empty;
    public DateTimeOffset ExpiresUtc { get; set; }
    public int Status { get; set; }
    public Guid CreatedByUserId { get; set; }
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public Guid? UpdatedByUserId { get; set; }
    public DateTimeOffset? UpdatedUtc { get; set; }
}

public class FormWebhookEntity
{
    public Guid Id { get; set; }
    public Guid FormId { get; set; }
    public FormEntity? Form { get; set; }
    public string Url { get; set; } = string.Empty;
    public string Secret { get; set; } = string.Empty;
    public string TriggerEventsJson { get; set; } = "[]";
    public string HeadersJson { get; set; } = "{}";
    public bool IsEnabled { get; set; } = true;
}

public class FormAnalyticsEntity
{
    public Guid FormId { get; set; }
    public FormEntity? Form { get; set; }
    public long ViewCount { get; set; }
    public long StartCount { get; set; }
    public long SubmissionCount { get; set; }
    public long AbandonCount { get; set; }
    public double AverageCompletionSeconds { get; set; }
    public DateTimeOffset? LastUpdatedUtc { get; set; }
}
