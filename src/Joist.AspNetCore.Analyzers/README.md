# Joist.AspNetCore.Analyzers

Build-time checks for ASP.NET Core apps. They catch configuration mistakes that only show up in production: middleware that throws at startup because its services are missing, settings that silently do nothing, unsafe CORS and cookies, middleware in the wrong order, and stack traces shown to users.

The rules are quiet by design. Each one reports a mistake, not a style preference, and the optional best-practice rules are off until you turn them on.

```bash
dotnet add package Joist.AspNetCore.Analyzers
```

It is a development dependency: it runs in the compiler and the IDE, and adds nothing to your app's output. It needs the .NET 8 SDK or later, and checks apps on any ASP.NET Core version.

## Example

Each of these lines compiles, passes code review easily and fails only in production: the CORS policy throws at startup, authentication runs after authorization, the rate limit and health checks are never wired up, and stack traces are shown to every caller. With the package installed, the build points at each one:

![Terminal: dotnet build reports error JOIST1001 for AllowAnyOrigin with AllowCredentials and warnings JOIST1003 to JOIST1009 for middleware order, missing services, an insecure cookie and the developer exception page](https://raw.githubusercontent.com/ashokkari/joist/main/docs/images/analyzers.png)

Real `dotnet build` output for a small `Program.cs` with eight mistakes. The same diagnostics appear in Visual Studio, Rider and VS Code as you type.

## Rules

| Rule | Default | Finds |
|---|---|---|
| [JOIST1001](#joist1001) | Error | A CORS policy with `AllowAnyOrigin()` and `AllowCredentials()`, which throws when the policy is built |
| [JOIST1002](#joist1002) | Warning | `SetIsOriginAllowed(_ => true)` with credentials: every website can call the API with the user's cookies |
| [JOIST1003](#joist1003) | Warning | `UseForwardedHeaders()` without `ForwardedHeadersOptions`, which applies no headers at all |
| [JOIST1004](#joist1004) | Warning | `UseAuthorization()` before `UseAuthentication()` |
| [JOIST1005](#joist1005) | Warning | `UseCors()` after `UseAuthorization()`, which rejects preflight requests |
| [JOIST1006](#joist1006) | Warning | `UseDeveloperExceptionPage()` outside an environment check |
| [JOIST1007](#joist1007) | Warning | Middleware without its services: `UseRateLimiter`, `UseOutputCache`, `UseSession`, `UseResponseCompression`, `UseResponseCaching`, `UseRequestTimeouts`, `UseCors`, `MapHealthChecks`, or `UseExceptionHandler()` without ProblemDetails |
| [JOIST1008](#joist1008) | Warning | Endpoint settings without their middleware: `RequireRateLimiting` or `[EnableRateLimiting]` without `UseRateLimiter`, `RequireCors` or `[EnableCors]` without `UseCors`, `CacheOutput` or `[OutputCache]` without `UseOutputCache`, `WithRequestTimeout` or `[RequestTimeout]` without `UseRequestTimeouts` |
| [JOIST1009](#joist1009) | Warning | Cookies with `HttpOnly = false`, `Secure = false` or `CookieSecurePolicy.None` |
| [JOIST1010](#joist1010) | Warning | `MaxRequestBodySize = null` for the whole server |
| [JOIST1011](#joist1011) | Info | Both `KnownNetworks` and `KnownProxies` cleared: forwarded headers are trusted from any address |
| [JOIST1012](#joist1012) | Off | The app has no health checks |
| [JOIST1013](#joist1013) | Off | The app has no rate limiter |
| [JOIST1014](#joist1014) | Off | The app has no exception handler |

### JOIST1001

```csharp
// Throws InvalidOperationException when the policy is built
policy.AllowAnyOrigin().AllowCredentials();

// List the origins instead
policy.WithOrigins("https://app.example.com").AllowCredentials();
```

### JOIST1002

`SetIsOriginAllowed(_ => true)` together with `AllowCredentials()` echoes any `Origin` back, so any website can make authenticated requests on behalf of a signed-in user. Check the origin against a list.

### JOIST1003

`ForwardedHeadersOptions.ForwardedHeaders` defaults to `None`, so a bare `UseForwardedHeaders()` changes nothing: `RemoteIpAddress` and `Scheme` stay those of the proxy, and HTTPS redirection can loop.

```csharp
using Microsoft.AspNetCore.HttpOverrides;

builder.Services.Configure<ForwardedHeadersOptions>(o =>
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto);
```

### JOIST1004

### JOIST1005

Middleware runs in the order it is added. The usual order is `UseCors()`, `UseAuthentication()`, `UseAuthorization()`, then the middleware that needs the user, such as rate limiting by user.

### JOIST1006

The developer exception page shows stack traces and source code. Since ASP.NET Core 6, `WebApplication` adds it in Development automatically; otherwise put it inside `if (app.Environment.IsDevelopment())`.

### JOIST1007

These calls resolve their services when the pipeline is built, so a missing `services.AddX()` throws when the app starts, often only in the environment where that code path runs. `UseExceptionHandler()` without arguments needs `AddProblemDetails()`, an `IExceptionHandler`, or an exception handling path.

### JOIST1008

Rate limiting, CORS, output caching and request timeouts set on endpoints are applied by middleware. Without the middleware, the setting is silently ignored: the login endpoint you thought was rate limited isn't.

### JOIST1009

`HttpOnly` keeps scripts from reading a cookie, so an XSS flaw can't steal the session. `Secure` keeps it off plain HTTP. The rule reports code that turns either protection off; for authentication cookies, prefer `CookieSecurePolicy.Always`.

### JOIST1010

The default limit (about 28.6 MB) protects the server from memory and disk exhaustion. Lift it only where needed, with `[RequestSizeLimit]` or `[DisableRequestSizeLimit]` on the endpoints that upload large files.

### JOIST1011

Clearing both lists is the usual setup behind cloud load balancers, whose addresses change. It is only safe when the app can't be reached except through the proxy, so the rule is informational.

### JOIST1012

### JOIST1013

### JOIST1014

Optional best practices for web apps. Turn them on in `.editorconfig`:

```ini
[*.cs]
dotnet_diagnostic.JOIST1012.severity = suggestion
dotnet_diagnostic.JOIST1013.severity = suggestion
dotnet_diagnostic.JOIST1014.severity = suggestion
```

## Configuring

Change any rule's severity, or turn it off, in `.editorconfig`:

```ini
[*.cs]
dotnet_diagnostic.JOIST1011.severity = none
dotnet_diagnostic.JOIST1008.severity = error
```

Or for one place in the code:

```csharp
#pragma warning disable JOIST1009 // the client script reads this cookie
```

## How it avoids false alarms

- Rules about missing services and middleware look at the whole project. If setup happens in another project of the solution (for example Aspire's `AddServiceDefaults()`), the analyzer can't see inside it, so those rules stay quiet rather than guess.
- Ordering rules compare calls within one method.
- Projects that don't reference ASP.NET Core are skipped.
