using System.Runtime.CompilerServices;

namespace Joist.AspNetCore.ApiContracts;

/// <summary>Options for <see cref="ApiContractVerifier.Verify"/>.</summary>
public sealed class ApiContractVerifyOptions
{
    /// <summary>
    /// Also fail on potentially breaking changes, such as a new enum value in a response. Default: false.
    /// </summary>
    public bool FailOnPotentiallyBreaking { get; set; }

    /// <summary>
    /// Write safe changes (such as a new endpoint or response property) into the baseline, so it always describes
    /// the current API and later removals of those additions are caught. Commit the updated file. Default: true.
    /// </summary>
    public bool UpdateBaselineWithSafeChanges { get; set; } = true;

    /// <summary>
    /// Accept every change, including breaking ones, and overwrite the baseline. Use it when a breaking change is
    /// intended, such as for a new major version. Also enabled by the environment variable
    /// <c>JOIST_API_CONTRACT_ACCEPT=1</c>. Default: false.
    /// </summary>
    public bool AcceptChanges { get; set; }
}

/// <summary>The result of <see cref="ApiContractVerifier.Verify"/> when the check passes.</summary>
/// <param name="Report">The differences from the baseline.</param>
/// <param name="BaselinePath">The full path of the baseline file.</param>
/// <param name="BaselineWritten">True when the baseline file was created or updated.</param>
public sealed record ApiContractVerifyResult(ApiCompatibilityReport Report, string BaselinePath, bool BaselineWritten);

/// <summary>Thrown by <see cref="ApiContractVerifier.Verify"/> when the API has breaking changes.</summary>
public sealed class ApiContractBreakingChangeException : Exception
{
    internal ApiContractBreakingChangeException(string message, ApiCompatibilityReport report, string receivedPath)
        : base(message)
    {
        Report = report;
        ReceivedPath = receivedPath;
    }

    /// <summary>All the differences.</summary>
    public ApiCompatibilityReport Report { get; }

    /// <summary>The file the current contract was written to, next to the baseline, for diffing.</summary>
    public string ReceivedPath { get; }
}

/// <summary>Checks an API against a baseline contract file, from a unit test.</summary>
public static class ApiContractVerifier
{
    /// <summary>The environment variable that accepts all changes: <c>JOIST_API_CONTRACT_ACCEPT=1</c>.</summary>
    public const string AcceptEnvironmentVariable = "JOIST_API_CONTRACT_ACCEPT";

    /// <summary>
    /// Compares <paramref name="current"/> with the baseline file and throws if clients would break.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item>No baseline yet: it is created from <paramref name="current"/>. Commit it.</item>
    /// <item>Breaking changes: <see cref="ApiContractBreakingChangeException"/> with a readable report. The current
    /// contract is written next to the baseline as <c>*.received.json</c>, for diffing.</item>
    /// <item>Only safe changes: passes, and updates the baseline unless
    /// <see cref="ApiContractVerifyOptions.UpdateBaselineWithSafeChanges"/> is off.</item>
    /// </list>
    /// A relative <paramref name="baselinePath"/> is relative to the folder of the calling source file, so the
    /// baseline lives next to the test instead of in <c>bin</c>.
    /// </remarks>
    /// <param name="current">The contract of the API now, usually from <see cref="ApiContract.FromServices"/>.</param>
    /// <param name="baselinePath">The baseline file, such as <c>api-contract.json</c>.</param>
    /// <param name="options">Options.</param>
    /// <param name="callerFilePath">Filled in by the compiler.</param>
    public static ApiContractVerifyResult Verify(
        ApiContract current,
        string baselinePath = "api-contract.json",
        ApiContractVerifyOptions? options = null,
        [CallerFilePath] string callerFilePath = "")
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentException.ThrowIfNullOrEmpty(baselinePath);
        options ??= new ApiContractVerifyOptions();

        var path = ResolvePath(baselinePath, callerFilePath);
        var receivedPath = Path.ChangeExtension(path, null) + ".received.json";

        if (!File.Exists(path))
        {
            current.Save(path);
            DeleteIfExists(receivedPath);
            return new ApiContractVerifyResult(new ApiCompatibilityReport([]), path, BaselineWritten: true);
        }

        var report = ApiCompatibilityReport.Compare(ApiContract.Load(path), current);
        var accept = options.AcceptChanges || IsSet(Environment.GetEnvironmentVariable(AcceptEnvironmentVariable));
        var fails = report.HasBreakingChanges
            || (options.FailOnPotentiallyBreaking && report.Changes.Any(c => c.Severity == ApiChangeSeverity.PotentiallyBreaking));

        if (fails && !accept)
        {
            current.Save(receivedPath);
            throw new ApiContractBreakingChangeException(
                $"""
                The API has changes that break existing clients.

                {report}

                Baseline: {path}
                Current:  {receivedPath}

                If the change is intended, accept it by running the tests with {AcceptEnvironmentVariable}=1,
                or by replacing the baseline with the current file. Then commit the baseline.
                """,
                report,
                receivedPath);
        }

        DeleteIfExists(receivedPath);
        var write = !report.IsEmpty && (accept || options.UpdateBaselineWithSafeChanges);
        if (write)
        {
            current.Save(path);
        }

        return new ApiContractVerifyResult(report, path, write);
    }

    private static bool IsSet(string? value) =>
        value is not null && (value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase));

    private static void DeleteIfExists(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
            // Another test run may be using it; it's only a convenience file.
        }
    }

    internal static string ResolvePath(string baselinePath, string callerFilePath)
    {
        if (Path.IsPathRooted(baselinePath))
        {
            return Path.GetFullPath(baselinePath);
        }

        // Deterministic CI builds map source paths (to /_/...), so the caller's folder may not exist here.
        var callerDirectory = string.IsNullOrEmpty(callerFilePath) ? null : Path.GetDirectoryName(callerFilePath);
        if (callerDirectory is not null && Directory.Exists(callerDirectory))
        {
            return Path.GetFullPath(Path.Combine(callerDirectory, baselinePath));
        }

        // Fall back to the test project's folder: the nearest folder above the output that has a project file.
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (directory.EnumerateFiles("*.*proj").Any())
            {
                return Path.GetFullPath(Path.Combine(directory.FullName, baselinePath));
            }
        }

        return Path.GetFullPath(baselinePath);
    }
}
