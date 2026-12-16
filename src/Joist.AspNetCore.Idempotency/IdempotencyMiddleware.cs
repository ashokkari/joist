using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Joist.AspNetCore.Idempotency;

/// <summary>
/// Runs a request once per idempotency key and replays the stored response for retries.
/// Only endpoints marked with <c>.WithIdempotency()</c> or <see cref="IdempotentAttribute"/> are affected.
/// </summary>
internal sealed class IdempotencyMiddleware(RequestDelegate next, IIdempotencyStore store, IOptions<IdempotencyOptions> options)
{
    internal const string ReplayedHeader = "Idempotent-Replayed";

    public async Task InvokeAsync(HttpContext context)
    {
        var metadata = context.GetEndpoint()?.Metadata.GetMetadata<IIdempotencyMetadata>();
        if (metadata is null)
        {
            await next(context);
            return;
        }

        var opts = options.Value;
        var values = context.Request.Headers[opts.HeaderName];
        if (StringValues.IsNullOrEmpty(values))
        {
            if (metadata.Required)
            {
                await WriteProblemAsync(context, StatusCodes.Status400BadRequest, "Missing idempotency key",
                    $"This endpoint requires an '{opts.HeaderName}' header.");
                return;
            }

            await next(context);
            return;
        }

        var key = values.Count == 1 ? values[0] : null;
        if (string.IsNullOrWhiteSpace(key) || key.Length > opts.MaxKeyLength)
        {
            await WriteProblemAsync(context, StatusCodes.Status400BadRequest, "Invalid idempotency key",
                $"Send exactly one '{opts.HeaderName}' header of at most {opts.MaxKeyLength} characters.");
            return;
        }

        var ct = context.RequestAborted;
        var storeKey = BuildStoreKey(opts.ScopeResolver(context), context.Request, key);
        var fingerprint = await ComputeFingerprintAsync(context.Request, ct);
        var begin = await store.TryBeginAsync(storeKey, fingerprint, opts.LockTimeout, ct);

        switch (begin.Status)
        {
            case IdempotencyStatus.InProgress:
                context.Response.Headers.RetryAfter = "1";
                await WriteProblemAsync(context, StatusCodes.Status409Conflict, "Request in progress",
                    "A request with this idempotency key is still being processed. Retry shortly.");
                return;

            case IdempotencyStatus.Completed when begin.Record!.Fingerprint != fingerprint:
                await WriteProblemAsync(context, StatusCodes.Status422UnprocessableEntity, "Idempotency key reused",
                    "This idempotency key was already used for a different request.");
                return;

            case IdempotencyStatus.Completed:
                await ReplayAsync(context, begin.Record!, ct);
                return;

            default:
                await ExecuteAndStoreAsync(context, metadata, opts, storeKey, fingerprint);
                return;
        }
    }

    private async Task ExecuteAndStoreAsync(HttpContext context, IIdempotencyMetadata metadata, IdempotencyOptions opts, string storeKey, string fingerprint)
    {
        var response = context.Response;
        var originalBody = response.Body;
        var stored = false;

        // Buffer the body so it can be stored. Setting Response.Body also redirects BodyWriter.
        using var buffer = new MemoryStream();
        response.Body = buffer;
        try
        {
            await next(context);
            response.Body = originalBody;

            if (opts.ShouldStoreStatusCode(response.StatusCode) && buffer.Length <= opts.MaxResponseBodySize)
            {
                var record = new IdempotencyRecord
                {
                    Fingerprint = fingerprint,
                    StatusCode = response.StatusCode,
                    ContentType = response.ContentType,
                    Headers = CaptureHeaders(response.Headers, opts.ReplayedHeaders),
                    Body = buffer.ToArray(),
                };

                // Not tied to RequestAborted: the work is done and must be recorded even if the client left.
                await store.CompleteAsync(storeKey, record, metadata.Expiration ?? opts.Expiration, CancellationToken.None);
                stored = true;
            }

            buffer.Position = 0;
            await buffer.CopyToAsync(originalBody, context.RequestAborted);
        }
        finally
        {
            response.Body = originalBody;
            if (!stored)
            {
                await store.ReleaseAsync(storeKey, CancellationToken.None);
            }
        }
    }

    private static async Task ReplayAsync(HttpContext context, IdempotencyRecord record, CancellationToken ct)
    {
        var response = context.Response;
        response.StatusCode = record.StatusCode;
        if (record.ContentType is not null)
        {
            response.ContentType = record.ContentType;
        }

        foreach (var (name, value) in record.Headers)
        {
            response.Headers[name] = new StringValues(value);
        }

        response.Headers[ReplayedHeader] = "true";
        response.ContentLength = record.Body.Length;
        await response.Body.WriteAsync(record.Body, ct);
    }

    private static Dictionary<string, string?[]> CaptureHeaders(IHeaderDictionary headers, ISet<string> names)
    {
        var captured = new Dictionary<string, string?[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in names)
        {
            if (headers.TryGetValue(name, out var value) && value.Count > 0)
            {
                captured[name] = value.ToArray();
            }
        }

        return captured;
    }

    // Hashed so the key has a fixed length whatever store sits behind it.
    private static string BuildStoreKey(string? scope, HttpRequest request, string key)
    {
        var raw = $"{scope}\n{request.Method}\n{request.PathBase}{request.Path}\n{key}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));
    }

    private static async Task<string> ComputeFingerprintAsync(HttpRequest request, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes($"{request.Method}\n{request.Path}\n{request.QueryString}\n"));

        request.EnableBuffering();
        var chunk = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            int read;
            while ((read = await request.Body.ReadAsync(chunk.AsMemory(0, chunk.Length), ct)) > 0)
            {
                hash.AppendData(chunk, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
            request.Body.Position = 0;
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static Task WriteProblemAsync(HttpContext context, int status, string title, string detail) =>
        TypedResults.Problem(detail: detail, statusCode: status, title: title).ExecuteAsync(context);
}
