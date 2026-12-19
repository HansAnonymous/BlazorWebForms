namespace BlazorWebForms.Core.Models;

/// <summary>Restrictions that must be checked atomically with a new submission.</summary>
public sealed class SubmissionCommitGuard
{
    public Guid FormVersionId { get; init; }
    public int? MaxSubmissions { get; init; }
    public int? MaxSubmissionsPerUser { get; init; }
    public string? UserWindowTimeUnit { get; init; }
    public bool AllowResubmitOnNewVersion { get; init; }
    public bool EnforceVersionPolicy { get; init; }
    public DateTimeOffset? OpenUtc { get; init; }
    public DateTimeOffset? CloseUtc { get; init; }
    public string? CapReachedMessage { get; init; }
    public string PublicationPasswordHash { get; init; } = string.Empty;
    public FormAccessMode PublicationAccessMode { get; init; }
    public bool PublicationRequireCaptcha { get; init; }
}
