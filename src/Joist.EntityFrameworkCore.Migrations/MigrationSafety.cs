using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace Joist.EntityFrameworkCore.Migrations;

/// <summary>
/// Checks EF Core migrations for operations that lose data, fail on existing data, or break the app
/// version still running during a deploy. Use it in a test, a CI step, or at startup
/// (<see cref="MigrationSafetyDatabaseExtensions.MigrateSafelyAsync"/>).
/// </summary>
/// <example><code>
/// [Fact]
/// public void Migrations_are_safe()
/// {
///     using var db = new ShopContext(options);
///     MigrationSafety.Check(db, new() { Baseline = "20261201093000_AddOrders" }).ThrowIfUnsafe();
/// }
/// </code></example>
public static class MigrationSafety
{
    /// <summary>
    /// Checks every migration of the context after <see cref="MigrationSafetyOptions.Baseline"/>.
    /// Needs no database connection. Each migration is checked as if the ones before it were already
    /// deployed, so a table created by an earlier migration counts as holding data.
    /// </summary>
    public static MigrationSafetyReport Check(DbContext context, MigrationSafetyOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Check(context.Database, ids: null, options ?? new(), batch: false);
    }

    /// <summary>Checks every migration after the baseline and throws if any is unsafe.</summary>
    /// <exception cref="UnsafeMigrationException">A finding is at or above <see cref="MigrationSafetyOptions.FailOn"/>.</exception>
    public static MigrationSafetyReport AssertSafe(DbContext context, MigrationSafetyOptions? options = null)
    {
        options ??= new();
        return Check(context, options).ThrowIfUnsafe(options.FailOn);
    }

    /// <summary>Checks one migration, as if it were the next to run.</summary>
    /// <param name="migration">The migration.</param>
    /// <param name="provider">
    /// The EF Core provider name, such as <c>Microsoft.EntityFrameworkCore.SqlServer</c>. Provider-specific
    /// rules (online index builds, SQLite table rebuilds) need it. Defaults to the migration's
    /// <see cref="Migration.ActiveProvider"/>.
    /// </param>
    /// <param name="options">The options.</param>
    public static MigrationSafetyReport Check(Migration migration, string? provider = null, MigrationSafetyOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(migration);
        if (provider is not null)
        {
            migration.ActiveProvider = provider;
        }

        var id = migration.GetType().GetCustomAttribute<MigrationAttribute>()?.Id ?? migration.GetType().Name;
        var findings = new List<MigrationFinding>();
        CheckOne(id, migration.GetType(), migration.UpOperations, migration.ActiveProvider, options ?? new(), new HashSet<string>(StringComparer.OrdinalIgnoreCase), findings);
        return new MigrationSafetyReport([id], migration.ActiveProvider, findings);
    }

    /// <summary>Checks migration operations built by hand, for example with <see cref="MigrationBuilder"/>.</summary>
    /// <param name="operations">The operations, in order.</param>
    /// <param name="provider">The EF Core provider name; see <see cref="Check(Migration, string?, MigrationSafetyOptions?)"/>.</param>
    /// <param name="options">The options.</param>
    /// <param name="name">The name reports show for these operations.</param>
    public static MigrationSafetyReport Check(IEnumerable<MigrationOperation> operations, string? provider = null, MigrationSafetyOptions? options = null, string name = "operations")
    {
        ArgumentNullException.ThrowIfNull(operations);
        var findings = new List<MigrationFinding>();
        CheckOne(name, migrationType: null, operations.ToList(), provider, options ?? new(), new HashSet<string>(StringComparer.OrdinalIgnoreCase), findings);
        return new MigrationSafetyReport([name], provider, findings);
    }

    /// <param name="batch">
    /// True when the migrations will run together (pending migrations): a table created by one of them
    /// holds no data for the later ones. False checks each migration as if the earlier ones were deployed.
    /// </param>
    internal static MigrationSafetyReport Check(DatabaseFacade database, IEnumerable<string>? ids, MigrationSafetyOptions options, bool batch)
    {
        var assembly = database.GetService<IMigrationsAssembly>();
        var provider = database.ProviderName;
        var all = assembly.Migrations.OrderBy(m => m.Key, StringComparer.Ordinal).ToList();

        var start = 0;
        if (options.Baseline is { } baseline)
        {
            var index = all.FindIndex(m => MigrationNames.Matches(m.Key, baseline));
            if (index < 0)
            {
                throw new ArgumentException($"The baseline migration '{baseline}' isn't one of this context's migrations.", nameof(options));
            }

            start = index + 1;
        }

        var selected = ids is null ? null : new HashSet<string>(ids, StringComparer.Ordinal);
        var checkedIds = new List<string>();
        var findings = new List<MigrationFinding>();
        var newTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, type) in all.Skip(start))
        {
            if (selected is not null && !selected.Contains(id))
            {
                continue;
            }

            if (!batch)
            {
                newTables.Clear();
            }

            var migration = assembly.CreateMigration(type, provider!);
            CheckOne(id, type, migration.UpOperations, provider, options, newTables, findings);
            checkedIds.Add(id);
        }

        return new MigrationSafetyReport(checkedIds, provider, findings);
    }

    private static void CheckOne(string id, Type? migrationType, IReadOnlyList<MigrationOperation> operations, string? provider,
        MigrationSafetyOptions options, ISet<string> newTables, List<MigrationFinding> findings)
    {
        var allowed = migrationType?.GetCustomAttributes<AllowUnsafeMigrationAttribute>().ToList() ?? [];
        foreach (var (rule, table, column, message) in MigrationOperationChecker.Check(operations, provider, newTables))
        {
            if (options.DisabledRules.Contains(rule.Id))
            {
                continue;
            }

            findings.Add(new MigrationFinding
            {
                RuleId = rule.Id,
                Title = rule.Title,
                Severity = options.Severities.TryGetValue(rule.Id, out var severity) ? severity : (MigrationSeverity)rule.Severity,
                MigrationId = id,
                Table = table,
                Column = column,
                Message = message,
                HelpUri = rule.HelpUri,
                AllowedReason = allowed.FirstOrDefault(a => string.Equals(a.RuleId, rule.Id, StringComparison.OrdinalIgnoreCase))?.Reason
                    ?? options.AllowedReason(id, rule.Id),
            });
        }
    }
}

/// <summary>Migration safety checks on <see cref="DatabaseFacade"/>, for use at startup or in deploy scripts.</summary>
public static class MigrationSafetyDatabaseExtensions
{
    /// <summary>
    /// Checks the migrations that haven't been applied to this database yet. Reads the migrations
    /// history table, so it needs a connection. The pending migrations run together, so a table one of
    /// them creates holds no data for the others: on an empty database, nothing is risky.
    /// </summary>
    public static async Task<MigrationSafetyReport> CheckPendingMigrationsAsync(this DatabaseFacade database, MigrationSafetyOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(database);
        var pending = await database.GetPendingMigrationsAsync(cancellationToken).ConfigureAwait(false);
        return MigrationSafety.Check(database, pending, options ?? new(), batch: true);
    }

    /// <summary>
    /// Applies pending migrations, but only if none of them is unsafe: otherwise nothing is applied
    /// and <see cref="UnsafeMigrationException"/> is thrown. A safe replacement for
    /// <see cref="RelationalDatabaseFacadeExtensions.MigrateAsync(DatabaseFacade, CancellationToken)"/>.
    /// </summary>
    /// <returns>The report, which lists accepted and below-threshold findings.</returns>
    /// <exception cref="UnsafeMigrationException">A pending migration has a finding at or above <see cref="MigrationSafetyOptions.FailOn"/>.</exception>
    public static async Task<MigrationSafetyReport> MigrateSafelyAsync(this DatabaseFacade database, MigrationSafetyOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new();
        var report = await database.CheckPendingMigrationsAsync(options, cancellationToken).ConfigureAwait(false);
        report.ThrowIfUnsafe(options.FailOn);
        await database.MigrateAsync(cancellationToken).ConfigureAwait(false);
        return report;
    }
}
