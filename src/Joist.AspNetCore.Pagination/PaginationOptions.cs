namespace Joist.AspNetCore.Pagination;

/// <summary>Limits and query-string names for <see cref="CursorPageQuery"/>.</summary>
public sealed class PaginationOptions
{
    /// <summary>Page size when the client sends none. Default 20.</summary>
    public int DefaultLimit { get; set; } = 20;

    /// <summary>Largest page size a client may ask for; larger values are lowered to this. Default 100.</summary>
    public int MaxLimit { get; set; } = 100;

    /// <summary>Query-string name of the cursor. Default <c>cursor</c>.</summary>
    public string CursorParameterName { get; set; } = "cursor";

    /// <summary>Query-string name of the page size. Default <c>limit</c>.</summary>
    public string LimitParameterName { get; set; } = "limit";
}
