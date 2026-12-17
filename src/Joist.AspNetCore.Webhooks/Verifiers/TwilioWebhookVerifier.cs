using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;

namespace Joist.AspNetCore.Webhooks.Verifiers;

/// <summary>
/// Verifies Twilio's <c>X-Twilio-Signature</c>: base64 HMAC-SHA1, keyed with the account's auth token,
/// over the full URL followed by the form fields sorted by name. For JSON bodies Twilio adds a
/// <c>bodySHA256</c> query parameter, which is checked too. Duplicates are detected by
/// <c>I-Twilio-Idempotency-Token</c>.
/// </summary>
/// <remarks>
/// The signature covers the public URL Twilio called. Behind a proxy or load balancer, configure
/// forwarded headers, or set <see cref="WebhookSourceOptions.PublicUrl"/>.
/// </remarks>
public sealed class TwilioWebhookVerifier : IWebhookSignatureVerifier
{
    internal const string HeaderName = "X-Twilio-Signature";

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

        var url = request.Url.AbsoluteUri;
        var query = QueryHelpers.ParseQuery(request.Url.Query);
        var content = new StringBuilder(url);
        if (query.TryGetValue("bodySHA256", out var bodyHash))
        {
            var actual = Convert.ToHexString(SHA256.HashData(request.Body.Span));
            if (!string.Equals(actual, bodyHash.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                return WebhookCrypto.Invalid();
            }
        }
        else if (request.ContentType?.StartsWith("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase) == true)
        {
            foreach (var (name, values) in request.Form.OrderBy(f => f.Key, StringComparer.Ordinal))
            {
                foreach (var value in values)
                {
                    content.Append(name).Append(value);
                }
            }
        }

        var data = WebhookCrypto.Utf8(content.ToString());
        foreach (var secret in secrets)
        {
            if (WebhookCrypto.Matches(header, WebhookCrypto.Hmac(HmacAlgorithm.Sha1, WebhookCrypto.Utf8(secret), data), SignatureEncoding.Base64))
            {
                return WebhookVerificationResult.Success();
            }
        }

        return WebhookCrypto.Invalid();
    }

    /// <inheritdoc />
    public string? GetEventId(WebhookRequest request) => request.Header("I-Twilio-Idempotency-Token");
}
