using System.Diagnostics;
using Joist.AspNetCore.Problems;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>ProblemDetails service registration.</summary>
public static class JoistProblemServiceExtensions
{
    /// <summary>
    /// Registers <c>AddProblemDetails</c> and an exception handler that maps exceptions to
    /// ProblemDetails. Call <c>app.UseExceptionHandler()</c> to activate it.
    /// </summary>
    /// <remarks>
    /// Default mapping: BadHttpRequestException → its own status code. Unmapped exceptions get
    /// ASP.NET Core's generic 500 problem with no internal details. Add your own with <c>Map</c>.
    /// Every problem gets <c>instance</c> ("GET /orders/42") and <c>traceId</c>.
    /// </remarks>
    public static IServiceCollection AddJoistProblemDetails(this IServiceCollection services, Action<ProblemMappingOptions>? configure = null)
    {
        services.AddProblemDetails();
        services.AddOptions<ProblemDetailsOptions>()
            .Configure<IOptions<ProblemMappingOptions>>((problemOptions, mapping) =>
            {
                var previous = problemOptions.CustomizeProblemDetails;
                problemOptions.CustomizeProblemDetails = ctx =>
                {
                    var request = ctx.HttpContext.Request;
                    ctx.ProblemDetails.Instance ??= $"{request.Method} {request.Path}";

                    // .NET 9+ adds traceId itself; .NET 8 does not. Same value .NET 9 uses.
                    if (!ctx.ProblemDetails.Extensions.ContainsKey("traceId"))
                    {
                        ctx.ProblemDetails.Extensions["traceId"] = Activity.Current?.Id ?? ctx.HttpContext.TraceIdentifier;
                    }

                    if (mapping.Value.IncludeExceptionDetails &&
                        ctx.HttpContext.Features.Get<IExceptionHandlerFeature>()?.Error is { } exception)
                    {
                        ctx.ProblemDetails.Extensions["exceptionType"] = exception.GetType().FullName;
                        ctx.ProblemDetails.Extensions["exceptionMessage"] = exception.Message;
                        ctx.ProblemDetails.Extensions["stackTrace"] = exception.StackTrace;
                    }

                    previous?.Invoke(ctx);
                };
            });

        var options = services.AddOptions<ProblemMappingOptions>().Configure(o => o.MapDefaults());
        if (configure is not null)
        {
            options.Configure(configure);
        }

        services.AddExceptionHandler<ProblemMappingExceptionHandler>();
        return services;
    }
}
