using System.Text;
using Joist.AspNetCore.ApiContracts.Internal;

namespace Joist.AspNetCore.ApiContracts;

/// <summary>How a change affects existing clients.</summary>
public enum ApiChangeSeverity
{
    /// <summary>Existing clients keep working.</summary>
    Safe,

    /// <summary>Some clients may break, such as clients that can't handle a new enum value.</summary>
    PotentiallyBreaking,

    /// <summary>Existing clients will break: something they send is rejected, or something they read is gone or different.</summary>
    Breaking,
}

/// <summary>One difference between two contracts.</summary>
/// <param name="Severity">How it affects existing clients.</param>
/// <param name="Endpoint">The endpoint, such as <c>GET /orders/{id}</c>.</param>
/// <param name="Location">Where in the endpoint, such as <c>response 200: items[].total</c>.</param>
/// <param name="Description">What changed.</param>
public sealed record ApiChange(ApiChangeSeverity Severity, string Endpoint, string Location, string Description)
{
    /// <summary>The change on one line.</summary>
    public override string ToString() =>
        string.IsNullOrEmpty(Location) ? $"{Endpoint}: {Description}" : $"{Endpoint} {Location}: {Description}";
}

/// <summary>The differences between a baseline contract and the current one.</summary>
public sealed class ApiCompatibilityReport
{
    internal ApiCompatibilityReport(IReadOnlyList<ApiChange> changes) => Changes = changes;

    /// <summary>Every difference, most severe first.</summary>
    public IReadOnlyList<ApiChange> Changes { get; }

    /// <summary>Changes that break existing clients.</summary>
    public IEnumerable<ApiChange> BreakingChanges => Changes.Where(c => c.Severity == ApiChangeSeverity.Breaking);

    /// <summary>True when any change breaks existing clients.</summary>
    public bool HasBreakingChanges => Changes.Any(c => c.Severity == ApiChangeSeverity.Breaking);

    /// <summary>True when the contracts are the same.</summary>
    public bool IsEmpty => Changes.Count == 0;

    /// <summary>Compares two contracts. Neither is changed.</summary>
    public static ApiCompatibilityReport Compare(ApiContract baseline, ApiContract current)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(current);
        return new ApiCompatibilityReport(ContractComparer.Compare(baseline, current));
    }

    /// <summary>A plain-text report for logs and test output.</summary>
    public override string ToString()
    {
        var text = new StringBuilder();
        text.AppendLine(Summary());
        foreach (var group in Groups())
        {
            text.AppendLine().AppendLine(Heading(group.Key).ToUpperInvariant());
            foreach (var endpoint in group.GroupBy(c => c.Endpoint))
            {
                text.Append("  ").AppendLine(endpoint.Key);
                foreach (var change in endpoint)
                {
                    text.Append("    ");
                    if (!string.IsNullOrEmpty(change.Location))
                    {
                        text.Append(change.Location).Append(": ");
                    }

                    text.AppendLine(change.Description);
                }
            }
        }

        return text.ToString().TrimEnd();
    }

    /// <summary>A Markdown report, for a pull request comment or a CI job summary.</summary>
    public string ToMarkdown()
    {
        var text = new StringBuilder();
        text.Append("### API compatibility\n\n").Append(Summary()).Append('\n');
        foreach (var group in Groups())
        {
            text.Append("\n#### ").Append(Heading(group.Key)).Append("\n\n| Endpoint | Where | Change |\n|---|---|---|\n");
            foreach (var change in group)
            {
                text.Append("| `").Append(change.Endpoint).Append("` | ")
                    .Append(Escape(change.Location)).Append(" | ")
                    .Append(Escape(change.Description)).Append(" |\n");
            }
        }

        return text.ToString();
    }

    private string Summary()
    {
        if (IsEmpty)
        {
            return "No changes.";
        }

        var breaking = Changes.Count(c => c.Severity == ApiChangeSeverity.Breaking);
        var potential = Changes.Count(c => c.Severity == ApiChangeSeverity.PotentiallyBreaking);
        var safe = Changes.Count(c => c.Severity == ApiChangeSeverity.Safe);
        return $"{breaking} breaking, {potential} potentially breaking, {safe} safe.";
    }

    private IEnumerable<IGrouping<ApiChangeSeverity, ApiChange>> Groups() =>
        Changes.GroupBy(c => c.Severity).OrderByDescending(g => g.Key);

    private static string Heading(ApiChangeSeverity severity) => severity switch
    {
        ApiChangeSeverity.Breaking => "Breaking",
        ApiChangeSeverity.PotentiallyBreaking => "Potentially breaking",
        _ => "Safe",
    };

    private static string Escape(string text) => text.Replace("|", "\\|", StringComparison.Ordinal);
}
