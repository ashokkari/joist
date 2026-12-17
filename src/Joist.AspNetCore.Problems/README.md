# Joist.AspNetCore.Problems

Map exceptions to RFC 9457 ProblemDetails responses in ASP.NET Core, with one line per exception type.

Targets .NET 8, 9, 10 and 11.

```bash
dotnet add package Joist.AspNetCore.Problems
```

## Example

An endpoint throws `OrderNotFoundException`. Without a mapping, the client gets a bare `500`, or a stack trace if the developer exception page leaks into production. With one line of configuration it gets a `404` in the standard ProblemDetails format, and an unexpected exception gets a `500` that reveals nothing internal:

![Terminal: GET /orders/42 returns 404 application/problem+json titled Order not found; GET /reports/export, which throws an exception containing a connection string, returns a plain 500 with only a traceId](https://raw.githubusercontent.com/ashokkari/joist/main/docs/images/problems.png)

Real output from a sample app. The `/reports/export` handler throws an exception whose message contains a connection string and password; none of it reaches the client. The response carries a `traceId`, so support can find the request in your logs and traces from what a user reports.

## Usage

```csharp
using Microsoft.AspNetCore.Mvc;

builder.Services.AddJoistProblemDetails(o =>
{
    o.Map<OrderNotFoundException>(404, "Order not found");   // detail = exception message
    o.Map<DomainException>(422);                             // also covers its subclasses
    o.Map<RateLimitedException>((ex, httpContext) => new ProblemDetails
    {
        Status = 429,
        Title = "Slow down",
        Extensions = { ["retryAfterSeconds"] = ex.RetryAfter.TotalSeconds },
    });
    o.IncludeExceptionDetails = builder.Environment.IsDevelopment();
});

var app = builder.Build();
app.UseExceptionHandler();   // required: this is what calls the mappings
```

Throwing `new OrderNotFoundException(42)` from an endpoint returns:

```json
{
  "type": "https://tools.ietf.org/html/rfc9110#section-15.5.5",
  "title": "Order not found",
  "status": 404,
  "detail": "Order 42 does not exist.",
  "instance": "GET /orders/42",
  "traceId": "00-a5c070be321d257fd2da39c613bd848d-b3bc834e3f03bbf9-00"
}
```

## How it behaves

- `Map<T>(status, title)` sets `detail` to the exception's message, so only map exceptions whose messages are safe for clients to see. If you leave out `title`, the standard reason phrase is used ("Unprocessable Entity").
- A mapping covers the exception type and its subclasses. The most specific mapping wins.
- Unmapped exceptions are passed on to any other `IExceptionHandler`, then to ASP.NET Core's generic `500` problem, which contains no message or stack trace. Joist works alongside other handlers in any registration order.
- Every ProblemDetails response gets `instance` ("METHOD /path") and `traceId`. ASP.NET Core leaves `traceId` out on .NET 8; Joist adds it.
- With `IncludeExceptionDetails`, problems also get `exceptionType`, `exceptionMessage` and `stackTrace`. Use it only in Development.
- If the client disconnects and the request is cancelled, the response is a bodiless `499` instead of an error.
- Default mapping: `BadHttpRequestException` becomes its own status code. Framework types such as `KeyNotFoundException` aren't mapped by default, because bugs throw them too. `Clear()` removes all mappings, including the default.

Part of [Joist](https://github.com/ashokkari/joist). MIT license. Questions and bug reports: [GitHub issues](https://github.com/ashokkari/joist/issues).
