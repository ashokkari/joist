namespace Joist.AI.Budgets;

/// <summary>
/// Names one configured budget, such as a tenant's, to read it with <see cref="AIBudgetStatus"/> or add credit to
/// it with <see cref="AIBudgetTopUps"/>.
/// </summary>
public sealed record AIBudgetTarget
{
    private AIBudgetTarget(AIBudgetLevel level, string? tenant = null, string? user = null, string? subject = null, string? attributeName = null)
    {
        Level = level;
        Tenant = tenant;
        User = user;
        Subject = subject;
        AttributeName = attributeName;
    }

    /// <summary>Who the budget applies to.</summary>
    public AIBudgetLevel Level { get; }

    /// <summary>The tenant, for tenant, user and tenant feature budgets.</summary>
    public string? Tenant { get; }

    /// <summary>The user, for user budgets.</summary>
    public string? User { get; }

    /// <summary>The feature, model or attribute value.</summary>
    public string? Subject { get; }

    /// <summary>The attribute's name, for attribute budgets.</summary>
    public string? AttributeName { get; }

    /// <summary>The budget for all calls (<see cref="AIBudgetOptions.Total"/>).</summary>
    public static AIBudgetTarget Total { get; } = new(AIBudgetLevel.Total);

    /// <summary>A tenant's budget.</summary>
    public static AIBudgetTarget ForTenant(string tenant) => new(AIBudgetLevel.Tenant, Required(tenant));

    /// <summary>A user's budget within their tenant.</summary>
    public static AIBudgetTarget ForUser(string tenant, string user) => new(AIBudgetLevel.User, Required(tenant), Required(user));

    /// <summary>A feature's budget, across tenants.</summary>
    public static AIBudgetTarget ForFeature(string feature) => new(AIBudgetLevel.Feature, subject: Required(feature));

    /// <summary>A feature's budget within one tenant.</summary>
    public static AIBudgetTarget ForTenantFeature(string tenant, string feature) => new(AIBudgetLevel.TenantFeature, Required(tenant), subject: Required(feature));

    /// <summary>A model's budget, with the model named as in <see cref="AIBudgetOptions.Prices"/>.</summary>
    public static AIBudgetTarget ForModel(string model) => new(AIBudgetLevel.Model, subject: Required(model));

    /// <summary>The budget of one attribute value, such as project "alpha".</summary>
    public static AIBudgetTarget ForAttribute(string name, string value) => new(AIBudgetLevel.Attribute, subject: Required(value), attributeName: Required(name));

    private static string Required(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        return value.Trim();
    }
}
