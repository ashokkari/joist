namespace Joist.AspNetCore.Webhooks.Verifiers;

/// <summary>
/// Verifies the <see href="https://www.standardwebhooks.com/">Standard Webhooks</see> scheme, used by
/// Svix and services built on it (Clerk, Resend, Brex, and others): <c>webhook-id</c>,
/// <c>webhook-timestamp</c> and <c>webhook-signature</c> headers (or their <c>svix-</c> equivalents),
/// HMAC-SHA256 over <c>{id}.{timestamp}.{body}</c> with a <c>whsec_</c> base64 secret.
/// </summary>
public sealed class StandardWebhooksVerifier : IWebhookSignatureVerifier
{
    private const string SecretPrefix = "whsec_";

    /// <inheritdoc />
    public WebhookVerificationResult Verify(WebhookRequest request, IReadOnlyList<string> secrets, DateTimeOffset now, TimeSpan tolerance)
    {
        if (secrets.Count == 0)
        {
            return WebhookCrypto.NoSecret();
        }

        var id = GetEventId(request);
        var timestampText = Header(request, "timestamp");
        var signatureHeader = Header(request, "signature");
        if (signatureHeader is null || id is null)
        {
            return WebhookCrypto.Missing("webhook-signature");
        }

        if (!WebhookCrypto.TryParseUnixSeconds(timestampText, out var timestamp))
        {
            return WebhookVerificationResult.Fail(WebhookFailureReason.MissingTimestamp, "The webhook-timestamp header is missing or not a Unix timestamp.");
        }

        if (WebhookCrypto.CheckTimestamp(timestamp, now, tolerance) is { } stale)
        {
            return stale;
        }

        var content = WebhookCrypto.Concat($"{id}.{timestampText}.", request.Body.Span);
        foreach (var secret in secrets)
        {
            byte[] key;
            try
            {
                key = Convert.FromBase64String(secret.StartsWith(SecretPrefix, StringComparison.Ordinal) ? secret[SecretPrefix.Length..] : secret);
            }
            catch (FormatException)
            {
                throw new InvalidOperationException("A Standard Webhooks secret must be base64, optionally prefixed with 'whsec_'.");
            }

            var expected = WebhookCrypto.Hmac(HmacAlgorithm.Sha256, key, content);
            foreach (var entry in signatureHeader.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (entry.StartsWith("v1,", StringComparison.Ordinal)
                    && WebhookCrypto.Matches(entry[3..], expected, SignatureEncoding.Base64))
                {
                    return WebhookVerificationResult.Success(timestamp);
                }
            }
        }

        return WebhookCrypto.Invalid();
    }

    /// <inheritdoc />
    public string? GetEventId(WebhookRequest request) => Header(request, "id");

    private static string? Header(WebhookRequest request, string name) =>
        request.Header("webhook-" + name) ?? request.Header("svix-" + name);
}
