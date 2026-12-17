namespace Joist.AspNetCore.Webhooks.Verifiers;

/// <summary>
/// Verifies GitHub's <c>X-Hub-Signature-256</c> header (HMAC-SHA256 of the body, <c>sha256=</c> hex).
/// Duplicates are detected by <c>X-GitHub-Delivery</c>, which stays the same when a delivery is redelivered.
/// </summary>
public sealed class GitHubWebhookVerifier : IWebhookSignatureVerifier
{
    private static readonly HmacWebhookVerifier s_inner = new(new HmacSignatureOptions
    {
        SignatureHeader = "X-Hub-Signature-256",
        Prefix = "sha256=",
        EventIdHeader = "X-GitHub-Delivery",
    });

    /// <inheritdoc />
    public WebhookVerificationResult Verify(WebhookRequest request, IReadOnlyList<string> secrets, DateTimeOffset now, TimeSpan tolerance) =>
        s_inner.Verify(request, secrets, now, tolerance);

    /// <inheritdoc />
    public string? GetEventId(WebhookRequest request) => s_inner.GetEventId(request);
}
