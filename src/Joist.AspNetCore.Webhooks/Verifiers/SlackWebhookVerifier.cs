namespace Joist.AspNetCore.Webhooks.Verifiers;

/// <summary>
/// Verifies Slack's <c>X-Slack-Signature</c> (<c>v0=</c> hex HMAC-SHA256 over
/// <c>v0:{timestamp}:{body}</c>, keyed with the app's signing secret) and
/// <c>X-Slack-Request-Timestamp</c>. Events API deliveries are deduplicated by <c>event_id</c>.
/// </summary>
public sealed class SlackWebhookVerifier : IWebhookSignatureVerifier
{
    private static readonly HmacWebhookVerifier s_inner = new(new HmacSignatureOptions
    {
        SignatureHeader = "X-Slack-Signature",
        Prefix = "v0=",
        TimestampHeader = "X-Slack-Request-Timestamp",
        SignedContent = static (timestamp, body) => WebhookCrypto.Concat($"v0:{timestamp}:", body.Span),
    });

    /// <inheritdoc />
    public WebhookVerificationResult Verify(WebhookRequest request, IReadOnlyList<string> secrets, DateTimeOffset now, TimeSpan tolerance) =>
        s_inner.Verify(request, secrets, now, tolerance);

    /// <inheritdoc />
    public string? GetEventId(WebhookRequest request) =>
        request.ContentType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true
            ? WebhookJson.TopLevelString(request.Body, "event_id")
            : null;
}
