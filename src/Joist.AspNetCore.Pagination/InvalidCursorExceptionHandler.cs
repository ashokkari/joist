using Joist.Pagination;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;

namespace Joist.AspNetCore.Pagination;

/// <summary>Answers an <see cref="InvalidCursorException"/> with a 400 ProblemDetails.</summary>
internal sealed class InvalidCursorExceptionHandler : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        if (exception is not InvalidCursorException)
        {
            return false;
        }

        await TypedResults.Problem(
                detail: exception.Message,
                statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid cursor")
            .ExecuteAsync(httpContext);
        return true;
    }
}
