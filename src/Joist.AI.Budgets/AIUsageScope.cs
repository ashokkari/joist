namespace Joist.AI.Budgets;

/// <summary>
/// Says who model calls are made for (tenant, user, feature) and adds up their tokens and cost.
/// Start one per unit of work, such as an HTTP request or a background job, with <see cref="Begin(string?, string?, string?)"/>.
/// </summary>
/// <remarks>
/// The scope flows through <c>await</c> like other ambient context. Scopes can be nested: an inner scope
/// inherits the tenant, user and feature it doesn't set, and its totals are added to the outer scope too.
/// Call limits (<see cref="AIBudgetOptions.MaxCallsPerScope"/> and <see cref="AIBudgetOptions.MaxIdenticalCallsPerScope"/>)
/// apply to the innermost scope. Calls made with no scope are still priced and count toward the total budget.
/// </remarks>
public sealed class AIUsageScope : IDisposable
{
    private static readonly AsyncLocal<AIUsageScope?> s_current = new();

    private readonly object _gate = new();
    private readonly Dictionary<string, int> _fingerprints = new(StringComparer.Ordinal);
    private readonly AIUsageScope? _parent;
    private bool _disposed;
    private int _calls;
    private long _inputTokens;
    private long _outputTokens;
    private decimal _cost;
    private bool _hasEstimates;
    private int _pending;

    private static readonly IReadOnlyDictionary<string, string> s_noAttributes = new Dictionary<string, string>();

    private AIUsageScope(AIUsageScope? parent, string? tenant, string? user, string? feature, IReadOnlyDictionary<string, string>? attributes)
    {
        _parent = parent;
        Tenant = Normalize(tenant) ?? parent?.Tenant;
        User = Normalize(user) ?? parent?.User;
        Feature = Normalize(feature) ?? parent?.Feature;

        var inherited = parent?.Attributes ?? s_noAttributes;
        if (attributes is null || attributes.Count == 0)
        {
            Attributes = inherited;
        }
        else
        {
            var merged = new Dictionary<string, string>(inherited, StringComparer.OrdinalIgnoreCase);
            foreach (var (name, value) in attributes)
            {
                if (!string.IsNullOrWhiteSpace(name) && Normalize(value) is { } v)
                {
                    merged[name.Trim()] = v;
                }
            }

            Attributes = merged;
        }
    }

    /// <summary>The innermost scope on the current async flow, or null.</summary>
    public static AIUsageScope? Current => s_current.Value;

    /// <summary>Starts a scope. Dispose it when the unit of work ends.</summary>
    /// <param name="tenant">The tenant (customer, organization) the calls are made for. Enables tenant budgets.</param>
    /// <param name="user">The user the calls are made for. Enables user budgets; needs a tenant to apply them.</param>
    /// <param name="feature">The product feature making the calls, such as "support-chat". Used for cost attribution.</param>
    public static AIUsageScope Begin(string? tenant = null, string? user = null, string? feature = null)
    {
        var scope = new AIUsageScope(s_current.Value, tenant, user, feature, null);
        s_current.Value = scope;
        return scope;
    }

    /// <summary>Starts a scope with attributes, such as the project, agent or workflow the calls are for.</summary>
    /// <param name="tenant">The tenant the calls are made for.</param>
    /// <param name="user">The user the calls are made for.</param>
    /// <param name="feature">The product feature making the calls.</param>
    /// <param name="attributes">
    /// More dimensions for budgets and cost attribution, such as <c>["project"] = "alpha"</c> or
    /// <c>["agent"] = "research"</c>. Budgets set with <see cref="AIBudgetOptions.PerAttribute"/> apply to them,
    /// and every <see cref="AIUsageRecord"/> carries them. Inner scopes inherit and can override them.
    /// </param>
    public static AIUsageScope Begin(string? tenant, string? user, string? feature, IReadOnlyDictionary<string, string>? attributes)
    {
        var scope = new AIUsageScope(s_current.Value, tenant, user, feature, attributes);
        s_current.Value = scope;
        return scope;
    }

    /// <summary>The tenant, from this scope or an outer one.</summary>
    public string? Tenant { get; }

    /// <summary>The user, from this scope or an outer one.</summary>
    public string? User { get; }

    /// <summary>The feature, from this scope or an outer one.</summary>
    public string? Feature { get; }

    /// <summary>Attributes such as project, agent or workflow, from this scope and outer ones. Names ignore case.</summary>
    public IReadOnlyDictionary<string, string> Attributes { get; }

    /// <summary>Model calls completed in this scope.</summary>
    public int Calls { get { lock (_gate) { return _calls; } } }

    /// <summary>Input tokens used in this scope.</summary>
    public long InputTokens { get { lock (_gate) { return _inputTokens; } } }

    /// <summary>Output tokens used in this scope.</summary>
    public long OutputTokens { get { lock (_gate) { return _outputTokens; } } }

    /// <summary>Estimated cost of the calls in this scope.</summary>
    public decimal Cost { get { lock (_gate) { return _cost; } } }

    /// <summary>True when at least one call had no token counts from the provider, so its tokens were estimated.</summary>
    public bool HasEstimates { get { lock (_gate) { return _hasEstimates; } } }

    /// <summary>Ends the scope and makes the outer scope current again.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (ReferenceEquals(s_current.Value, this))
        {
            s_current.Value = _parent;
        }
    }

    // Counts a call before it is sent, so concurrent calls can't all slip under the limits.
    internal void Admit(string fingerprint, int? maxCalls, int? maxIdentical)
    {
        lock (_gate)
        {
            if (maxCalls is { } max && _calls + _pending >= max)
            {
                throw new AIUsageLimitException(
                    AIUsageLimitReason.TooManyCalls,
                    $"This scope already made {max} model calls, the most allowed by MaxCallsPerScope. An agent may be looping.");
            }

            _fingerprints.TryGetValue(fingerprint, out var seen);
            if (maxIdentical is { } maxSame && seen >= maxSame)
            {
                throw new AIUsageLimitException(
                    AIUsageLimitReason.RepeatedCall,
                    $"The same messages were already sent to the same model {seen} times in this scope, the most allowed by MaxIdenticalCallsPerScope. An agent may be stuck.");
            }

            _fingerprints[fingerprint] = seen + 1;
            _pending++;
        }
    }

    // Ends a call admitted by Admit. A null record means the call failed and used nothing.
    internal void Complete(AIUsageRecord? record)
    {
        lock (_gate)
        {
            _pending--;
        }

        if (record is not null)
        {
            for (var scope = this; scope is not null; scope = scope._parent)
            {
                scope.Add(record);
            }
        }
    }

    private void Add(AIUsageRecord record)
    {
        lock (_gate)
        {
            _calls++;
            _inputTokens += record.InputTokens;
            _outputTokens += record.OutputTokens;
            _cost += record.Cost;
            _hasEstimates |= record.IsEstimated;
        }
    }

    private static string? Normalize(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
