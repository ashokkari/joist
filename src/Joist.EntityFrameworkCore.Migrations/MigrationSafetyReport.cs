using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Joist.EntityFrameworkCore.Migrations;

/// <summary>The result of a migration safety check, with writers for test output and CI.</summary>
public sealed class MigrationSafetyReport
{
    internal MigrationSafetyReport(IReadOnlyList<string> migrations, string? provider, IReadOnlyList<MigrationFinding> findings)
    {
        Migrations = migrations;
        Provider = provider;
        Findings = findings;
    }

    /// <summary>The ids of the migrations that were checked, oldest first.</summary>
    public IReadOnlyList<string> Migrations { get; }

    /// <summary>The EF Core provider the migrations were checked for, if known.</summary>
    public string? Provider { get; }

    /// <summary>Every finding, including accepted ones.</summary>
    public IReadOnlyList<MigrationFinding> Findings { get; }

    /// <summary>The findings that aren't accepted and are at or above <paramref name="failOn"/>.</summary>
    public IEnumerable<MigrationFinding> Failing(MigrationSeverity failOn = MigrationSeverity.Error) =>
        Findings.Where(f => !f.IsAllowed && f.Severity >= failOn);

    /// <summary>True when no finding fails at <paramref name="failOn"/>.</summary>
    public bool IsSafe(MigrationSeverity failOn = MigrationSeverity.Error) => !Failing(failOn).Any();

    /// <summary>Throws when a finding fails at <paramref name="failOn"/>; otherwise returns the report.</summary>
    /// <exception cref="UnsafeMigrationException">A finding is at or above <paramref name="failOn"/> and isn't accepted.</exception>
    public MigrationSafetyReport ThrowIfUnsafe(MigrationSeverity failOn = MigrationSeverity.Error) =>
        IsSafe(failOn) ? this : throw new UnsafeMigrationException(this, failOn);

    /// <summary>Plain text, one finding per line, for test output and logs.</summary>
    public override string ToString()
    {
        var text = new StringBuilder();
        text.Append(Summary()).AppendLine();
        foreach (var finding in Findings)
        {
            text.Append("  ").Append(finding).AppendLine();
        }

        return text.ToString();
    }

    /// <summary>A Markdown report, for pull request comments and the GitHub Actions job summary.</summary>
    public string ToMarkdown()
    {
        var md = new StringBuilder();
        md.AppendLine("## Migration safety").AppendLine();
        md.Append(Summary()).AppendLine().AppendLine();

        void Table(IEnumerable<MigrationFinding> findings, bool allowed)
        {
            md.AppendLine(allowed ? "| Rule | Migration | Finding | Accepted because |" : "| Severity | Rule | Migration | Finding |");
            md.AppendLine(allowed ? "|---|---|---|---|" : "|---|---|---|---|");
            foreach (var f in findings)
            {
                var rule = $"[{f.RuleId}]({f.HelpUri})";
                md.AppendLine(allowed
                    ? $"| {rule} | `{f.MigrationId}` | {Cell(f.Message)} | {Cell(f.AllowedReason!)} |"
                    : $"| {Icon(f.Severity)} {f.Severity} | {rule} | `{f.MigrationId}` | {Cell(f.Message)} |");
            }

            md.AppendLine();
        }

        var open = Findings.Where(f => !f.IsAllowed).OrderByDescending(f => f.Severity).ToList();
        if (open.Count > 0)
        {
            Table(open, allowed: false);
        }

        var accepted = Findings.Where(f => f.IsAllowed).ToList();
        if (accepted.Count > 0)
        {
            md.AppendLine("### Accepted risks").AppendLine();
            Table(accepted, allowed: true);
        }

        return md.ToString();
    }

    /// <summary>A JSON report, for scripts and dashboards.</summary>
    public string ToJson()
    {
        var json = new JsonObject
        {
            ["provider"] = Provider,
            ["migrations"] = new JsonArray(Migrations.Select(m => (JsonNode?)JsonValue.Create(m)).ToArray()),
            ["safe"] = IsSafe(),
            ["findings"] = new JsonArray(Findings.Select(f => (JsonNode?)new JsonObject
            {
                ["ruleId"] = f.RuleId,
                ["title"] = f.Title,
                ["severity"] = f.Severity.ToString().ToLowerInvariant(),
                ["migration"] = f.MigrationId,
                ["table"] = f.Table,
                ["column"] = f.Column,
                ["message"] = f.Message,
                ["allowedReason"] = f.AllowedReason,
                ["helpUri"] = f.HelpUri,
            }).ToArray()),
        };
        return json.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>
    /// A SARIF 2.1.0 log, for GitHub code scanning (<c>github/codeql-action/upload-sarif</c>), Azure
    /// DevOps and other tools that read static analysis results.
    /// </summary>
    public string ToSarif()
    {
        var rules = MigrationRules.All.Select(r => (JsonNode?)new JsonObject
        {
            ["id"] = r.Id,
            ["name"] = r.Title.Replace(" ", "", StringComparison.Ordinal).Replace(":", "", StringComparison.Ordinal),
            ["shortDescription"] = new JsonObject { ["text"] = r.Title },
            ["helpUri"] = r.HelpUri,
            ["defaultConfiguration"] = new JsonObject { ["level"] = Level((MigrationSeverity)r.Severity) },
        }).ToArray();

        var results = Findings.Select(f =>
        {
            var result = new JsonObject
            {
                ["ruleId"] = f.RuleId,
                ["level"] = Level(f.Severity),
                ["message"] = new JsonObject { ["text"] = f.Message },
                ["locations"] = new JsonArray(new JsonObject
                {
                    ["logicalLocations"] = new JsonArray(new JsonObject { ["fullyQualifiedName"] = f.MigrationId, ["kind"] = "type" }),
                }),
            };
            if (f.IsAllowed)
            {
                result["suppressions"] = new JsonArray(new JsonObject { ["kind"] = "inSource", ["justification"] = f.AllowedReason });
            }

            return (JsonNode?)result;
        }).ToArray();

        var sarif = new JsonObject
        {
            ["$schema"] = "https://json.schemastore.org/sarif-2.1.0.json",
            ["version"] = "2.1.0",
            ["runs"] = new JsonArray(new JsonObject
            {
                ["tool"] = new JsonObject
                {
                    ["driver"] = new JsonObject
                    {
                        ["name"] = "Joist.EntityFrameworkCore.Migrations",
                        ["informationUri"] = "https://github.com/ashokkari/joist/tree/main/src/Joist.EntityFrameworkCore.Migrations",
                        ["rules"] = new JsonArray(rules),
                    },
                },
                ["results"] = new JsonArray(results),
            }),
        };
        return sarif.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>
    /// Appends the Markdown report to the GitHub Actions job summary when running in GitHub Actions
    /// (the <c>GITHUB_STEP_SUMMARY</c> environment variable is set). Works from inside <c>dotnet test</c>.
    /// </summary>
    /// <returns>True when the summary was written.</returns>
    public bool WriteGitHubStepSummary()
    {
        var path = Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY");
        if (string.IsNullOrEmpty(path))
        {
            return false;
        }

        File.AppendAllText(path, ToMarkdown() + Environment.NewLine);
        return true;
    }

    private string Summary()
    {
        int Count(MigrationSeverity s) => Findings.Count(f => !f.IsAllowed && f.Severity == s);
        var accepted = Findings.Count(f => f.IsAllowed);
        var count = Migrations.Count == 1 ? "1 migration" : $"{Migrations.Count} migrations";
        return Findings.Count == 0
            ? $"Checked {count}: no risky operations found."
            : $"Checked {count}: {Count(MigrationSeverity.Error)} error(s), {Count(MigrationSeverity.Warning)} warning(s), {Count(MigrationSeverity.Info)} info, {accepted} accepted.";
    }

    private static string Icon(MigrationSeverity severity) => severity switch
    {
        MigrationSeverity.Error => "🔴",
        MigrationSeverity.Warning => "🟠",
        _ => "🔵",
    };

    private static string Level(MigrationSeverity severity) => severity switch
    {
        MigrationSeverity.Error => "error",
        MigrationSeverity.Warning => "warning",
        _ => "note",
    };

    private static string Cell(string text) => text.Replace("|", "\\|", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);
}
