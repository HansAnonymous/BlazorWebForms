using BlazorWebForms.Core.Abstractions;

namespace BlazorWebForms.Infrastructure.SqlServer.Integrations;

internal sealed class EmailIntegrationRouter(
    BlazorWebFormsSqlServerOptions options,
    SmtpEmailIntegration smtp,
    SendGridEmailIntegration sendGrid,
    GraphEmailIntegration graph,
    DryRunEmailIntegration dryRun) : IEmailIntegration
{
    public Task SendAsync(string to, string subject, string body, CancellationToken cancellationToken = default)
    {
        if (options.RestrictEmailRecipients && !string.Equals(options.EmailProviderStrategy.Trim(), "DryRun", StringComparison.OrdinalIgnoreCase)
            && !options.EmailRecipientAllowList.Contains(to, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException("The email recipient is not on the allowed recipient list.");
        return GetActiveIntegration().SendAsync(to, subject, body, cancellationToken);
    }

    private IEmailIntegration GetActiveIntegration()
    {
        return options.EmailProviderStrategy.Trim().ToLowerInvariant() switch
        {
            "smtp" => smtp,
            "sendgrid" => sendGrid,
            "graph" => graph,
            "dryrun" => dryRun,
            _ => throw new InvalidOperationException("Unknown email provider strategy.")
        };
    }
}
