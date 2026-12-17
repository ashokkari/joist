using Microsoft.CodeAnalysis;

namespace Joist.AspNetCore.Analyzers;

internal static class Descriptors
{
    private const string Category = "Joist.Production";
    private const string Docs = "https://github.com/ashokkari/joist/tree/main/src/Joist.AspNetCore.Analyzers#";

    private static DiagnosticDescriptor Rule(string id, string title, string message, DiagnosticSeverity severity, string description, bool enabled = true) =>
        new(id, title, message, Category, severity, enabled, description, Docs + id.ToLowerInvariant());

    public static readonly DiagnosticDescriptor AnyOriginWithCredentials = Rule(
        "JOIST1001",
        "CORS policy allows any origin with credentials",
        "This CORS policy combines AllowAnyOrigin() with AllowCredentials(), which ASP.NET Core rejects with an exception when the policy is built. List the allowed origins with WithOrigins(...).",
        DiagnosticSeverity.Error,
        "The CORS protocol doesn't allow a wildcard origin together with credentials, so CorsPolicyBuilder.Build() throws.");

    public static readonly DiagnosticDescriptor AnyOriginAllowedWithCredentials = Rule(
        "JOIST1002",
        "CORS policy lets every website make authenticated requests",
        "SetIsOriginAllowed always returns true and the policy allows credentials, so any website can call this API with the user's cookies. Check the origin against a list.",
        DiagnosticSeverity.Warning,
        "A predicate that accepts every origin, combined with AllowCredentials(), reflects any Origin header back and sends cookies cross-site.");

    public static readonly DiagnosticDescriptor ForwardedHeadersNotConfigured = Rule(
        "JOIST1003",
        "UseForwardedHeaders() does nothing without options",
        "UseForwardedHeaders() is called without options and ForwardedHeadersOptions is never configured, so no forwarded header is applied: the client IP and scheme stay those of the proxy. Set ForwardedHeaders, for example ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto.",
        DiagnosticSeverity.Warning,
        "ForwardedHeadersOptions.ForwardedHeaders defaults to None.");

    public static readonly DiagnosticDescriptor AuthorizationBeforeAuthentication = Rule(
        "JOIST1004",
        "UseAuthorization() runs before UseAuthentication()",
        "UseAuthorization() is called before UseAuthentication(), so authorization sees an anonymous user and authenticated requests are rejected. Call UseAuthentication() first.",
        DiagnosticSeverity.Warning,
        "Middleware runs in the order it is added.");

    public static readonly DiagnosticDescriptor CorsAfterAuthorization = Rule(
        "JOIST1005",
        "UseCors() runs after UseAuthorization()",
        "UseCors() is called after UseAuthorization(), so CORS preflight requests to protected endpoints are rejected before CORS can answer them. Call UseCors() before UseAuthentication() and UseAuthorization().",
        DiagnosticSeverity.Warning,
        "Preflight requests carry no credentials and must be handled before authorization.");

    public static readonly DiagnosticDescriptor DeveloperExceptionPageUnguarded = Rule(
        "JOIST1006",
        "Developer exception page is used in every environment",
        "UseDeveloperExceptionPage() isn't inside an environment check, so production errors show stack traces and source code to callers. Call it only when app.Environment.IsDevelopment() (ASP.NET Core 6 and later add it in Development automatically).",
        DiagnosticSeverity.Warning,
        "The developer exception page discloses internal details.");

    public static readonly DiagnosticDescriptor MissingServices = Rule(
        "JOIST1007",
        "Middleware is used without its services",
        "{0} needs {1}, which isn't called anywhere in this project, so the app throws when it starts",
        DiagnosticSeverity.Warning,
        "Middleware resolves its services when the pipeline is built and throws if they weren't registered.");

    public static readonly DiagnosticDescriptor MissingMiddleware = Rule(
        "JOIST1008",
        "Endpoint setting has no effect without its middleware",
        "{0} has no effect because {1} isn't called anywhere in this project",
        DiagnosticSeverity.Warning,
        "Endpoint metadata such as rate limiting, CORS, output caching and request timeouts is applied by middleware, and is silently ignored when the middleware isn't in the pipeline.");

    public static readonly DiagnosticDescriptor InsecureCookie = Rule(
        "JOIST1009",
        "Cookie setting weakens security",
        "{0}",
        DiagnosticSeverity.Warning,
        "Cookies should be Secure (sent over HTTPS only) and HttpOnly (hidden from scripts) unless there is a specific reason.");

    public static readonly DiagnosticDescriptor UnlimitedRequestBody = Rule(
        "JOIST1010",
        "Request body size is unlimited",
        "Setting MaxRequestBodySize to null removes the request size limit for the whole server, so any client can send arbitrarily large bodies. Raise the limit instead, or lift it only on the endpoints that need it with [RequestSizeLimit] or [DisableRequestSizeLimit].",
        DiagnosticSeverity.Warning,
        "The default limit (about 28.6 MB) protects the server from memory and disk exhaustion.");

    public static readonly DiagnosticDescriptor AnyProxyTrusted = Rule(
        "JOIST1011",
        "Forwarded headers are accepted from any address",
        "KnownNetworks and KnownProxies are both cleared, so forwarded headers are trusted from every address. If the app can be reached without going through your proxy, clients can fake their IP address and scheme. Add your proxy's address or network instead, if you know it.",
        DiagnosticSeverity.Info,
        "Clearing both lists is common behind cloud load balancers, but is only safe when the app is reachable through the proxy alone.");

    public static readonly DiagnosticDescriptor NoHealthChecks = Rule(
        "JOIST1012",
        "Web app has no health checks",
        "This web app registers no health checks. Orchestrators and load balancers use them to restart unhealthy instances and stop sending them traffic: add services.AddHealthChecks() and app.MapHealthChecks(\"/health\").",
        DiagnosticSeverity.Info,
        "An optional best practice, off by default. Turn it on with dotnet_diagnostic.JOIST1012.severity = suggestion.",
        enabled: false);

    public static readonly DiagnosticDescriptor NoRateLimiting = Rule(
        "JOIST1013",
        "Web app has no rate limiting",
        "This web app has no rate limiter. Without one, a single client can exhaust it, and login or password-reset endpoints can be brute-forced: add services.AddRateLimiter(...) and app.UseRateLimiter().",
        DiagnosticSeverity.Info,
        "An optional best practice, off by default. Turn it on with dotnet_diagnostic.JOIST1013.severity = suggestion.",
        enabled: false);

    public static readonly DiagnosticDescriptor NoExceptionHandler = Rule(
        "JOIST1014",
        "Web app has no exception handler",
        "This web app has no exception handler, so unhandled exceptions in production return an empty 500 response. Add app.UseExceptionHandler() with services.AddProblemDetails() so callers get a ProblemDetails response.",
        DiagnosticSeverity.Info,
        "An optional best practice, off by default. Turn it on with dotnet_diagnostic.JOIST1014.severity = suggestion.",
        enabled: false);
}
