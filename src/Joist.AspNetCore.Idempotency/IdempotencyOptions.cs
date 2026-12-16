using System.Security.Claims;
using Microsoft.AspNetCore.Http;

namespace Joist.AspNetCore.Idempotency;

/// <summary>Options for idempotency-key handling.</summary>
public sealed class IdempotencyOptions
{
    /// <summary>Request header that carries the key. Default <c>Idempotency-Key</c>.</summary>
    public string HeaderName { get; set; } = "Idempotency-Key";

    /// <summary>Longest key accepted. Longer keys are rejected with 400. Default 255.</summary>
    public int MaxKeyLength { get; set; } = 255;

    /// <summary>How long a completed response is kept for replay. Default 24 hours.</summary>
    public TimeSpan Expiration { get; set; } = TimeSpan.FromHours(24);

    /// <summary>
    /// How long a key stays locked while its first request runs. A crashed request frees the key
    /// after this time. Default 1 minute.
    /// </summary>
    public TimeSpan LockTimeout { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Responses with a larger body are returned normally but not stored. Default 1 MiB.</summary>
    public long MaxResponseBodySize { get; set; } = 1024 * 1024;

    /// <summary>Response headers stored and sent again on replay (Content-Type is always kept).</summary>
    public ISet<string> ReplayedHeaders { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "Location", "ETag", "Content-Location", "Last-Modified",
    };

    /// <summary>
    /// Returns the scope a key belongs to, so two users sending the same key never see each
    /// other's responses. Default: the authenticated user's NameIdentifier claim, else their name.
    /// </summary>
    public Func<HttpContext, string?> ScopeResolver { get; set; } = static context =>
        context.User.Identity?.IsAuthenticated == true
            ? context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? context.User.Identity.Name
            : null;

    /// <summary>
    /// Decides which status codes are stored for replay. Default: everything below 500, so
    /// server errors free the key and the client can retry.
    /// </summary>
    public Func<int, bool> ShouldStoreStatusCode { get; set; } = static status => status < 500;
}
