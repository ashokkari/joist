using System.Collections.Concurrent;
using Joist.AspNetCore.Pagination;
using Joist.Pagination;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddJoistProblemDetails(o =>
{
    o.IncludeExceptionDetails = builder.Environment.IsDevelopment();
    o.Map<OrderNotFoundException>(StatusCodes.Status404NotFound, "Order not found");
});
builder.Services.AddJoistIdempotency(o => o.Expiration = TimeSpan.FromHours(1));
builder.Services.AddJoistPagination(o => o.MaxLimit = 50);

var app = builder.Build();

app.UseExceptionHandler();
app.UseJoistIdempotency();

var orders = new ConcurrentDictionary<int, Order>();
var start = DateTime.UtcNow.AddDays(-30);
for (var i = 1; i <= 100; i++)
{
    orders[i] = new Order(i, $"customer-{i % 7}", 10m * i, start.AddHours(i / 3)); // CreatedAt repeats on purpose
}

var nextId = orders.Count;

// GET /orders?limit=10            → first page
// GET /orders?limit=10&cursor=... → next page
app.MapGet("/orders", (CursorPageQuery page, CancellationToken ct) =>
    orders.Values.AsQueryable()
        .ToCursorPageAsync(o => o.CreatedAt, o => o.Id, page, SortDirection.Descending, ct));

app.MapGet("/orders/{id:int}", (int id) =>
    orders.TryGetValue(id, out var order) ? order : throw new OrderNotFoundException(id));

// Send the same Idempotency-Key twice: one order is created, and the retry gets the same 201 response.
app.MapPost("/orders", (CreateOrder request) =>
{
    var id = Interlocked.Increment(ref nextId);
    var order = new Order(id, request.Customer, request.Total, DateTime.UtcNow);
    orders[id] = order;
    return TypedResults.Created($"/orders/{id}", order);
}).WithIdempotency(required: true);

app.Run();

record Order(int Id, string Customer, decimal Total, DateTime CreatedAt);

record CreateOrder(string Customer, decimal Total);

sealed class OrderNotFoundException(int id) : Exception($"Order {id} does not exist.");
