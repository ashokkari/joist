namespace Joist.EntityFrameworkCore.Migrations;

/// <summary>Options for migration safety checks.</summary>
public sealed class MigrationSafetyOptions
{
    private readonly List<(string Migration, string Rule, string Reason)> _allowed = [];

    /// <summary>
    /// The last migration already applied in production, by id (<c>20261201093000_AddOrders</c>) or by
    /// name (<c>AddOrders</c>). It and every earlier migration are skipped, so adopting the checks on an
    /// existing project reports only new migrations. Move it forward after each release.
    /// </summary>
    public string? Baseline { get; set; }

    /// <summary>The severity at which <see cref="MigrationSafetyReport.ThrowIfUnsafe"/> and safe migration fail. Defaults to <see cref="MigrationSeverity.Error"/>.</summary>
    public MigrationSeverity FailOn { get; set; } = MigrationSeverity.Error;

    /// <summary>Rules to skip everywhere, such as <c>JOIST2012</c>.</summary>
    public ISet<string> DisabledRules { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Severity overrides by rule id, for example making <c>JOIST2008</c> an error.</summary>
    public IDictionary<string, MigrationSeverity> Severities { get; } = new Dictionary<string, MigrationSeverity>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Accepts a rule's findings in one migration without editing it, like
    /// <see cref="AllowUnsafeMigrationAttribute"/>. Useful for migrations in a package or generated code.
    /// </summary>
    /// <param name="migration">The migration's id or name.</param>
    /// <param name="ruleId">The rule, such as <c>JOIST2002</c>.</param>
    /// <param name="reason">Why it is safe there.</param>
    public MigrationSafetyOptions Allow(string migration, string ruleId, string reason)
    {
        ArgumentException.ThrowIfNullOrEmpty(migration);
        ArgumentException.ThrowIfNullOrEmpty(ruleId);
        ArgumentException.ThrowIfNullOrEmpty(reason);
        _allowed.Add((migration, ruleId, reason));
        return this;
    }

    internal string? AllowedReason(string migrationId, string ruleId) =>
        _allowed.FirstOrDefault(a => string.Equals(a.Rule, ruleId, StringComparison.OrdinalIgnoreCase) && MigrationNames.Matches(migrationId, a.Migration)).Reason;
}

internal static class MigrationNames
{
    /// <summary>True when <paramref name="value"/> is the migration's id, or its name (the part after the timestamp).</summary>
    public static bool Matches(string migrationId, string value) =>
        string.Equals(migrationId, value, StringComparison.OrdinalIgnoreCase)
        || migrationId.EndsWith("_" + value, StringComparison.OrdinalIgnoreCase);
}
