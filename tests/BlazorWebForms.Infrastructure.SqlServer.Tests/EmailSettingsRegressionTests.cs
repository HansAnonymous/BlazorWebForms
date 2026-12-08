using System.Net;
using BlazorWebForms.Core.Abstractions;
using BlazorWebForms.Core.Models;
using BlazorWebForms.Infrastructure.SqlServer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

internal static class EmailSettingsRegressionTests
{
    public static async Task RunAsync()
    {
        var handler = new RecordingHandler();
        var services = CreateServices("SendGrid", ["allowed@example.test"], handler);
        await using var provider = services.BuildServiceProvider();
        var notifier = provider.GetRequiredService<IEmailNotifier>();
        var form = new FormAggregate { Name = "Test", Publication = { Slug = "example form" } };
        var draft = new EntryRecord();
        var result = await notifier.NotifyDraftHandedOffWithResultAsync(form, draft, "ALLOWED@example.test");
        Check(result == HandoffNotificationOutcome.Sent && handler.Count == 1, "Allowed recipient is sent through SendGrid");
        Check(handler.Body.Contains("ALLOWED@example.test") && handler.Body.Contains(draft.Id.ToString()) && handler.Body.Contains("example%20form"), "Handoff recipient and draft link are included");
        try
        {
            await notifier.NotifyDraftHandedOffWithResultAsync(form, draft, "blocked@example.test");
            throw new Exception("Blocked recipient unexpectedly succeeded.");
        }
        catch (InvalidOperationException) { }
        Check(handler.Count == 1, "Non-allowlisted recipient never reaches SendGrid");

        var dryServices = CreateServices("DryRun", [], handler);
        await using var dryProvider = dryServices.BuildServiceProvider();
        var dry = await dryProvider.GetRequiredService<IEmailNotifier>().NotifyDraftHandedOffWithResultAsync(form, draft, "any@example.test");
        Check(dry == HandoffNotificationOutcome.Unknown && handler.Count == 1, "Dry run does not claim delivery or send HTTP");

        var disabledServices = CreateServices("SendGrid", [], handler, enabled: false);
        await using var disabledProvider = disabledServices.BuildServiceProvider();
        var disabled = await disabledProvider.GetRequiredService<IEmailNotifier>().NotifyDraftHandedOffWithResultAsync(form, draft, "any@example.test");
        Check(disabled == HandoffNotificationOutcome.Disabled && handler.Count == 1, "Disabled delivery requires no credentials or allowed recipients and sends nothing");

        foreach (var (strategy, recipients) in new[] { ("SendGrid", Array.Empty<string>()), ("typo", new[] { "allowed@example.test" }) })
        {
            try
            {
                CreateServices(strategy, recipients, handler);
                throw new Exception("Invalid email configuration unexpectedly succeeded.");
            }
            catch (OptionsValidationException) { }
        }

        form.Notifications.Add(new FormNotificationRule { Email = "allowed@example.test" });
        draft.SubmittedByEmail = "allowed@example.test";
        var step = new ApprovalStepRecord { ApproverEmail = "allowed@example.test" };
        var invitation = new FormInvitation { Email = "allowed@example.test" };
        async Task VerifyRecipient(Func<Task> send, string subject)
        {
            var before = handler.Count;
            await send();
            Check(handler.Count == before + 1 && handler.Body.Contains("allowed@example.test") &&
                !handler.Body.Contains("integration@example.com") && handler.Body.Contains(subject),
                $"{subject} reaches its real recipient");
        }
        await VerifyRecipient(() => notifier.NotifyManagersAsync(form, draft), "New submission");
        await VerifyRecipient(() => notifier.NotifyApproverAssignedAsync(form, draft, step, "assignment"), "Approval requested");
        await VerifyRecipient(() => notifier.NotifyApproverReminderAsync(form, draft, step, "reminder"), "Approval reminder");
        await VerifyRecipient(() => notifier.NotifyEntryApprovedAsync(form, draft), "Entry approved");
        await VerifyRecipient(() => notifier.NotifyEntryRejectedAsync(form, draft, step), "Entry rejected");
        await VerifyRecipient(() => notifier.NotifyInvitationCreatedAsync(form, invitation), "Invitation to");
        await VerifyRecipient(() => notifier.NotifyInvitationAcceptedAsync(form, invitation), "Invitation accepted");
        await VerifyRecipient(() => notifier.NotifyInvitationRevokedAsync(form, invitation), "Invitation revoked");

        var anyOfServices = CreateServices("SendGrid", ["one@example.test", "two@example.test"], handler);
        await using var anyOfProvider = anyOfServices.BuildServiceProvider();
        var anyOfNotifier = anyOfProvider.GetRequiredService<IEmailNotifier>();
        var anyOf = new ApprovalStepRecord { AcceptorMode = ApprovalStepAcceptorMode.AnyOf,
            Acceptors = [new() { Email = "one@example.test" }, new() { Email = "two@example.test" }] };
        var beforeAnyOf = handler.Count;
        await anyOfNotifier.NotifyApproverAssignedAsync(form, draft, anyOf, "any-of");
        Check(handler.Count == beforeAnyOf + 2 && handler.Body.Contains("two@example.test"), "Any-of assignment notifies both acceptors");
        await anyOfNotifier.NotifyApproverAssignedAsync(form, draft, anyOf, "any-of");
        Check(handler.Count == beforeAnyOf + 2, "Any-of duplicate assignments are suppressed per recipient");
        Console.WriteLine("Email settings regression tests passed.");
    }

    private static ServiceCollection CreateServices(string strategy, string[] recipients, RecordingHandler handler, bool enabled = true)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddBlazorWebFormsSqlServer(options =>
        {
            options.EnableOutboundEmail = enabled;
            options.EmailProviderStrategy = strategy;
            options.EmailFromAddress = "sender@example.test";
            options.SendGridApiKey = enabled ? "test-key" : null;
            options.RestrictEmailRecipients = true;
            options.EmailRecipientAllowList = recipients;
            options.EmailRetryCount = 1;
            options.HandoffFormUrlTemplate = "https://forms.example.test/forms/{slug}?draft={draftId}";
        });
        services.AddSingleton<IHttpClientFactory>(new FakeClientFactory(handler));
        return services;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private sealed class FakeClientFactory(RecordingHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public int Count { get; set; }
        public string Body { get; set; } = string.Empty;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Count++;
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        }
    }
}
