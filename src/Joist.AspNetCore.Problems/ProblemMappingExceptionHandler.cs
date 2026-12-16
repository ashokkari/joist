using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Joist.AspNetCore.Problems;

/// <summary>
/// Turns mapped exceptions into ProblemDetails. Unmapped exceptions are left to the next
/// exception handler and finally to <c>UseExceptionHandler</c>'s generic 500 problem, so other
/// handlers work whatever order they were registered in.
/// </summary>
internal sealed class ProblemMappingExceptionHandler(IOptions<ProblemMappingOptions> options) : IExceptionHandler
{
    /// <summary>Non-standard status used by nginx and others for "client closed request".</summary>
    internal const int ClientClosedRequest = 499;

    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        // The client went away: nobody will read a body.
        if (exception is OperationCanceledException && httpContext.RequestAborted.IsCancellationRequested)
        {
            httpContext.Response.StatusCode = ClientClosedRequest;
            return true;
        }

        var problem = FindMapping(options.Value, exception, httpContext);
        if (problem is null)
        {
            return false;
        }

        problem.Status ??= StatusCodes.Status500InternalServerError;

        // ProblemHttpResult goes through IProblemDetailsService (traceId, CustomizeProblemDetails)
        // and falls back to plain JSON when no writer accepts the request.
        await TypedResults.Problem(problem).ExecuteAsync(httpContext);
        return true;
    }

    private static ProblemDetails? FindMapping(ProblemMappingOptions opts, Exception exception, HttpContext context)
    {
        // The most specific mapped type wins: walk from the thrown type up to Exception.
        for (var type = exception.GetType(); type is not null && type != typeof(object); type = type.BaseType)
        {
            if (opts.Mappings.TryGetValue(type, out var factory))
            {
                return factory(exception, context);
            }
        }

        return null;
    }
}
