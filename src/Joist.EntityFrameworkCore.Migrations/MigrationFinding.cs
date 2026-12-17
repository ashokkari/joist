namespace Joist.EntityFrameworkCore.Migrations;

/// <summary>How serious a migration finding is.</summary>
public enum MigrationSeverity
{
    /// <summary>Worth knowing, such as a slow table rebuild.</summary>
    Info = 0,

    /// <summary>Can break a rolling deploy or fail on some data.</summary>
    Warning = 1,

    /// <summary>Deletes data, or fails on common data.</summary>
    Error = 2,
}

/// <summary>A risky operation found in a migration.</summary>
public sealed record MigrationFinding
{
    /// <summary>The rule, such as <c>JOIST2002</c>.</summary>
    public required string RuleId { get; init; }

    /// <summary>A short name for the rule.</summary>
    public required string Title { get; init; }

    /// <summary>How serious the finding is, after <see cref="MigrationSafetyOptions.Severities"/>.</summary>
    public required MigrationSeverity Severity { get; init; }

    /// <summary>The migration's id, such as <c>20261201093000_RemoveLegacyEmail</c>.</summary>
    public required string MigrationId { get; init; }

    /// <summary>The table the operation changes, with its schema if it has one.</summary>
    public string? Table { get; init; }

    /// <summary>The column the operation changes, if any.</summary>
    public string? Column { get; init; }

    /// <summary>What is risky and what to do instead.</summary>
    public required string Message { get; init; }

    /// <summary>Where the rule is documented.</summary>
    public required string HelpUri { get; init; }

    /// <summary>
    /// Why the risk was accepted, from <see cref="AllowUnsafeMigrationAttribute"/> or
    /// <see cref="MigrationSafetyOptions.Allow"/>; null when it wasn't. Allowed findings stay in reports
    /// but never fail a check.
    /// </summary>
    public string? AllowedReason { get; init; }

    /// <summary>True when the risk was accepted.</summary>
    public bool IsAllowed => AllowedReason is not null;

    /// <inheritdoc />
    public override string ToString() =>
        $"{Severity.ToString().ToLowerInvariant()} {RuleId} {MigrationId}: {Message}" + (IsAllowed ? $" (allowed: {AllowedReason})" : "");
}

/// <summary>
/// Accepts a risk in one migration, for when the operation is intended, such as dropping a column
/// that no deployed version uses any more. The analyzer and the runtime checks both honor it.
/// </summary>
/// <example><code>
/// [AllowUnsafeMigration("JOIST2002", "Email moved to the Contacts table in release 4.2")]
/// public partial class RemoveLegacyEmail : Migration { ... }
/// </code></example>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
public sealed class AllowUnsafeMigrationAttribute : Attribute
{
    /// <summary>Accepts the findings of one rule in this migration.</summary>
    /// <param name="ruleId">The rule, such as <c>JOIST2002</c>.</param>
    /// <param name="reason">Why it is safe here. It appears in reports, for reviewers.</param>
    public AllowUnsafeMigrationAttribute(string ruleId, string reason)
    {
        RuleId = ruleId;
        Reason = reason;
    }

    /// <summary>The rule.</summary>
    public string RuleId { get; }

    /// <summary>Why it is safe here.</summary>
    public string Reason { get; }
}

/// <summary>Thrown when migrations have findings at or above the failing severity.</summary>
public sealed class UnsafeMigrationException : InvalidOperationException
{
    /// <summary>Creates the exception for a report.</summary>
    public UnsafeMigrationException(MigrationSafetyReport report, MigrationSeverity failOn)
        : base(BuildMessage(report, failOn))
    {
        Report = report;
    }

    /// <summary>The full report, including findings below the failing severity.</summary>
    public MigrationSafetyReport Report { get; }

    private static string BuildMessage(MigrationSafetyReport report, MigrationSeverity failOn)
    {
        var failing = report.Failing(failOn).ToList();
        return $"{failing.Count} unsafe migration operation{(failing.Count == 1 ? "" : "s")} found. "
            + "Fix them, or accept a risk with [AllowUnsafeMigration(\"<rule>\", \"<reason>\")] on the migration."
            + Environment.NewLine + string.Join(Environment.NewLine, failing.Select(f => "  " + f));
    }
}
