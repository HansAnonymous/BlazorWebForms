using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BlazorWebForms.Core.Models;

namespace BlazorWebForms.Core.Services;

public sealed partial class FormsApplicationService
{
    private sealed class SubmissionSettings
    {
        public DateTime? ScheduleStartUtc { get; set; }
        public DateTime? ScheduleEndUtc { get; set; }
        public int? MaxSubmissions { get; set; }
        public int? MaxSubmissionsPerUser { get; set; }
        public string? MaxSubmissionsPerUserTimeUnit { get; set; }
        public bool? AllowResubmitOnNewVersion { get; set; }
        public string? CapReachedMessage { get; set; }
        public bool PasswordProtected { get; set; }
        public string? AccessPassword { get; set; }
        public string? AccessPasswordHash { get; set; }
        public bool CaptchaEnabled { get; set; }
    }

    private static SubmissionSettings? ReadSubmissionSettings(FormDefinition definition)
    {
        if (!definition.Metadata.TryGetValue(FormSettingsMetadataKey, out var json) || string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<SubmissionSettings>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                ?? throw new InvalidOperationException("Invalid form settings configuration.");
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("Invalid form settings configuration.", ex);
        }
    }

    private static bool VerifyMetadataPassword(SubmissionSettings? settings, string? password)
    {
        if (settings?.PasswordProtected != true) return true;
        if (string.IsNullOrEmpty(password)) return false;
        if (!string.IsNullOrEmpty(settings.AccessPasswordHash)) return VerifyAccessPassword(password, settings.AccessPasswordHash);
        return !string.IsNullOrEmpty(settings.AccessPassword) &&
            CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(settings.AccessPassword)), SHA256.HashData(Encoding.UTF8.GetBytes(password)));
    }

    private static void NormalizeMetadataPassword(FormDefinition definition)
    {
        var settings = ReadSubmissionSettings(definition);
        if (settings is null) return;
        var node = System.Text.Json.Nodes.JsonNode.Parse(definition.Metadata[FormSettingsMetadataKey]) as System.Text.Json.Nodes.JsonObject
            ?? throw new InvalidOperationException("Invalid form settings configuration.");
        foreach (var key in node.Select(property => property.Key).Where(key => key.Equals("accessPassword", StringComparison.OrdinalIgnoreCase) || key.Equals("accessPasswordHash", StringComparison.OrdinalIgnoreCase)).ToList())
            node.Remove(key);
        if (settings.PasswordProtected)
        {
            var hash = !string.IsNullOrEmpty(settings.AccessPassword) ? HashAccessPassword(settings.AccessPassword) : settings.AccessPasswordHash;
            if (string.IsNullOrEmpty(hash)) throw new InvalidOperationException("A submission password is required.");
            node["accessPasswordHash"] = hash;
        }
        definition.Metadata[FormSettingsMetadataKey] = node.ToJsonString();
    }

    private static SubmissionCommitGuard CreateSubmissionGuard(FormAggregate form, FormVersionRecord version, FormDefinition definition, SubmitEntryRequest request, UserProfile user)
    {
        var settings = ReadSubmissionSettings(definition);
        if (!VerifyMetadataPassword(settings, request.AccessPassword))
            throw new InvalidOperationException("Incorrect access password.");
        if (settings?.CaptchaEnabled == true && !string.IsNullOrEmpty(request.Honeypot))
            throw new InvalidOperationException("Submission blocked.");

        if (settings?.MaxSubmissions is <= 0 || settings?.MaxSubmissionsPerUser is <= 0 || form.Publication.MaxSubmissions is <= 0)
            throw new InvalidOperationException("Submission limits must be positive.");
        var timeUnit = settings?.MaxSubmissionsPerUserTimeUnit;
        if (!string.IsNullOrEmpty(timeUnit) && timeUnit is not ("None" or "Day" or "Week" or "Month"))
            throw new InvalidOperationException("Invalid per-user submission time period.");
        if ((settings?.MaxSubmissionsPerUser is not null || settings?.AllowResubmitOnNewVersion.HasValue == true) &&
            (!user.IsAuthenticated || string.IsNullOrWhiteSpace(user.Email)))
            throw new InvalidOperationException("An authenticated email is required for this form's submission limits.");

        var open = settings?.ScheduleStartUtc is DateTime start ? new DateTimeOffset(DateTime.SpecifyKind(start, DateTimeKind.Utc)) : (DateTimeOffset?)null;
        var close = settings?.ScheduleEndUtc is DateTime end ? new DateTimeOffset(DateTime.SpecifyKind(end, DateTimeKind.Utc)) : (DateTimeOffset?)null;
        var totalLimit = settings?.MaxSubmissions;
        if (form.Publication.MaxSubmissions is int publicationLimit)
            totalLimit = totalLimit.HasValue ? Math.Min(totalLimit.Value, publicationLimit) : publicationLimit;

        return new SubmissionCommitGuard
        {
            FormVersionId = version.Id,
            MaxSubmissions = totalLimit,
            MaxSubmissionsPerUser = settings?.MaxSubmissionsPerUser,
            UserWindowTimeUnit = timeUnit,
            AllowResubmitOnNewVersion = settings?.AllowResubmitOnNewVersion == true,
            EnforceVersionPolicy = settings?.AllowResubmitOnNewVersion.HasValue == true,
            OpenUtc = open,
            CloseUtc = close,
            CapReachedMessage = settings?.CapReachedMessage,
            PublicationPasswordHash = form.Publication.AccessPasswordHash,
            PublicationAccessMode = form.Publication.AccessMode,
            PublicationRequireCaptcha = form.Publication.RequireCaptcha
        };
    }
}
