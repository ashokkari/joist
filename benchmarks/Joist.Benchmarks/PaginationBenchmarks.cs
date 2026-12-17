using BenchmarkDotNet.Attributes;
using Joist.Pagination;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Joist.Benchmarks;

public sealed class Order
{
    public long Id { get; set; }
    public DateTime CreatedAt { get; set; }
    public string Customer { get; set; } = "";
    public decimal Total { get; set; }
}

public sealed class ShopDb(DbContextOptions<ShopDb> options) : DbContext(options)
{
    public DbSet<Order> Orders => Set<Order>();

    protected override void OnModelCreating(ModelBuilder model) =>
        model.Entity<Order>().HasIndex(o => new { o.CreatedAt, o.Id });
}

/// <summary>
/// Fetches one page of 20 orders, newest first, at increasing depths in a 200,000-row SQLite
/// table indexed on (CreatedAt, Id): OFFSET pagination with Skip/Take against keyset pagination
/// with Joist.Pagination. Both queries return the same rows.
/// </summary>
[MemoryDiagnoser]
public class PaginationBenchmarks
{
    private const int Rows = 200_000;
    private const int PageSize = 20;

    private string _path = "";
    private DbContextOptions<ShopDb> _options = null!;
    private string? _cursor;

    /// <summary>How many pages the client has already read.</summary>
    [Params(0, 100, 1_000, 9_000)]
    public int PagesIn { get; set; }

    [GlobalSetup]
    public async Task Setup()
    {
        _path = Path.Combine(Path.GetTempPath(), $"joist-bench-{Guid.NewGuid():N}.db");
        _options = new DbContextOptionsBuilder<ShopDb>().UseSqlite($"Data Source={_path}").Options;

        await using (var db = new ShopDb(_options))
        {
            await db.Database.EnsureCreatedAsync();
            await Seed(db);
        }

        // The cursor a client would hold after reading PagesIn pages.
        if (PagesIn > 0)
        {
            await using var db = new ShopDb(_options);
            var skipped = await db.Orders.AsNoTracking().ToCursorPageAsync(
                o => o.CreatedAt, o => o.Id, new CursorPageRequest(null, PagesIn * PageSize), SortDirection.Descending);
            _cursor = skipped.NextCursor;
        }
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        SqliteConnection.ClearAllPools();
        File.Delete(_path);
    }

    [Benchmark(Baseline = true, Description = "Skip/Take (OFFSET)")]
    public async Task<List<Order>> Offset()
    {
        await using var db = new ShopDb(_options);
        return await db.Orders.AsNoTracking()
            .OrderByDescending(o => o.CreatedAt).ThenByDescending(o => o.Id)
            .Skip(PagesIn * PageSize).Take(PageSize)
            .ToListAsync();
    }

    [Benchmark(Description = "Joist keyset")]
    public async Task<CursorPage<Order>> Keyset()
    {
        await using var db = new ShopDb(_options);
        return await db.Orders.AsNoTracking().ToCursorPageAsync(
            o => o.CreatedAt, o => o.Id, new CursorPageRequest(_cursor, PageSize), SortDirection.Descending);
    }

    private static async Task Seed(ShopDb db)
    {
        var connection = (SqliteConnection)db.Database.GetDbConnection();
        await connection.OpenAsync();
        await using var transaction = connection.BeginTransaction();
        await using var insert = connection.CreateCommand();
        insert.CommandText = "INSERT INTO Orders (CreatedAt, Customer, Total) VALUES ($at, $customer, $total)";
        var at = insert.Parameters.Add("$at", SqliteType.Text);
        var customer = insert.Parameters.Add("$customer", SqliteType.Text);
        var total = insert.Parameters.Add("$total", SqliteType.Text);

        var random = new Random(42);
        var start = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        for (var i = 0; i < Rows; i++)
        {
            // About two orders a minute, some in the same second, so the Id tie-breaker matters.
            at.Value = start.AddSeconds(i * 30 + random.Next(0, 30)).ToString("yyyy-MM-dd HH:mm:ss");
            customer.Value = $"customer-{random.Next(5_000)}";
            total.Value = (random.Next(500, 50_000) / 100m).ToString(System.Globalization.CultureInfo.InvariantCulture);
            await insert.ExecuteNonQueryAsync();
        }

        await transaction.CommitAsync();
    }
}
