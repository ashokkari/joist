using Keel.AspNetCore.Pagination;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Keel pagination service registration.</summary>
public static class KeelPaginationServiceExtensions
{
    /// <summary>
    /// Configures page-size limits for <see cref="CursorPageQuery"/> and answers invalid cursors
    /// with 400 ProblemDetails. Call <c>app.UseExceptionHandler()</c> to activate the 400 handling.
    /// </summary>
    public static IServiceCollection AddKeelPagination(this IServiceCollection services, Action<PaginationOptions>? configure = null)
    {
        var options = services.AddOptions<PaginationOptions>();
        if (configure is not null)
        {
            options.Configure(configure);
        }

        services.AddProblemDetails();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IExceptionHandler, InvalidCursorExceptionHandler>());
        return services;
    }
}
