using Microsoft.AspNetCore.Builder;

namespace Microsoft.Extensions.DependencyInjection
{
    /// <summary>Registers every Joist feature at once.</summary>
    public static class JoistServiceCollectionExtensions
    {
        /// <summary>
        /// Registers ProblemDetails mapping, idempotency (in-memory store) and pagination with
        /// defaults. Configure further with the individual <c>AddJoist*</c> methods.
        /// </summary>
        public static IServiceCollection AddJoist(this IServiceCollection services) => services
            .AddJoistProblemDetails()
            .AddJoistIdempotency()
            .AddJoistPagination();
    }
}

namespace Microsoft.AspNetCore.Builder
{
    /// <summary>Adds every Joist middleware at once.</summary>
    public static class JoistApplicationBuilderExtensions
    {
        /// <summary>
        /// Adds <c>UseExceptionHandler()</c> (ProblemDetails) and the idempotency middleware.
        /// If you use authentication, call <c>UseExceptionHandler()</c>, then your auth middleware,
        /// then <c>UseJoistIdempotency()</c> yourself instead, so keys are scoped per user.
        /// </summary>
        public static IApplicationBuilder UseJoist(this IApplicationBuilder app) => app
            .UseExceptionHandler()
            .UseJoistIdempotency();
    }
}
