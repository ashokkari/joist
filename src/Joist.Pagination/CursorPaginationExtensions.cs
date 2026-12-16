using System.Linq.Expressions;
using System.Reflection;

namespace Joist.Pagination;

/// <summary>
/// Keyset (cursor) pagination for <see cref="IQueryable{T}"/>. Unlike Skip/Take it stays fast on
/// deep pages and never skips or repeats rows when data changes between requests. Works with
/// EF Core (queries run asynchronously) and with in-memory collections.
/// </summary>
public static class CursorPaginationExtensions
{
    private static readonly MethodInfo StringCompare =
        typeof(string).GetMethod(nameof(string.Compare), [typeof(string), typeof(string)])!;

    /// <summary>
    /// Returns one page ordered by <paramref name="key"/>. The key must be unique (for example Id).
    /// To sort by a non-unique column such as a date, use the overload with a tie-breaker.
    /// </summary>
    public static async Task<CursorPage<T>> ToCursorPageAsync<T, TKey>(
        this IQueryable<T> source,
        Expression<Func<T, TKey>> key,
        CursorPageRequest request,
        SortDirection direction = SortDirection.Ascending,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(request);

        var query = source;
        if (request.Cursor is not null)
        {
            var parts = CursorCodec.Decode(request.Cursor, 1);
            var after = Comes(key.Body, Value(CursorCodec.Parse<TKey>(parts[0])), direction);
            query = query.Where(Expression.Lambda<Func<T, bool>>(after, key.Parameters));
        }

        var ordered = direction == SortDirection.Ascending ? query.OrderBy(key) : query.OrderByDescending(key);
        var getKey = key.Compile(preferInterpretation: true);

        return await PageAsync(ordered, request.Limit, last => CursorCodec.Encode(CursorCodec.Format(getKey(last))), cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Returns one page ordered by <paramref name="key"/>, then by <paramref name="tieBreaker"/>.
    /// The pair must be unique: typically a sort column plus Id, such as <c>o =&gt; o.CreatedAt, o =&gt; o.Id</c>.
    /// </summary>
    public static async Task<CursorPage<T>> ToCursorPageAsync<T, TKey, TTieBreaker>(
        this IQueryable<T> source,
        Expression<Func<T, TKey>> key,
        Expression<Func<T, TTieBreaker>> tieBreaker,
        CursorPageRequest request,
        SortDirection direction = SortDirection.Ascending,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(tieBreaker);
        ArgumentNullException.ThrowIfNull(request);

        var query = source;
        if (request.Cursor is not null)
        {
            var parts = CursorCodec.Decode(request.Cursor, 2);
            var keyValue = Value(CursorCodec.Parse<TKey>(parts[0]));
            var tieValue = Value(CursorCodec.Parse<TTieBreaker>(parts[1]));

            // Use the key's parameter in both selectors so they form one lambda.
            var parameter = key.Parameters[0];
            var tieBody = new ParameterReplacer(tieBreaker.Parameters[0], parameter).Visit(tieBreaker.Body);

            // (key after c1) OR (key == c1 AND tie after c2)
            var after = Expression.OrElse(
                Comes(key.Body, keyValue, direction),
                Expression.AndAlso(Expression.Equal(key.Body, keyValue), Comes(tieBody, tieValue, direction)));

            query = query.Where(Expression.Lambda<Func<T, bool>>(after, parameter));
        }

        var ordered = direction == SortDirection.Ascending
            ? query.OrderBy(key).ThenBy(tieBreaker)
            : query.OrderByDescending(key).ThenByDescending(tieBreaker);

        var getKey = key.Compile(preferInterpretation: true);
        var getTie = tieBreaker.Compile(preferInterpretation: true);

        return await PageAsync(
                ordered,
                request.Limit,
                last => CursorCodec.Encode(CursorCodec.Format(getKey(last)), CursorCodec.Format(getTie(last))),
                cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<CursorPage<T>> PageAsync<T>(IQueryable<T> ordered, int limit, Func<T, string> cursorOf, CancellationToken ct)
    {
        if (limit < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), limit, "Limit must be at least 1.");
        }

        // Fetch one extra row to learn whether another page exists, without a COUNT query.
        var items = await ToListAsync(ordered.Take(limit + 1), ct).ConfigureAwait(false);
        var hasMore = items.Count > limit;
        if (hasMore)
        {
            items.RemoveAt(items.Count - 1);
        }

        return new CursorPage<T>(items, hasMore ? cursorOf(items[^1]) : null, hasMore);
    }

    // EF Core queries implement IAsyncEnumerable<T>; this avoids a dependency on EF Core.
    private static async Task<List<T>> ToListAsync<T>(IQueryable<T> query, CancellationToken ct)
    {
        if (query is IAsyncEnumerable<T> asyncQuery)
        {
            var list = new List<T>();
            await foreach (var item in asyncQuery.WithCancellation(ct).ConfigureAwait(false))
            {
                list.Add(item);
            }

            return list;
        }

        return query.ToList();
    }

    /// <summary>Builds "<paramref name="left"/> comes after <paramref name="right"/>" for the sort direction.</summary>
    private static Expression Comes(Expression left, Expression right, SortDirection direction)
    {
        var ascending = direction == SortDirection.Ascending;

        if (left.Type == typeof(string))
        {
            // string has no > operator; EF Core translates string.Compare(a, b) > 0 to a > b.
            var compare = Expression.Call(StringCompare, left, right);
            var zero = Expression.Constant(0);
            return ascending ? Expression.GreaterThan(compare, zero) : Expression.LessThan(compare, zero);
        }

        if (left.Type.IsEnum)
        {
            // Enums have no > operator in expression trees: compare the underlying integers.
            var underlying = Enum.GetUnderlyingType(left.Type);
            left = Expression.Convert(left, underlying);
            right = Expression.Convert(right, underlying);
        }

        try
        {
            return ascending ? Expression.GreaterThan(left, right) : Expression.LessThan(left, right);
        }
        catch (InvalidOperationException)
        {
            // No comparison operator (some custom types): fall back to CompareTo.
            var compareTo = left.Type.GetMethod(nameof(IComparable.CompareTo), [left.Type])
                ?? throw new NotSupportedException($"Type {left.Type} cannot be used as a cursor key: it has no comparison operator or CompareTo method.");
            var compare = Expression.Call(left, compareTo, right);
            var zero = Expression.Constant(0);
            return ascending ? Expression.GreaterThan(compare, zero) : Expression.LessThan(compare, zero);
        }
    }

    // Wrapping the value in an object makes EF Core send it as a SQL parameter, so the query plan is cached.
    private static Expression Value<TValue>(TValue value) =>
        Expression.Property(Expression.Constant(new Holder<TValue>(value)), nameof(Holder<TValue>.Value));

    private sealed class Holder<TValue>(TValue value)
    {
        public TValue Value { get; } = value;
    }

    private sealed class ParameterReplacer(ParameterExpression from, ParameterExpression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : node;
    }
}
