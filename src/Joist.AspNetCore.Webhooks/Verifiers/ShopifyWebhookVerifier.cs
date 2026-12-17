namespace Joist.AspNetCore.Webhooks.Verifiers;

/// <summary>
/// Verifies Shopify's <c>X-Shopify-Hmac-Sha256</c> header (base64 HMAC-SHA256 of the body, keyed with
/// the app's client secret). Duplicates are detected by <c>X-Shopify-Webhook-Id</c>.
/// </summary>
public sealed class ShopifyWebhookVerifier : IWebhookSignatureVerifier
{
    private static readonly HmacWebhookVerifier s_inner = new(new HmacSignatureOptions
    {
        SignatureHeader = "X-Shopify-Hmac-Sha256",
        Encoding = SignatureEncoding.Base64,
        EventIdHeader = "X-Shopify-Webhook-Id",
    });

    /// <inheritdoc />
    public WebhookVerificationResult Verify(WebhookRequest request, IReadOnlyList<string> secrets, DateTimeOffset now, TimeSpan tolerance) =>
        s_inner.Verify(request, secrets, now, tolerance);

    /// <inheritdoc />
    public string? GetEventId(WebhookRequest request) => s_inner.GetEventId(request);
}
