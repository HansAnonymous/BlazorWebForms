using BlazorWebForms.Core.Abstractions;
using BlazorWebForms.Core.Models;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace BlazorWebForms.Infrastructure.SqlServer;

public sealed class TemplateEmailNotifier(
    BlazorWebFormsSqlServerOptions options,
    IEmailIntegration emailIntegration,
    IGraphIntegration graphIntegration,
    IAntiAbuseGuard antiAbuseGuard,
    IOperationalTelemetry telemetry,
    ILogger<TemplateEmailNotifier> logger) : IEmailNotifier
{
    private readonly ConcurrentDictionary<string, byte> sentKeys = new(StringComparer.Ordinal);

    public async Task NotifyManagersAsync(FormAggregate form, EntryRecord entry, CancellationToken cancellationToken = default)
    {
        if (!options.EnableOutboundEmail) return;

        foreach (var recipient in form.Notifications.Where(rule => rule.OnSubmission && !string.IsNullOrWhiteSpace(rule.Email))
                     .Select(rule => rule.Email.Trim()).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            await SendWithRetryAsync($"submit:{entry.Id}:{recipient.ToLowerInvariant()}", recipient,
                $"New submission: {form.Name}",
                $"A new entry was submitted to '{form.Name}'.", cancellationToken);
        }
    }

    public Task<string?> NotifyApproverAssignedAsync(FormAggregate form, EntryRecord entry, ApprovalStepRecord step, string idempotencyKey, CancellationToken cancellationToken = default)
    {
        if (!options.EnableOutboundEmail)
        {
            return Task.FromResult<string?>(null);
        }

        return SendToApproversAsync($"assigned:{idempotencyKey}", step,
            $"Approval requested: {form.Name}",
            $"You are assigned to approve an entry for form '{form.Name}'.",
            async ct =>
            {
                if (!options.EnableGraphIntegration)
                {
                    return null;
                }

                var result = await graphIntegration.SendApprovalReminderAsync(form, entry, step, ct);
                result.Data.TryGetValue("correlationId", out var correlationId);
                return correlationId;
            },
            cancellationToken);
    }

    public Task<string?> NotifyApproverReminderAsync(FormAggregate form, EntryRecord entry, ApprovalStepRecord step, string idempotencyKey, CancellationToken cancellationToken = default)
    {
        if (!options.EnableOutboundEmail)
        {
            return Task.FromResult<string?>(null);
        }

        return SendToApproversAsync($"reminder:{idempotencyKey}", step,
            $"Approval reminder: {form.Name}",
            $"Reminder: an entry is waiting for your approval.",
            async ct =>
            {
                if (options.EnableGraphIntegration)
                {
                    var result = await graphIntegration.SendApprovalReminderAsync(form, entry, step, ct);
                    result.Data.TryGetValue("correlationId", out var correlationId);
                    return correlationId;
                }
                return null;
            },
            cancellationToken);
    }

    public Task NotifyEntryApprovedAsync(FormAggregate form, EntryRecord entry, CancellationToken cancellationToken = default)
    {
        if (!options.EnableOutboundEmail)
        {
            return Task.CompletedTask;
        }

        return SendWithRetryAsync($"approved:{entry.Id}", entry.SubmittedByEmail,
            $"Entry approved: {form.Name}",
            $"Your submission has been approved.", cancellationToken);
    }

    public Task NotifyEntryRejectedAsync(FormAggregate form, EntryRecord entry, ApprovalStepRecord step, CancellationToken cancellationToken = default)
    {
        if (!options.EnableOutboundEmail)
        {
            return Task.CompletedTask;
        }

        return SendWithRetryAsync($"rejected:{entry.Id}:{step.Id}", entry.SubmittedByEmail,
            $"Entry rejected: {form.Name}",
            $"Your submission was rejected. Reason: {step.RejectionReason}", cancellationToken);
    }

    public Task NotifyInvitationCreatedAsync(FormAggregate form, FormInvitation invitation, CancellationToken cancellationToken = default)
    {
        if (!options.EnableOutboundEmail)
        {
            return Task.CompletedTask;
        }

        return SendWithRetryAsync($"invite-created:{invitation.Id}", invitation.Email,
            $"Invitation to {form.Name}",
            $"You have been invited as {invitation.Role}.",
            async ct =>
            {
                if (options.EnableGraphIntegration)
                {
                    var result = await graphIntegration.SendInvitationAsync(form, invitation, ct);
                    result.Data.TryGetValue("correlationId", out var correlationId);
                    return correlationId;
                }
                return null;
            },
            cancellationToken);
    }

    public Task NotifyInvitationAcceptedAsync(FormAggregate form, FormInvitation invitation, CancellationToken cancellationToken = default)
    {
        if (!options.EnableOutboundEmail)
        {
            return Task.CompletedTask;
        }

        return SendWithRetryAsync($"invite-accepted:{invitation.Id}", invitation.Email,
            $"Invitation accepted: {form.Name}",
            $"Invitation for {invitation.Email} was accepted.", cancellationToken);
    }

    public Task NotifyInvitationRevokedAsync(FormAggregate form, FormInvitation invitation, CancellationToken cancellationToken = default)
    {
        if (!options.EnableOutboundEmail)
        {
            return Task.CompletedTask;
        }

        return SendWithRetryAsync($"invite-revoked:{invitation.Id}", invitation.Email,
            $"Invitation revoked: {form.Name}",
            $"Invitation for {invitation.Email} was revoked.", cancellationToken);
    }

    public Task NotifyDraftHandedOffAsync(FormAggregate form, EntryRecord draft, string recipientEmail, CancellationToken cancellationToken = default)
    {
        if (!options.EnableOutboundEmail)
        {
            return Task.CompletedTask;
        }

        var subject = $"Form handoff: {form.Name}";
        if (!string.IsNullOrWhiteSpace(options.HandoffFormUrlTemplate) && !options.HandoffFormUrlTemplate.Contains("{draftId}", StringComparison.Ordinal))
            throw new InvalidOperationException("HandoffFormUrlTemplate must include {draftId}.");
        var link = options.HandoffFormUrlTemplate
            .Replace("{slug}", Uri.EscapeDataString(form.Publication.Slug), StringComparison.Ordinal)
            .Replace("{draftId}", draft.Id.ToString(), StringComparison.Ordinal);
        var body = $"A draft for '{form.Name}' has been handed off to you. Draft ID: {draft.Id}.";
        if (!string.IsNullOrWhiteSpace(link)) body += $" Open: {link}";

        return SendWithRetryAsync(
            $"handoff:{draft.Id}:{draft.Revisions.Count}:{recipientEmail}",
            recipientEmail,
            subject,
            body,
            cancellationToken);
    }

    public async Task<HandoffNotificationOutcome> NotifyDraftHandedOffWithResultAsync(FormAggregate form, EntryRecord draft, string recipientEmail, CancellationToken cancellationToken = default)
    {
        if (!options.EnableOutboundEmail) return HandoffNotificationOutcome.Disabled;
        await NotifyDraftHandedOffAsync(form, draft, recipientEmail, cancellationToken);
        return string.Equals(options.EmailProviderStrategy.Trim(), "DryRun", StringComparison.OrdinalIgnoreCase)
            ? HandoffNotificationOutcome.Unknown : HandoffNotificationOutcome.Sent;
    }

    private async Task<string?> SendToApproversAsync(string key, ApprovalStepRecord step, string subject, string body,
        Func<CancellationToken, Task<string?>> afterSend, CancellationToken cancellationToken)
    {
        var recipients = (step.AcceptorMode == ApprovalStepAcceptorMode.AnyOf
                ? step.Acceptors.Select(acceptor => acceptor.Email)
                : [step.ApproverEmail])
            .Where(email => !string.IsNullOrWhiteSpace(email))
            .Select(email => email.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (recipients.Count == 0) throw new InvalidOperationException("The approval step has no email recipients.");
        string? correlationId = null;
        foreach (var recipient in recipients)
        {
            var result = await SendWithRetryAsync($"{key}:{recipient.ToLowerInvariant()}", recipient, subject, body, afterSend, cancellationToken);
            correlationId ??= result;
        }
        return correlationId;
    }

    private async Task<string?> SendWithRetryAsync(
        string key,
        string recipient,
        string subject,
        string body,
        CancellationToken cancellationToken)
    {
        return await SendWithRetryAsync(key, recipient, subject, body, null, cancellationToken);
    }

    private async Task<string?> SendWithRetryAsync(
        string key,
        string recipient,
        string subject,
        string body,
        Func<CancellationToken, Task<string?>>? afterSend,
        CancellationToken cancellationToken)
    {
        if (!sentKeys.TryAdd(key, 0))
        {
            logger.LogDebug("Skipping duplicate email notification for key {NotificationKey}.", key);
            return null;
        }

        Exception? last = null;
        for (var attempt = 1; attempt <= options.EmailRetryCount; attempt++)
        {
            try
            {
                await antiAbuseGuard.CheckOutboundNotificationAllowedAsync("email", recipient, cancellationToken);
                await emailIntegration.SendAsync(recipient, subject, body, cancellationToken);
                telemetry.TrackEmailDelivery("email", success: true);
                if (afterSend is not null)
                {
                    return await afterSend(cancellationToken);
                }
                return null;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                sentKeys.TryRemove(key, out _);
                throw;
            }
            catch (Exception ex) when (attempt < options.EmailRetryCount)
            {
                last = ex;
                telemetry.TrackEmailDelivery("email", success: false);
                telemetry.TrackFailure("email", "send", ex.GetType().Name);
                logger.LogWarning(ex, "Email delivery attempt {Attempt} failed for key {NotificationKey}. Retrying.", attempt, key);
                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(options.EmailRetryDelayMs), cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    sentKeys.TryRemove(key, out _);
                    throw;
                }
            }
            catch (Exception ex)
            {
                last = ex;
                telemetry.TrackEmailDelivery("email", success: false);
                telemetry.TrackFailure("email", "send", ex.GetType().Name);
                logger.LogError(ex, "Email delivery failed on final attempt {Attempt} for key {NotificationKey}.", attempt, key);
                break;
            }
        }

        sentKeys.TryRemove(key, out _);
        logger.LogError(last, "Email delivery failed after {RetryCount} attempts for key {NotificationKey}.", options.EmailRetryCount, key);
        throw new InvalidOperationException(
            $"Email delivery failed after {options.EmailRetryCount} attempt(s) for key '{key}'.",
            last);
    }
}
