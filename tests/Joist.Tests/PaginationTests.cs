using Joist.AspNetCore.Pagination;
using Joist.Pagination;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Joist.Tests;

public sealed class PaginationTests
{
    public enum Priority
    {
        Low = 1,
        Normal = 2,
        High = 3,
    }

    public sealed class Event
    {
        public int Id { get; set; }

        public string Name { get; set; } = "";

        public DateTime OccurredAt { get; set; }

        public Priority Priority { get; set; }
    }

    private sealed class EventsDb(DbContextOptions<EventsDb> options) : DbContext(options)
    {
        public DbSet<Event> Events => Set<Event>();
    }

    // 25 events; OccurredAt repeats every 3 rows so a tie-breaker is needed.
    private static List<Event> Seed() => Enumerable.Range(1, 25)
        .Select(i => new Event
        {
            Id = i,
            Name = $"event-{i:D2}",
            OccurredAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddHours(i / 3),
            Priority = (Priority)(i % 3 + 1),
        })
        .ToList();

    private static async Task<List<T>> WalkAsync<T>(Func<CursorPageRequest, Task<CursorPage<T>>> fetch, int limit, List<int>? pageSizes = null)
    {
        var all = new List<T>();
        string? cursor = null;
        for (var guard = 0; guard < 100; guard++)
        {
            var page = await fetch(new CursorPageRequest(cursor, limit));
            all.AddRange(page.Items);
            pageSizes?.Add(page.Items.Count);
            Assert.Equal(page.HasMore, page.NextCursor is not null);
            if (!page.HasMore)
            {
                return all;
            }

            cursor = page.NextCursor;
        }

        throw new InvalidOperationException("Pagination did not terminate.");
    }

    [Fact]
    public async Task Walks_every_item_once_in_order()
    {
        var data = Seed().AsQueryable();
        var sizes = new List<int>();

        var all = await WalkAsync(r => data.ToCursorPageAsync(e => e.Id, r), 10, sizes);

        Assert.Equal(Enumerable.Range(1, 25), all.Select(e => e.Id));
        Assert.Equal(new[] { 10, 10, 5 }, sizes);
    }

    [Fact]
    public async Task Descending_order()
    {
        var data = Seed().AsQueryable();

        var all = await WalkAsync(r => data.ToCursorPageAsync(e => e.Id, r, SortDirection.Descending), 7);

        Assert.Equal(Enumerable.Range(1, 25).Reverse(), all.Select(e => e.Id));
    }

    [Fact]
    public async Task String_key()
    {
        var data = Seed().AsQueryable();

        var all = await WalkAsync(r => data.ToCursorPageAsync(e => e.Name, r), 4);

        Assert.Equal(Seed().Select(e => e.Name).Order(), all.Select(e => e.Name));
    }

    [Theory]
    [InlineData(SortDirection.Ascending)]
    [InlineData(SortDirection.Descending)]
    public async Task Tie_breaker_handles_duplicate_sort_values(SortDirection direction)
    {
        var data = Seed().AsQueryable();

        var all = await WalkAsync(r => data.ToCursorPageAsync(e => e.OccurredAt, e => e.Id, r, direction), 4);

        var expected = direction == SortDirection.Ascending
            ? Seed().OrderBy(e => e.OccurredAt).ThenBy(e => e.Id)
            : Seed().OrderByDescending(e => e.OccurredAt).ThenByDescending(e => e.Id);
        Assert.Equal(expected.Select(e => e.Id), all.Select(e => e.Id));
    }

    [Fact]
    public async Task Enum_key_with_tie_breaker()
    {
        var data = Seed().AsQueryable();

        var all = await WalkAsync(r => data.ToCursorPageAsync(e => e.Priority, e => e.Id, r), 5);

        Assert.Equal(Seed().OrderBy(e => e.Priority).ThenBy(e => e.Id).Select(e => e.Id), all.Select(e => e.Id));
    }

    [Fact]
    public async Task Empty_source_returns_an_empty_last_page()
    {
        var page = await Array.Empty<Event>().AsQueryable().ToCursorPageAsync(e => e.Id, new CursorPageRequest(null, 10));

        Assert.Empty(page.Items);
        Assert.False(page.HasMore);
        Assert.Null(page.NextCursor);
    }

    [Theory]
    [InlineData("not-a-cursor")]
    [InlineData("!!!")]
    [InlineData("WyJhYmMiXQ")] // ["abc"]: valid cursor, but not an int
    public async Task Bad_cursor_throws_InvalidCursorException(string cursor)
    {
        var data = Seed().AsQueryable();

        await Assert.ThrowsAsync<InvalidCursorException>(() => data.ToCursorPageAsync(e => e.Id, new CursorPageRequest(cursor, 10)));
    }

    [Fact]
    public async Task Cursor_from_a_single_key_query_is_rejected_by_a_two_key_query()
    {
        var data = Seed().AsQueryable();
        var first = await data.ToCursorPageAsync(e => e.Id, new CursorPageRequest(null, 5));

        await Assert.ThrowsAsync<InvalidCursorException>(() =>
            data.ToCursorPageAsync(e => e.OccurredAt, e => e.Id, new CursorPageRequest(first.NextCursor, 5)));
    }

    [Fact]
    public async Task Map_projects_items_and_keeps_the_cursor()
    {
        var page = await Seed().AsQueryable().ToCursorPageAsync(e => e.Id, new CursorPageRequest(null, 3));

        var mapped = page.Map(e => e.Name);

        Assert.Equal(new[] { "event-01", "event-02", "event-03" }, mapped.Items);
        Assert.Equal(page.NextCursor, mapped.NextCursor);
    }

    [Theory]
    [InlineData("", null, 20)]
    [InlineData("?limit=5&cursor=abc", "abc", 5)]
    [InlineData("?limit=5000", null, 100)]
    [InlineData("?limit=0", null, 1)]
    [InlineData("?limit=-3", null, 20)]
    [InlineData("?limit=lots", null, 20)]
    public async Task Binds_from_the_query_string(string query, string? cursor, int limit)
    {
        var context = new DefaultHttpContext { RequestServices = new ServiceCollection().BuildServiceProvider() };
        context.Request.QueryString = new QueryString(query);

        var request = await CursorPageQuery.BindAsync(context);

        Assert.Equal(new CursorPageQuery(cursor, limit), request);
    }

    [Fact]
    public async Task Binding_uses_configured_options()
    {
        var services = new ServiceCollection().AddJoistPagination(o =>
        {
            o.DefaultLimit = 7;
            o.MaxLimit = 10;
            o.LimitParameterName = "size";
        });
        var context = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };

        context.Request.QueryString = new QueryString("?size=50");
        Assert.Equal(10, (await CursorPageQuery.BindAsync(context))!.Limit);

        context.Request.QueryString = QueryString.Empty;
        Assert.Equal(7, (await CursorPageQuery.BindAsync(context))!.Limit);
    }

    // ---- EF Core: checks SQL translation and the async execution path ----

    private static async Task<(SqliteConnection Connection, EventsDb Db)> CreateDbAsync()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var db = new EventsDb(new DbContextOptionsBuilder<EventsDb>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        db.Events.AddRange(Seed());
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return (connection, db);
    }

    [Fact]
    public async Task EfCore_int_key()
    {
        var (connection, db) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;

        var all = await WalkAsync(r => db.Events.AsNoTracking().ToCursorPageAsync(e => e.Id, r), 10);

        Assert.Equal(Enumerable.Range(1, 25), all.Select(e => e.Id));
    }

    [Fact]
    public async Task EfCore_string_key()
    {
        var (connection, db) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;

        var all = await WalkAsync(r => db.Events.AsNoTracking().ToCursorPageAsync(e => e.Name, r, SortDirection.Descending), 6);

        Assert.Equal(Seed().Select(e => e.Name).OrderDescending(StringComparer.Ordinal), all.Select(e => e.Name));
    }

    [Fact]
    public async Task EfCore_date_with_tie_breaker_and_filter()
    {
        var (connection, db) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;

        var all = await WalkAsync(
            r => db.Events.AsNoTracking()
                .Where(e => e.Priority != Priority.Low)
                .ToCursorPageAsync(e => e.OccurredAt, e => e.Id, r, SortDirection.Descending),
            4);

        var expected = Seed()
            .Where(e => e.Priority != Priority.Low)
            .OrderByDescending(e => e.OccurredAt)
            .ThenByDescending(e => e.Id)
            .Select(e => e.Id);
        Assert.Equal(expected, all.Select(e => e.Id));
    }

    [Fact]
    public async Task EfCore_enum_key()
    {
        var (connection, db) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;

        var all = await WalkAsync(r => db.Events.AsNoTracking().ToCursorPageAsync(e => e.Priority, e => e.Id, r), 5);

        Assert.Equal(Seed().OrderBy(e => e.Priority).ThenBy(e => e.Id).Select(e => e.Id), all.Select(e => e.Id));
    }
}
