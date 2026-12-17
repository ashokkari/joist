using System.Text.Json;
using Joist.EntityFrameworkCore.Migrations;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Joist.Tests.Migrations;

public sealed class MigrationSafetyTests : IDisposable
{
    private const string SqlServer = "Microsoft.EntityFrameworkCore.SqlServer";
    private const string Npgsql = "Npgsql.EntityFrameworkCore.PostgreSQL";
    private const string Sqlite = "Microsoft.EntityFrameworkCore.Sqlite";

    private readonly SqliteConnection _connection = new("Data Source=:memory:");

    public MigrationSafetyTests() => _connection.Open();

    public void Dispose() => _connection.Dispose();

    private static MigrationSafetyReport Check(Action<MigrationBuilder> build, string provider = SqlServer, MigrationSafetyOptions? options = null)
    {
        var builder = new MigrationBuilder(provider);
        build(builder);
        return MigrationSafety.Check(builder.Operations, provider, options, name: "20260401000000_Test");
    }

    // DatabaseFacade.MigrateAsync(target) needs EF Core 9; IMigrator has it on every version.
    private static Task MigrateTo(DbContext db, string migration) => db.GetService<IMigrator>().MigrateAsync(migration);

    private static string[] Rules(MigrationSafetyReport report) => report.Findings.Select(f => f.RuleId).ToArray();

    [Fact]
    public void Checks_every_migration_of_a_context_without_a_database()
    {
        using var db = ShopContext.Create(_connection);

        var report = MigrationSafety.Check(db);

        Assert.Equal(["20260101000000_CreateShop", "20260201000000_AddPhone", "20260301000000_DropLegacyNotes"], report.Migrations);
        Assert.Equal(Sqlite, report.Provider);
        Assert.Collection(report.Findings,
            f => Assert.Equal(("JOIST2009", "20260201000000_AddPhone", MigrationSeverity.Warning), (f.RuleId, f.MigrationId, f.Severity)),
            f =>
            {
                Assert.Equal(("JOIST2001", "20260301000000_DropLegacyNotes", MigrationSeverity.Error), (f.RuleId, f.MigrationId, f.Severity));
                Assert.Equal(("LegacyNotes", null), (f.Table, f.Column));
                Assert.StartsWith("Table 'LegacyNotes' is dropped", f.Message);
            });
        Assert.False(report.IsSafe());
        Assert.False(report.IsSafe(MigrationSeverity.Warning));
    }

    [Fact]
    public void ThrowIfUnsafe_fails_a_test_with_a_readable_message()
    {
        using var db = ShopContext.Create(_connection);

        var error = Assert.Throws<UnsafeMigrationException>(() => MigrationSafety.AssertSafe(db));

        Assert.Contains("1 unsafe migration operation found", error.Message);
        Assert.Contains("error JOIST2001 20260301000000_DropLegacyNotes: Table 'LegacyNotes' is dropped", error.Message);
        Assert.DoesNotContain("JOIST2009", error.Message);
        Assert.Equal(2, error.Report.Findings.Count);
    }

    [Fact]
    public void Baseline_skips_migrations_already_in_production()
    {
        using var db = ShopContext.Create(_connection);

        var byName = MigrationSafety.Check(db, new() { Baseline = "AddPhone" });
        var byId = MigrationSafety.Check(db, new() { Baseline = "20260301000000_DropLegacyNotes" });

        Assert.Equal(["20260301000000_DropLegacyNotes"], byName.Migrations);
        Assert.Equal(["JOIST2001"], Rules(byName));
        Assert.Empty(byId.Migrations);
        Assert.True(byId.IsSafe(MigrationSeverity.Info));
        Assert.Throws<ArgumentException>(() => MigrationSafety.Check(db, new() { Baseline = "NoSuchMigration" }));
    }

    [Fact]
    public void Risks_can_be_accepted_by_attribute_or_option_and_stay_in_the_report()
    {
        using var archive = ArchiveContext.Create(_connection);
        var attribute = MigrationSafety.Check(archive);

        var finding = Assert.Single(attribute.Findings);
        Assert.Equal("JOIST2001", finding.RuleId);
        Assert.Equal("OldLogs was emptied and archived to cold storage in release 3.1", finding.AllowedReason);
        Assert.True(attribute.IsSafe(MigrationSeverity.Info));

        using var shop = ShopContext.Create(_connection);
        var option = MigrationSafety.Check(shop, new MigrationSafetyOptions().Allow("DropLegacyNotes", "JOIST2001", "Notes moved to the Comments table in 4.2"));
        Assert.True(option.IsSafe());
        Assert.False(option.IsSafe(MigrationSeverity.Warning));
    }

    [Fact]
    public void Rules_can_be_disabled_or_given_another_severity()
    {
        using var db = ShopContext.Create(_connection);
        var options = new MigrationSafetyOptions();
        options.DisabledRules.Add("JOIST2001");
        options.Severities["JOIST2009"] = MigrationSeverity.Error;

        var report = MigrationSafety.Check(db, options);

        var finding = Assert.Single(report.Findings);
        Assert.Equal(("JOIST2009", MigrationSeverity.Error), (finding.RuleId, finding.Severity));
    }

    [Fact]
    public async Task MigrateSafely_applies_nothing_when_a_pending_migration_is_unsafe()
    {
        await using var db = ShopContext.Create(_connection);
        await MigrateTo(db, "20260201000000_AddPhone");

        var error = await Assert.ThrowsAsync<UnsafeMigrationException>(() => db.Database.MigrateSafelyAsync());

        Assert.Contains("JOIST2001", error.Message);
        Assert.Equal(2, (await db.Database.GetAppliedMigrationsAsync()).Count());
    }

    [Fact]
    public async Task MigrateSafely_on_an_empty_database_has_nothing_at_risk()
    {
        await using var db = ShopContext.Create(_connection);

        // Every pending migration runs in this deploy, so LegacyNotes holds no data when it is dropped.
        var report = await db.Database.MigrateSafelyAsync();

        Assert.Empty(report.Findings);
        Assert.Equal(3, (await db.Database.GetAppliedMigrationsAsync()).Count());
    }

    [Fact]
    public async Task MigrateSafely_applies_accepted_migrations_and_checks_only_pending_ones()
    {
        await using var db = ShopContext.Create(_connection);
        await MigrateTo(db, "20260201000000_AddPhone");

        var pending = await db.Database.CheckPendingMigrationsAsync();
        Assert.Equal(["20260301000000_DropLegacyNotes"], pending.Migrations);

        var options = new MigrationSafetyOptions().Allow("DropLegacyNotes", "JOIST2001", "Notes moved to the Comments table in 4.2");
        var applied = await db.Database.MigrateSafelyAsync(options);

        Assert.Equal("Notes moved to the Comments table in 4.2", Assert.Single(applied.Findings).AllowedReason);
        Assert.Equal(3, (await db.Database.GetAppliedMigrationsAsync()).Count());
        Assert.Empty((await db.Database.CheckPendingMigrationsAsync()).Migrations);
    }

    [Fact]
    public async Task MigrateSafely_can_fail_on_warnings()
    {
        await using var db = ShopContext.Create(_connection);
        await MigrateTo(db, "20260101000000_CreateShop");

        var options = new MigrationSafetyOptions { FailOn = MigrationSeverity.Warning }.Allow("DropLegacyNotes", "JOIST2001", "moved");
        var error = await Assert.ThrowsAsync<UnsafeMigrationException>(() => db.Database.MigrateSafelyAsync(options));

        Assert.Contains("JOIST2009", error.Message);
        Assert.Single(await db.Database.GetAppliedMigrationsAsync());
    }

    [Fact]
    public void Checks_a_single_migration_instance()
    {
        var report = MigrationSafety.Check(new DropLegacyNotes(), Sqlite);

        Assert.Equal(["20260301000000_DropLegacyNotes"], report.Migrations);
        Assert.Equal(["JOIST2001"], Rules(report));
    }

    [Fact]
    public void JOIST2001_and_JOIST2002_drops_of_existing_tables_and_columns()
    {
        var report = Check(b =>
        {
            b.DropTable(name: "Invoices", schema: "billing");
            b.DropColumn(name: "Fax", table: "Customers");
            b.DropColumn(name: "Pager", table: "Customers");
            b.CreateTable(name: "Temp", columns: t => new { Id = t.Column<int>() });
            b.DropTable(name: "Temp");
        });

        Assert.Equal(["JOIST2001", "JOIST2002", "JOIST2002"], Rules(report));
        Assert.Equal("billing.Invoices", report.Findings[0].Table);
    }

    [Fact]
    public void JOIST2003_and_JOIST2004_renames()
    {
        var report = Check(b =>
        {
            b.RenameColumn(name: "Name", table: "Customers", newName: "FullName");
            b.RenameTable(name: "Customers", newName: "Clients");
        });

        Assert.Equal(["JOIST2003", "JOIST2004"], Rules(report));
        Assert.Contains("renamed to 'FullName'", report.Findings[0].Message);
        Assert.Contains("renamed to 'Clients'", report.Findings[1].Message);
    }

    [Fact]
    public void JOIST2005_making_a_column_required_unless_data_is_filled_first()
    {
        static void MakeRequired(MigrationBuilder b) =>
            b.AlterColumn<string>(name: "Name", table: "Customers", type: "nvarchar(100)", nullable: false, oldType: "nvarchar(100)", oldNullable: true);

        Assert.Equal(["JOIST2005"], Rules(Check(MakeRequired)));
        Assert.Empty(Check(b =>
        {
            b.Sql("UPDATE Customers SET Name = '' WHERE Name IS NULL");
            MakeRequired(b);
        }).Findings);
        Assert.Empty(Check(b =>
        {
            b.UpdateData(table: "Customers", keyColumn: "Id", keyValue: 1, column: "Name", value: "x");
            MakeRequired(b);
        }).Findings);
    }

    [Fact]
    public void JOIST2006_required_columns_with_placeholder_values()
    {
        var report = Check(b =>
        {
            b.AddColumn<DateTime>(name: "CreatedAt", table: "Orders", nullable: false, defaultValue: new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified));
            b.AddColumn<string>(name: "Code", table: "Orders", nullable: false, defaultValue: "");
            b.AddColumn<Guid>(name: "Token", table: "Orders", nullable: false, defaultValue: Guid.Empty);
            b.AddColumn<string>(name: "Region", table: "Orders", nullable: false);

            // Real values and nullable columns are fine; so are zero and false, which are usually meant.
            b.AddColumn<string>(name: "Status", table: "Orders", nullable: false, defaultValue: "pending");
            b.AddColumn<DateTime>(name: "UpdatedAt", table: "Orders", nullable: false, defaultValueSql: "SYSUTCDATETIME()");
            b.AddColumn<int>(name: "Count", table: "Orders", nullable: false, defaultValue: 0);
            b.AddColumn<bool>(name: "IsArchived", table: "Orders", nullable: false, defaultValue: false);
            b.AddColumn<string>(name: "Notes", table: "Orders", nullable: true);
        });

        Assert.Equal(["JOIST2006", "JOIST2006", "JOIST2006", "JOIST2006"], Rules(report));
        Assert.Contains("0001-01-01", report.Findings[0].Message);
        Assert.Contains("without a default", report.Findings[3].Message);
    }

    [Theory]
    [InlineData("nvarchar(100)", "nvarchar(50)", true)]
    [InlineData("nvarchar(max)", "nvarchar(200)", true)]
    [InlineData("nvarchar(50)", "nvarchar(100)", false)]
    [InlineData("nvarchar(50)", "nvarchar(max)", false)]
    [InlineData("int", "bigint", false)]
    [InlineData("bigint", "int", true)]
    [InlineData("decimal(18,2)", "decimal(18,4)", true)]
    [InlineData("decimal(18,2)", "decimal(20,2)", false)]
    [InlineData("nvarchar(100)", "varchar(100)", true)]
    [InlineData("varchar(100)", "nvarchar(100)", false)]
    [InlineData("datetime2", "date", true)]
    [InlineData("character varying", "character varying(20)", true)]
    public void JOIST2007_lossy_type_changes(string oldType, string newType, bool lossy)
    {
        var report = Check(b => b.AlterColumn<string>(name: "Value", table: "Items", type: newType, nullable: true, oldType: oldType, oldNullable: true));

        Assert.Equal(lossy ? ["JOIST2007"] : [], Rules(report));
        if (lossy)
        {
            Assert.Contains($"changes from {oldType} to {newType}", report.Findings[0].Message);
        }
    }

    [Fact]
    public void JOIST2007_without_store_types_uses_lengths_and_CLR_types()
    {
        var report = Check(b =>
        {
            b.AlterColumn<string>(name: "A", table: "Items", maxLength: 20, nullable: true, oldMaxLength: 50, oldNullable: true);
            b.AlterColumn<string>(name: "B", table: "Items", maxLength: 50, nullable: true, oldMaxLength: 20, oldNullable: true);
            b.AlterColumn<int>(name: "C", table: "Items", nullable: false, oldClrType: typeof(long));
            b.AlterColumn<long>(name: "D", table: "Items", nullable: false, oldClrType: typeof(int));
        }, provider: Npgsql);

        Assert.Equal([("JOIST2007", "A"), ("JOIST2007", "C")], report.Findings.Select(f => (f.RuleId, f.Column)).ToArray());
    }

    [Fact]
    public void JOIST2008_index_builds_that_block_writes_on_SQL_Server_and_PostgreSQL()
    {
        static void Build(MigrationBuilder b, bool online)
        {
            var index = b.CreateIndex(name: "IX_Orders_Date", table: "Orders", column: "Date");
            if (online)
            {
                index.Annotation(b.ActiveProvider == SqlServer ? "SqlServer:Online" : "Npgsql:CreatedConcurrently", true);
            }
        }

        var sqlServer = Check(b => Build(b, online: false));
        Assert.Equal(["JOIST2008"], Rules(sqlServer));
        Assert.Contains("Build it online by adding .Annotation(\"SqlServer:Online\", true)", sqlServer.Findings[0].Message);
        Assert.Empty(Check(b => Build(b, online: true)).Findings);

        var postgres = Check(b => Build(b, online: false), provider: Npgsql);
        Assert.Contains("concurrently", postgres.Findings[0].Message);
        Assert.Empty(Check(b => Build(b, online: true), provider: Npgsql).Findings);

        Assert.Empty(Check(b => Build(b, online: false), provider: Sqlite).Findings);
    }

    [Fact]
    public void JOIST2009_uniqueness_on_existing_data()
    {
        var report = Check(b =>
        {
            b.CreateIndex(name: "IX_Users_Email", table: "Users", column: "Email", unique: true).Annotation("SqlServer:Online", true);
            b.AddUniqueConstraint(name: "AK_Users_Login", table: "Users", column: "Login");
        });

        Assert.Equal(["JOIST2009", "JOIST2009"], Rules(report));
        Assert.Contains("Unique index 'IX_Users_Email'", report.Findings[0].Message);
        Assert.Contains("Unique constraint 'AK_Users_Login'", report.Findings[1].Message);
    }

    [Theory]
    [InlineData("DROP TABLE Customers", "drops a table")]
    [InlineData("drop table if exists dbo.Customers;", "drops a table")]
    [InlineData("ALTER TABLE Customers DROP COLUMN Fax", "drops a column")]
    [InlineData("TRUNCATE TABLE AuditLog", "empties a table (TRUNCATE)")]
    [InlineData("UPDATE x SET y = 1; DELETE FROM Sessions", "deletes every row of a table (DELETE without WHERE)")]
    [InlineData("DELETE FROM Sessions WHERE ExpiresAt < SYSUTCDATETIME()", null)]
    [InlineData("DROP TABLE #staging", null)]
    [InlineData("-- DROP TABLE Customers\nUPDATE Customers SET Name = 'DROP TABLE x'", null)]
    [InlineData("UPDATE Orders SET Total = Subtotal + Tax", null)]
    public void JOIST2010_destructive_SQL(string sql, string? description)
    {
        var report = Check(b => b.Sql(sql));

        if (description is null)
        {
            Assert.Empty(report.Findings);
        }
        else
        {
            Assert.Equal($"This SQL {description}. Check that it is intended, and back up the data first.", Assert.Single(report.Findings).Message);
        }
    }

    [Fact]
    public void JOIST2011_drop_and_add_on_one_table_is_a_possible_rename()
    {
        var report = Check(b =>
        {
            b.DropColumn(name: "Surname", table: "People");
            b.AddColumn<string>(name: "LastName", table: "People", nullable: true);
        });

        var finding = Assert.Single(report.Findings);
        Assert.Equal("JOIST2011", finding.RuleId);
        Assert.Contains("Column 'People.Surname' is dropped and column 'People.LastName' is added", finding.Message);
    }

    [Fact]
    public void JOIST2012_SQLite_table_rebuilds()
    {
        var report = Check(b =>
        {
            b.AlterColumn<string>(name: "Name", table: "Customers", maxLength: 200, nullable: true, oldMaxLength: 100, oldNullable: true);
            b.AddForeignKey(name: "FK_Orders_Customers", table: "Orders", column: "CustomerId", principalTable: "Customers");
        }, provider: Sqlite);

        Assert.Equal(["JOIST2012", "JOIST2012"], Rules(report));
        Assert.All(report.Findings, f => Assert.Equal(MigrationSeverity.Info, f.Severity));
        Assert.Contains("SQLite can't alter column 'Name' directly, so EF Core rebuilds table 'Customers'", report.Findings[0].Message);
    }

    [Fact]
    public async Task Static_checks_assume_earlier_migrations_are_deployed_and_pending_checks_know()
    {
        await using var db = ShopContext.Create(_connection);

        // Statically, AddPhone and DropLegacyNotes change tables that CreateShop may have filled long ago.
        Assert.Equal(["JOIST2009", "JOIST2001"], Rules(MigrationSafety.Check(db)));

        // The database says all three are pending, so the tables are created in the same deploy.
        Assert.Empty((await db.Database.CheckPendingMigrationsAsync()).Findings);

        await MigrateTo(db, "20260101000000_CreateShop");
        Assert.Equal(["JOIST2009", "JOIST2001"], Rules(await db.Database.CheckPendingMigrationsAsync()));
    }

    [Fact]
    public void Markdown_report_lists_open_and_accepted_findings()
    {
        using var db = ShopContext.Create(_connection);
        var report = MigrationSafety.Check(db, new MigrationSafetyOptions().Allow("AddPhone", "JOIST2009", "Phone is new and empty | checked"));

        var markdown = report.ToMarkdown();

        Assert.StartsWith("## Migration safety", markdown);
        Assert.Contains("Checked 3 migrations: 1 error(s), 0 warning(s), 0 info, 1 accepted.", markdown);
        Assert.Contains("| 🔴 Error | [JOIST2001](https://github.com/ashokkari/joist/tree/main/src/Joist.EntityFrameworkCore.Migrations#joist2001) | `20260301000000_DropLegacyNotes` |", markdown);
        Assert.Contains("### Accepted risks", markdown);
        Assert.Contains("Phone is new and empty \\| checked", markdown);
    }

    [Fact]
    public void Json_report_is_machine_readable()
    {
        using var db = ShopContext.Create(_connection);
        using var json = JsonDocument.Parse(MigrationSafety.Check(db).ToJson());

        var root = json.RootElement;
        Assert.False(root.GetProperty("safe").GetBoolean());
        Assert.Equal(Sqlite, root.GetProperty("provider").GetString());
        Assert.Equal(3, root.GetProperty("migrations").GetArrayLength());
        var finding = root.GetProperty("findings")[1];
        Assert.Equal("JOIST2001", finding.GetProperty("ruleId").GetString());
        Assert.Equal("error", finding.GetProperty("severity").GetString());
        Assert.Equal("LegacyNotes", finding.GetProperty("table").GetString());
        Assert.Equal(JsonValueKind.Null, finding.GetProperty("column").ValueKind);
    }

    [Fact]
    public void Sarif_report_has_rules_results_and_suppressions()
    {
        using var archive = ArchiveContext.Create(_connection);
        using var sarif = JsonDocument.Parse(MigrationSafety.Check(archive).ToSarif());

        var run = sarif.RootElement.GetProperty("runs")[0];
        Assert.Equal("2.1.0", sarif.RootElement.GetProperty("version").GetString());
        Assert.Equal(12, run.GetProperty("tool").GetProperty("driver").GetProperty("rules").GetArrayLength());
        var result = Assert.Single(run.GetProperty("results").EnumerateArray());
        Assert.Equal("JOIST2001", result.GetProperty("ruleId").GetString());
        Assert.Equal("error", result.GetProperty("level").GetString());
        Assert.Equal("20260201000000_DropOldLogs", result.GetProperty("locations")[0].GetProperty("logicalLocations")[0].GetProperty("fullyQualifiedName").GetString());
        Assert.Equal("inSource", result.GetProperty("suppressions")[0].GetProperty("kind").GetString());
    }

    [Fact]
    public void Writes_the_GitHub_Actions_job_summary_when_running_in_Actions()
    {
        using var db = ShopContext.Create(_connection);
        var report = MigrationSafety.Check(db);
        var previous = Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY");
        var path = Path.GetTempFileName();
        try
        {
            Environment.SetEnvironmentVariable("GITHUB_STEP_SUMMARY", null);
            Assert.False(report.WriteGitHubStepSummary());

            Environment.SetEnvironmentVariable("GITHUB_STEP_SUMMARY", path);
            Assert.True(report.WriteGitHubStepSummary());
            Assert.Contains("## Migration safety", File.ReadAllText(path));
        }
        finally
        {
            Environment.SetEnvironmentVariable("GITHUB_STEP_SUMMARY", previous);
            File.Delete(path);
        }
    }

    [Fact]
    public void Plain_text_report_for_test_output()
    {
        using var db = ShopContext.Create(_connection);

        var text = MigrationSafety.Check(db, new() { Baseline = "CreateShop" }).ToString();

        Assert.Contains("Checked 2 migrations: 1 error(s), 1 warning(s), 0 info, 0 accepted.", text);
        Assert.Contains("  warning JOIST2009 20260201000000_AddPhone: Unique index 'IX_Customers_Phone'", text);
    }
}
