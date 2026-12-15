# Keel.AspNetCore.Problems

Map exceptions to RFC 9457 ProblemDetails responses in ASP.NET Core, one line per exception type.

```bash
dotnet add package Keel.AspNetCore.Problems
```

```csharp
builder.Services.AddKeelProblemDetails(o =>
{
    o.Map<OrderNotFoundException>(404, "Order not found");     // detail = exception message
    o.Map<DomainException>(422);                               // covers subclasses too
    o.Map<RateLimitedException>((ex, ctx) => new ProblemDetails
    {
        Status = 429,
        Title = "Slow down",
        Extensions = { ["retryAfterSeconds"] = ex.RetryAfter.TotalSeconds },
    });
    o.IncludeExceptionDetails = builder.Environment.IsDevelopment();
});

app.UseExceptionHandler();
```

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

- The most specific mapping wins: a `DomainException` mapping covers its subclasses unless they have their own.
- Unmapped exceptions get ASP.NET Core's generic `500` problem with no message or stack trace (unless `IncludeExceptionDetails`). They also pass through any other `IExceptionHandler` you register, in any order.
- Every problem gets `instance` and `traceId` (including on .NET 8, where ASP.NET Core leaves `traceId` out).
- Default mapping: `BadHttpRequestException` → its own status code. Framework types such as `KeyNotFoundException` aren't mapped by default, because bugs throw them too.
- Only map exceptions whose messages are safe for clients to see.

Part of [Keel](https://github.com/ashokkari/keel). MIT license.
