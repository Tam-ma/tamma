using System.Net;
using System.Text.RegularExpressions;

namespace Tamma.Api.Services.Alerts;

/// <summary>
/// Every text a failed alert delivery can have. The text is stored, put in an event and shown on the
/// alert page, so it is one of these fixed descriptions, at most with the HTTP status code. What the
/// other server answered, and the text of an exception, are not part of it.
/// </summary>
public static partial class AlertDeliveryErrors
{
    public const string Unknown = "The delivery failed.";
    public const string AlertMissing = "Parent alert row missing.";
    public const string ChannelMissing = "Channel row missing.";
    public const string ChannelDisabled = "Channel disabled.";
    public const string ChannelTypeUnsupported = "The channel type is not supported.";
    public const string ConfigUnreadable = "Channel config parse failed.";
    public const string SecretUnreadable = "Secret read failed.";
    public const string RequestFailed = "The request could not be sent, or got no answer.";
    public const string TimedOut = "The request timed out.";
    public const string OutboxFailed = "Outbox enqueue failed.";
    public const string EmailAddressMissing = "Channel config missing 'toAddress'.";
    public const string SlackSecretMissing = "Slack channel missing CredentialsSecretId (webhook URL must live in the secret store).";
    public const string SlackSecretEmpty = "Secret store returned empty webhook URL.";
    public const string PagerDutySecretMissing = "PagerDuty channel missing CredentialsSecretId (routing_key must live in the secret store).";
    public const string PagerDutySecretEmpty = "Secret store returned empty routing_key.";
    public const string WebhookUrlMissing = "Webhook channel config missing 'url'.";
    public const string WebhookSecretMissing = "Webhook channel missing CredentialsSecretId (HMAC shared secret must live in the secret store).";
    public const string WebhookSecretEmpty = "Secret store returned empty shared secret.";

    private static readonly HashSet<string> Fixed = new(StringComparer.Ordinal)
    {
        Unknown, AlertMissing, ChannelMissing, ChannelDisabled, ChannelTypeUnsupported, ConfigUnreadable, SecretUnreadable,
        RequestFailed, TimedOut, OutboxFailed, EmailAddressMissing, SlackSecretMissing, SlackSecretEmpty,
        PagerDutySecretMissing, PagerDutySecretEmpty, WebhookUrlMissing, WebhookSecretMissing, WebhookSecretEmpty,
    };

    public static string SlackStatus(HttpStatusCode status) => $"Slack webhook returned {(int)status}.";
    public static string PagerDutyStatus(HttpStatusCode status) => $"PagerDuty returned {(int)status}.";
    public static string WebhookStatus(HttpStatusCode status) => $"Webhook returned {(int)status}.";

    /// <summary>The description for a request that threw.</summary>
    public static string ForException(Exception ex) => ex is TaskCanceledException ? TimedOut : RequestFailed;

    /// <summary>
    /// The text to store or show for <paramref name="error"/>: the text itself when it is one of the
    /// descriptions above, the status code alone when one is known, otherwise <see cref="Unknown"/>.
    /// </summary>
    public static string? Describe(string? error)
    {
        if (error is null || Fixed.Contains(error))
            return error;
        var status = StatusText().Match(error);
        return status.Success ? $"{status.Value}." : Unknown;
    }

    [GeneratedRegex(@"\A(Slack webhook|PagerDuty|Webhook) returned [1-9][0-9]{2}(?=[.:])", RegexOptions.CultureInvariant)]
    private static partial Regex StatusText();
}
