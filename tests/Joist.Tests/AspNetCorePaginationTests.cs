using System.Net;
using Joist.AspNetCore.Pagination;
using Joist.Pagination;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Joist.Tests;

public sealed class AspNetCorePaginationTests
{
    private sealed record Item(int Id);

    private static readonly Item[] Items = Enumerable.Range(1, 30).Select(i => new Item(i)).ToArray();

    private static Task<TestApp> StartAsync(Action<IServiceCollection> services) =>
        TestApp.StartAsync(services, app =>
        {
            app.UseExceptionHandler();
            app.MapGet("/items", (CursorPageQuery page) => Items.AsQueryable().ToCursorPageAsync(i => i.Id, page));
        });

    [Fact]
    public async Task Binds_query_and_pages_through_an_endpoint()
    {
        await using var app = await StartAsync(s => s.AddJoistPagination(o => o.MaxLimit = 25));

        var (response, body) = await ProblemDetailsTests.GetAsync(app, "/items?limit=500");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(25, body.GetProperty("items").GetArrayLength());
        Assert.True(body.GetProperty("hasMore").GetBoolean());

        var next = body.GetProperty("nextCursor").GetString();
        var (_, page2) = await ProblemDetailsTests.GetAsync(app, $"/items?limit=500&cursor={next}");
        Assert.Equal(5, page2.GetProperty("items").GetArrayLength());
        Assert.False(page2.GetProperty("hasMore").GetBoolean());
    }

    [Fact]
    public async Task Invalid_cursor_is_a_400_problem_without_the_problems_package()
    {
        await using var app = await StartAsync(s => s.AddJoistPagination());

        var (response, body) = await ProblemDetailsTests.GetAsync(app, "/items?cursor=not-a-cursor");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("Invalid cursor", body.GetProperty("title").GetString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Invalid_cursor_is_a_400_whatever_the_registration_order(bool paginationFirst)
    {
        await using var app = await StartAsync(s =>
        {
            if (paginationFirst)
            {
                s.AddJoistPagination().AddJoistProblemDetails();
            }
            else
            {
                s.AddJoistProblemDetails().AddJoistPagination();
            }
        });

        var (response, body) = await ProblemDetailsTests.GetAsync(app, "/items?cursor=not-a-cursor");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("GET /items", body.GetProperty("instance").GetString());
    }
}
