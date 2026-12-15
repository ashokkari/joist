using Microsoft.AspNetCore.Builder;

namespace Microsoft.Extensions.DependencyInjection
{
    /// <summary>Registers every Keel feature at once.</summary>
    public static class KeelServiceCollectionExtensions
    {
        /// <summary>
        /// Registers ProblemDetails mapping, idempotency (in-memory store) and pagination with
        /// defaults. Configure further with the individual <c>AddKeel*</c> methods.
        /// </summary>
        public static IServiceCollection AddKeel(this IServiceCollection services) => services
            .AddKeelProblemDetails()
            .AddKeelIdempotency()
            .AddKeelPagination();
    }
}

namespace Microsoft.AspNetCore.Builder
{
    /// <summary>Adds every Keel middleware at once.</summary>
    public static class KeelApplicationBuilderExtensions
    {
        /// <summary>
        /// Adds <c>UseExceptionHandler()</c> (ProblemDetails) and the idempotency middleware.
        /// If you use authentication, call <c>UseExceptionHandler()</c>, then your auth middleware,
        /// then <c>UseKeelIdempotency()</c> yourself instead, so keys are scoped per user.
        /// </summary>
        public static IApplicationBuilder UseKeel(this IApplicationBuilder app) => app
            .UseExceptionHandler()
            .UseKeelIdempotency();
    }
}
