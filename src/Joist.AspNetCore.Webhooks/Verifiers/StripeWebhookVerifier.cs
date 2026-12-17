namespace Joist.AspNetCore.Webhooks.Verifiers;

/// <summary>
/// Verifies Stripe's <c>Stripe-Signature</c> header: HMAC-SHA256 over <c>{t}.{body}</c> with the
/// endpoint's signing secret (<c>whsec_...</c>), and checks the timestamp. Duplicates are detected
/// by the event <c>id</c> in the body.
/// </summary>
public sealed class StripeWebhookVerifier : IWebhookSignatureVerifier
{
    internal const string HeaderName = "Stripe-Signature";

    /// <inheritdoc />
    public WebhookVerificationResult Verify(WebhookRequest request, IReadOnlyList<string> secrets, DateTimeOffset now, TimeSpan tolerance)
    {
        if (secrets.Count == 0)
        {
            return WebhookCrypto.NoSecret();
        }

        var header = request.Header(HeaderName);
        if (header is null)
        {
            return WebhookCrypto.Missing(HeaderName);
        }

        string? t = null;
        var signatures = new List<string>();
        foreach (var part in header.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }

            var key = part[..eq];
            if (key == "t")
            {
                t = part[(eq + 1)..];
            }
            else if (key == "v1")
            {
                signatures.Add(part[(eq + 1)..]);
            }
        }

        if (!WebhookCrypto.TryParseUnixSeconds(t, out var timestamp))
        {
            return WebhookVerificationResult.Fail(WebhookFailureReason.MissingTimestamp, "The Stripe-Signature header has no valid timestamp.");
        }

        if (signatures.Count == 0)
        {
            return WebhookVerificationResult.Fail(WebhookFailureReason.MissingSignature, "The Stripe-Signature header has no v1 signature.");
        }

        if (WebhookCrypto.CheckTimestamp(timestamp, now, tolerance) is { } stale)
        {
            return stale;
        }

        var content = WebhookCrypto.Concat(t + ".", request.Body.Span);
        foreach (var secret in secrets)
        {
            var expected = WebhookCrypto.Hmac(HmacAlgorithm.Sha256, WebhookCrypto.Utf8(secret), content);
            foreach (var signature in signatures)
            {
                if (WebhookCrypto.Matches(signature, expected, SignatureEncoding.Hex))
                {
                    return WebhookVerificationResult.Success(timestamp);
                }
            }
        }

        return WebhookCrypto.Invalid();
    }

    /// <inheritdoc />
    public string? GetEventId(WebhookRequest request) => WebhookJson.TopLevelString(request.Body, "id");
}
