namespace Joist.AspNetCore.Webhooks.Verifiers;

/// <summary>Verifies an HMAC signature over the body, and optionally a timestamp.</summary>
public sealed class HmacWebhookVerifier : IWebhookSignatureVerifier
{
    private readonly HmacSignatureOptions _options;

    /// <summary>Creates the verifier.</summary>
    public HmacWebhookVerifier(HmacSignatureOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.SignatureHeader);
        _options = options;
    }

    /// <inheritdoc />
    public WebhookVerificationResult Verify(WebhookRequest request, IReadOnlyList<string> secrets, DateTimeOffset now, TimeSpan tolerance)
    {
        if (secrets.Count == 0)
        {
            return WebhookCrypto.NoSecret();
        }

        var header = request.Header(_options.SignatureHeader);
        if (header is null)
        {
            return WebhookCrypto.Missing(_options.SignatureHeader);
        }

        if (_options.Prefix is { Length: > 0 } prefix)
        {
            if (!header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return WebhookCrypto.Invalid();
            }

            header = header[prefix.Length..];
        }

        string? timestampText = null;
        DateTimeOffset? timestamp = null;
        if (_options.TimestampHeader is { } timestampHeader)
        {
            timestampText = request.Header(timestampHeader);
            if (!WebhookCrypto.TryParseUnixSeconds(timestampText, out var parsed))
            {
                return WebhookVerificationResult.Fail(WebhookFailureReason.MissingTimestamp, $"The '{timestampHeader}' header is missing or not a Unix timestamp.");
            }

            if (WebhookCrypto.CheckTimestamp(parsed, now, tolerance) is { } stale)
            {
                return stale;
            }

            timestamp = parsed;
        }

        var content = _options.SignedContent?.Invoke(timestampText, request.Body)
            ?? (timestampText is null ? request.Body.ToArray() : WebhookCrypto.Concat(timestampText + ".", request.Body.Span));

        foreach (var secret in secrets)
        {
            var key = _options.SecretIsBase64 ? Convert.FromBase64String(secret) : WebhookCrypto.Utf8(secret);
            if (WebhookCrypto.Matches(header.Trim(), WebhookCrypto.Hmac(_options.Algorithm, key, content), _options.Encoding))
            {
                return timestamp is { } ts ? WebhookVerificationResult.Success(ts) : WebhookVerificationResult.Success();
            }
        }

        return WebhookCrypto.Invalid();
    }

    /// <inheritdoc />
    public string? GetEventId(WebhookRequest request) =>
        _options.EventIdHeader is { } name ? request.Header(name) : null;
}
