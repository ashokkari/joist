using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Primitives;

namespace Joist.AspNetCore.Webhooks;

/// <summary>
/// Checks the signature of an incoming webhook. Joist includes verifiers for common providers
/// (see <see cref="WebhookBuilder"/>); implement this for any other scheme.
/// </summary>
public interface IWebhookSignatureVerifier
{
    /// <summary>
    /// Verifies <paramref name="request"/> against each of <paramref name="secrets"/> (several are
    /// allowed while a secret is being rotated).
    /// </summary>
    /// <param name="request">The raw request.</param>
    /// <param name="secrets">The signing secrets that are currently valid.</param>
    /// <param name="now">The current time, for timestamp checks.</param>
    /// <param name="tolerance">How far the signed timestamp may be from <paramref name="now"/>.</param>
    WebhookVerificationResult Verify(WebhookRequest request, IReadOnlyList<string> secrets, DateTimeOffset now, TimeSpan tolerance);

    /// <summary>
    /// The provider's unique id for this delivery or event, used to detect duplicates, or null if the
    /// provider sends none.
    /// </summary>
    string? GetEventId(WebhookRequest request);
}

/// <summary>An incoming webhook request, with its body already read.</summary>
public sealed class WebhookRequest
{
    private IReadOnlyDictionary<string, StringValues>? _form;

    /// <summary>Creates a request.</summary>
    public WebhookRequest(string method, Uri url, IHeaderDictionary headers, ReadOnlyMemory<byte> body, string? contentType = null)
    {
        Method = method;
        Url = url;
        Headers = headers;
        Body = body;
        ContentType = contentType;
    }

    /// <summary>The HTTP method.</summary>
    public string Method { get; }

    /// <summary>The full URL the provider called, as some signatures cover it (Twilio).</summary>
    public Uri Url { get; }

    /// <summary>The request headers.</summary>
    public IHeaderDictionary Headers { get; }

    /// <summary>The raw body, exactly as received. Signatures are computed over these bytes.</summary>
    public ReadOnlyMemory<byte> Body { get; }

    /// <summary>The request Content-Type.</summary>
    public string? ContentType { get; }

    /// <summary>The body decoded as UTF-8.</summary>
    public string BodyText => Encoding.UTF8.GetString(Body.Span);

    /// <summary>The single value of a header, or null if it is missing or repeated.</summary>
    public string? Header(string name) =>
        Headers.TryGetValue(name, out var value) && value.Count == 1 ? value[0] : null;

    /// <summary>The body parsed as <c>application/x-www-form-urlencoded</c> fields.</summary>
    public IReadOnlyDictionary<string, StringValues> Form =>
        _form ??= QueryHelpers.ParseQuery(BodyText);
}

/// <summary>Why a webhook was rejected.</summary>
public enum WebhookFailureReason
{
    /// <summary>No signature header was sent.</summary>
    MissingSignature,

    /// <summary>The signature doesn't match any configured secret.</summary>
    InvalidSignature,

    /// <summary>The signature covers a timestamp, and it is missing or can't be read.</summary>
    MissingTimestamp,

    /// <summary>The signed timestamp is outside the allowed tolerance, so this may be a replay.</summary>
    TimestampOutOfRange,

    /// <summary>No signing secret is configured for this source (or tenant).</summary>
    NoSecret,

    /// <summary>The body is larger than allowed.</summary>
    BodyTooLarge,
}

/// <summary>The result of <see cref="IWebhookSignatureVerifier.Verify"/>.</summary>
public sealed class WebhookVerificationResult
{
    private static readonly WebhookVerificationResult s_success = new(true, null, null, null);

    private WebhookVerificationResult(bool succeeded, WebhookFailureReason? reason, string? message, DateTimeOffset? timestamp)
    {
        Succeeded = succeeded;
        FailureReason = reason;
        Message = message;
        Timestamp = timestamp;
    }

    /// <summary>True when the signature is valid.</summary>
    public bool Succeeded { get; }

    /// <summary>Why verification failed.</summary>
    public WebhookFailureReason? FailureReason { get; }

    /// <summary>A description of the failure, safe to log.</summary>
    public string? Message { get; }

    /// <summary>The signed timestamp, when the scheme has one.</summary>
    public DateTimeOffset? Timestamp { get; }

    /// <summary>A valid signature with no signed timestamp.</summary>
    public static WebhookVerificationResult Success() => s_success;

    /// <summary>A valid signature over <paramref name="timestamp"/>.</summary>
    public static WebhookVerificationResult Success(DateTimeOffset timestamp) => new(true, null, null, timestamp);

    /// <summary>A rejected request.</summary>
    public static WebhookVerificationResult Fail(WebhookFailureReason reason, string message) => new(false, reason, message, null);
}
