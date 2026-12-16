using System.Globalization;
using Joist.Pagination;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Joist.AspNetCore.Pagination;

/// <summary>
/// A <see cref="CursorPageRequest"/> read from the query string. Use it as a Minimal API
/// parameter and pass it straight to <c>ToCursorPageAsync</c>:
/// <c>app.MapGet("/orders", (CursorPageQuery page, AppDb db) =&gt; db.Orders.ToCursorPageAsync(o =&gt; o.Id, page))</c>.
/// </summary>
/// <param name="Cursor">The <c>cursor</c> query value, or null.</param>
/// <param name="Limit">The <c>limit</c> query value, clamped to <see cref="PaginationOptions.MaxLimit"/>.</param>
public sealed record CursorPageQuery(string? Cursor, int Limit)
{
    /// <summary>Minimal API binding from the query string.</summary>
    public static ValueTask<CursorPageQuery?> BindAsync(HttpContext context)
    {
        var opts = context.RequestServices?.GetService<IOptions<PaginationOptions>>()?.Value ?? new PaginationOptions();
        var query = context.Request.Query;

        int? limit = int.TryParse(query[opts.LimitParameterName].ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
        var request = CursorPageRequest.Create(query[opts.CursorParameterName].ToString(), limit, opts.DefaultLimit, opts.MaxLimit);

        return ValueTask.FromResult<CursorPageQuery?>(new CursorPageQuery(request.Cursor, request.Limit));
    }

    /// <summary>Converts to the request type used by <c>ToCursorPageAsync</c>.</summary>
    public static implicit operator CursorPageRequest(CursorPageQuery query) => new(query.Cursor, query.Limit);
}
