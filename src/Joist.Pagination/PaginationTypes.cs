namespace Joist.Pagination;

/// <summary>The page a caller asked for.</summary>
/// <param name="Cursor">Opaque cursor from a previous page's <see cref="CursorPage{T}.NextCursor"/>, or null for the first page.</param>
/// <param name="Limit">Page size; must be at least 1.</param>
public sealed record CursorPageRequest(string? Cursor, int Limit)
{
    /// <summary>Creates a request, clamping <paramref name="limit"/> to 1..<paramref name="maxLimit"/> and using <paramref name="defaultLimit"/> when it is null.</summary>
    public static CursorPageRequest Create(string? cursor, int? limit, int defaultLimit = 20, int maxLimit = 100) =>
        new(string.IsNullOrEmpty(cursor) ? null : cursor, Math.Clamp(limit ?? defaultLimit, 1, Math.Max(1, maxLimit)));
}

/// <summary>One page of results.</summary>
/// <param name="Items">The items on this page.</param>
/// <param name="NextCursor">Pass as the cursor to get the next page; null on the last page.</param>
/// <param name="HasMore">Whether another page exists.</param>
public sealed record CursorPage<T>(IReadOnlyList<T> Items, string? NextCursor, bool HasMore)
{
    /// <summary>Projects the items (for example entities to DTOs) and keeps the cursor.</summary>
    public CursorPage<TResult> Map<TResult>(Func<T, TResult> selector) =>
        new(Items.Select(selector).ToList(), NextCursor, HasMore);
}

/// <summary>Sort direction of a cursor-paginated query.</summary>
public enum SortDirection
{
    /// <summary>Smallest key first.</summary>
    Ascending,

    /// <summary>Largest key first.</summary>
    Descending,
}

/// <summary>
/// The cursor is malformed or was made for a different query. It comes from the client, so
/// report it as a 400 (Joist.AspNetCore.Pagination does this for you).
/// </summary>
public sealed class InvalidCursorException(string message, Exception? innerException = null)
    : ArgumentException(message, innerException);
