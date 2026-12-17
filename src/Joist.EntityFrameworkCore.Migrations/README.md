# Joist.EntityFrameworkCore.Migrations

Catch dangerous EF Core migrations before they reach production. It flags dropped tables and columns, renames that break the app version still running during a deploy, columns made required over NULL data, lossy type changes, index builds that block writes, uniqueness added to existing data, and destructive raw SQL.

The same checks run in four places: in the IDE as you edit a migration, in your tests, in CI with reports, and at startup before migrations are applied.

Targets .NET 8, 9, 10 and 11, with EF Core 8 or later and any relational provider.

```bash
dotnet add package Joist.EntityFrameworkCore.Migrations
```

## Example

A tidy-up migration renames a column, drops another, makes a third required and adds an index. It passes every test against an empty database. In production, the app version still running during the deploy fails on the renamed column, the dropped data is gone, the `NOT NULL` change fails on existing NULLs, and the index blocks writes to a large table while it builds:

![Terminal: dotnet build warns JOIST2003, JOIST2002, JOIST2005 and JOIST2008 on the migration's lines; the runtime check reports the same four findings, two of them as errors, each with a safer way to make the change](https://raw.githubusercontent.com/ashokkari/joist/main/docs/images/migrations.png)

Real output for that migration. In the IDE and the build every finding is a warning, so a freshly scaffolded migration doesn't break your build; the checks in tests, CI and at startup use each rule's severity, shown in [the rules table](#rules).

## In the IDE and the build

Installing the package adds a Roslyn analyzer that checks the `Up` method of every migration. A freshly scaffolded migration that drops a column shows a warning right away:

```csharp
protected override void Up(MigrationBuilder migrationBuilder)
{
    migrationBuilder.DropColumn(name: "Email", table: "Customers");
    // warning JOIST2002: Column 'Customers.Email' is dropped, and its data is deleted. ...
}
```

Migrations that are already in production shouldn't warn. Set a baseline in the project file: that migration and every earlier one are skipped.

```xml
<PropertyGroup>
  <JoistMigrationBaseline>20261201093000_AddOrders</JoistMigrationBaseline>
</PropertyGroup>
```

## In tests

```csharp
using Joist.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore;

[Fact]
public void Migrations_are_safe()
{
    using var db = new ShopContext(new DbContextOptionsBuilder<ShopContext>()
        .UseSqlServer("Server=unused").Options);   // no connection is opened

    MigrationSafety.AssertSafe(db, new MigrationSafetyOptions { Baseline = "20261201093000_AddOrders" });
}
```

`AssertSafe` throws `UnsafeMigrationException` with every finding listed. It works with any test framework. `MigrationSafety.Check(db)` returns the report instead, so you can assert on it or print it.

## In CI

The report has writers for the usual CI formats:

```csharp
var report = MigrationSafety.Check(db, new MigrationSafetyOptions { Baseline = "20261201093000_AddOrders" });

report.WriteGitHubStepSummary();                          // GitHub Actions job summary, when running in Actions
File.WriteAllText("migrations.md", report.ToMarkdown());  // a pull request comment
File.WriteAllText("migrations.json", report.ToJson());    // scripts and dashboards
File.WriteAllText("migrations.sarif", report.ToSarif());  // GitHub code scanning, Azure DevOps
Console.WriteLine(report);                                // plain text

report.ThrowIfUnsafe(MigrationSeverity.Warning);          // fail the build on warnings too
```

To show findings in GitHub code scanning, upload the SARIF file with `github/codeql-action/upload-sarif`.

## At startup

`MigrateSafelyAsync` replaces `MigrateAsync`. It checks the migrations that the database hasn't applied yet, and applies them only if none is unsafe; otherwise nothing is applied and it throws.

```csharp
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<ShopContext>();
    await db.Database.MigrateSafelyAsync();
}
```

Pending migrations run together, so a table created by one of them holds no data for the others. On an empty database nothing is risky. `CheckPendingMigrationsAsync` returns the same report without applying anything, for a deploy script or a health check.

## Rules

| Rule | Severity | Finds |
|---|---|---|
| <a id="joist2001"></a>JOIST2001 | Error | `DropTable` on an existing table: its data is deleted |
| <a id="joist2002"></a>JOIST2002 | Error | `DropColumn`: its data is deleted, and the running app version may still read it |
| <a id="joist2003"></a>JOIST2003 | Warning | `RenameColumn`: the running app version uses the old name |
| <a id="joist2004"></a>JOIST2004 | Warning | `RenameTable`: the running app version uses the old name |
| <a id="joist2005"></a>JOIST2005 | Error | A nullable column made required: fails if any row has NULL (quiet when SQL or `UpdateData` earlier in the migration fills it) |
| <a id="joist2006"></a>JOIST2006 | Warning | A required column added to an existing table with a placeholder value: no default, `""`, `0001-01-01` or an empty GUID (zero and `false` are usually meant, so they pass) |
| <a id="joist2007"></a>JOIST2007 | Error | A type change that can lose data: shorter strings, smaller numbers, fewer decimal places, `nvarchar` to `varchar` |
| <a id="joist2008"></a>JOIST2008 | Warning | An index built on an existing table without `SqlServer:Online` (SQL Server) or `Npgsql:CreatedConcurrently` (PostgreSQL), which blocks writes while it builds |
| <a id="joist2009"></a>JOIST2009 | Warning | A unique index or constraint on an existing table: fails if there are duplicates |
| <a id="joist2010"></a>JOIST2010 | Error | Raw SQL with `DROP TABLE`, `DROP COLUMN`, `TRUNCATE`, or `DELETE` without `WHERE` |
| <a id="joist2011"></a>JOIST2011 | Error | One column dropped and another added on the same table: probably a rename EF Core didn't detect, which loses the data |
| <a id="joist2012"></a>JOIST2012 | Info | On SQLite, operations that rebuild the whole table, such as `AlterColumn` and foreign key changes (runtime checks only) |

Operations on a table created in the same migration are never reported: it holds no data yet.

### Safer ways to make these changes

Zero-downtime changes take two releases: **expand** (add the new thing, keep the old one working), then **contract** (remove the old thing once no running version uses it).

- **Drop a column**: stop reading and writing it in release N, then drop it in release N+1.
- **Rename a column**: add the new column, write to both and copy the data in release N; switch reads to the new column; drop the old one later.
- **Make a column required**: fill the NULLs first, in the same migration:

  ```csharp
  migrationBuilder.Sql("UPDATE Customers SET Country = 'unknown' WHERE Country IS NULL");
  migrationBuilder.AlterColumn<string>(name: "Country", table: "Customers", nullable: false, oldNullable: true);
  ```

- **Index a large table**: build it without blocking writes.

  ```csharp
  migrationBuilder.CreateIndex(name: "IX_Orders_CreatedAt", table: "Orders", column: "CreatedAt")
      .Annotation("SqlServer:Online", true);   // PostgreSQL: .Annotation("Npgsql:CreatedConcurrently", true)
  ```

## Accepting a risk

When an operation is intended, say so on the migration, with the reason. Accepted findings stay in reports for reviewers, but never fail a check. The analyzer honors the attribute too.

```csharp
[AllowUnsafeMigration("JOIST2002", "Email moved to the Contacts table in release 4.2; no deployed version reads it")]
public partial class RemoveLegacyEmail : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropColumn(name: "Email", table: "Customers");
}
```

For migrations you can't edit, use options instead:

```csharp
var options = new MigrationSafetyOptions()
    .Allow("RemoveLegacyEmail", "JOIST2002", "Email moved to Contacts in 4.2");
options.DisabledRules.Add("JOIST2012");
options.Severities["JOIST2008"] = MigrationSeverity.Error;
```

In the IDE, the usual tools work as well: `#pragma warning disable JOIST2002`, or `dotnet_diagnostic.JOIST2002.severity` in `.editorconfig`. The analyzer reports every rule as a warning so an intended drop doesn't break the build; raise rules to `error` in `.editorconfig` if you want that.

## Analyzer and runtime checks

The analyzer reads the `MigrationBuilder` calls as written, and works out the provider from your project's references. The runtime checks read the migration operations themselves, with the provider of your `DbContext`, so they are the more precise of the two. Use the analyzer for fast feedback while you write a migration, and the test or startup check as the gate.

The static checks (`Check`, `AssertSafe`, the analyzer) treat each migration as if the ones before it were deployed. A migration that changes a table created by an earlier, not yet deployed migration can be reported even though it is safe. Accept it, or move the baseline once the earlier one ships.
