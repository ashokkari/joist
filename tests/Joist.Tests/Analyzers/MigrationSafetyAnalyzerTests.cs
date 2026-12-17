using Joist.EntityFrameworkCore.Migrations.Analyzers;
using Microsoft.CodeAnalysis;

namespace Joist.Tests.Analyzers;

public class MigrationSafetyAnalyzerTests
{
    private static readonly MetadataReference s_sqlServer = AnalyzerHarness.FakeAssembly("Microsoft.EntityFrameworkCore.SqlServer");
    private static readonly MetadataReference s_runtime = MetadataReference.CreateFromFile(typeof(Joist.EntityFrameworkCore.Migrations.MigrationSafety).Assembly.Location);

    private static Task<IReadOnlyList<Diagnostic>> Analyze(string up, string attributes = "", string id = "20260401000000_Change", bool sqlServer = true, IReadOnlyDictionary<string, string>? properties = null) =>
        AnalyzerHarness.AnalyzeAsync(new MigrationSafetyAnalyzer(), $$"""
            using Microsoft.EntityFrameworkCore.Migrations;
            using Joist.EntityFrameworkCore.Migrations;

            namespace Shop.Migrations
            {
                {{attributes}}
                [Migration("{{id}}")]
                public partial class Change : Migration
                {
                    protected override void Up(MigrationBuilder migrationBuilder)
                    {
                        {{up}}
                    }

                    protected override void Down(MigrationBuilder migrationBuilder)
                    {
                        migrationBuilder.DropTable(name: "Anything");
                    }
                }
            }

            public static class Program { public static void Main() { } }
            """, sqlServer ? [s_sqlServer, s_runtime] : [s_runtime], buildProperties: properties);

    [Fact]
    public async Task Scaffolded_style_risky_operations_are_reported_in_Up_only()
    {
        var diagnostics = await Analyze("""
            migrationBuilder.DropTable(name: "Invoices");
            migrationBuilder.DropColumn(name: "Fax", table: "Customers");
            migrationBuilder.DropColumn(name: "Pager", table: "Customers");
            migrationBuilder.RenameColumn(name: "Name", table: "Customers", newName: "FullName");
            migrationBuilder.RenameTable(name: "Customers", newName: "Clients");
            """);

        Assert.Equal(["JOIST2001", "JOIST2002", "JOIST2002", "JOIST2003", "JOIST2004"], diagnostics.Ids());
        Assert.Contains(diagnostics, d => d.GetMessage() == "Column 'Customers.Fax' is dropped, and its data is deleted. The app version still running during a deploy may read it: stop using the column in one release, and drop it in a later one.");
        Assert.All(diagnostics, d => Assert.Equal(DiagnosticSeverity.Warning, d.Severity));
    }

    [Fact]
    public async Task Operations_on_tables_created_in_the_same_migration_are_safe()
    {
        var diagnostics = await Analyze("""
            migrationBuilder.CreateTable(name: "Coupons", columns: table => new { Id = table.Column<int>(nullable: false) });
            migrationBuilder.CreateIndex(name: "IX_Coupons_Code", table: "Coupons", column: "Code", unique: true);
            migrationBuilder.AddColumn<string>(name: "Code", table: "Coupons", nullable: false, defaultValue: "");
            migrationBuilder.DropColumn(name: "Old", table: "Coupons");
            """);

        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task JOIST2005_make_required_and_JOIST2007_lossy_change()
    {
        var diagnostics = await Analyze("""
            migrationBuilder.AlterColumn<string>(
                name: "Name",
                table: "Customers",
                type: "nvarchar(50)",
                maxLength: 50,
                nullable: false,
                defaultValue: "",
                oldClrType: typeof(string),
                oldType: "nvarchar(200)",
                oldMaxLength: 200,
                oldNullable: true);
            migrationBuilder.AlterColumn<long>(name: "Count", table: "Customers", type: "bigint", nullable: false, oldClrType: typeof(int), oldType: "int");
            """);

        Assert.Equal(["JOIST2005", "JOIST2007"], diagnostics.Ids());
        Assert.Contains(diagnostics, d => d.GetMessage().Contains("changes from nvarchar(200) to nvarchar(50)"));
    }

    [Fact]
    public async Task JOIST2005_is_quiet_when_SQL_fills_the_column_first()
    {
        var diagnostics = await Analyze("""
            migrationBuilder.Sql("UPDATE Customers SET Name = '' WHERE Name IS NULL");
            migrationBuilder.AlterColumn<string>(name: "Name", table: "Customers", nullable: false, oldNullable: true);
            """);

        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task JOIST2006_placeholder_defaults_as_EF_Core_scaffolds_them()
    {
        var diagnostics = await Analyze("""
            migrationBuilder.AddColumn<DateTime>(name: "CreatedAt", table: "Orders", type: "datetime2", nullable: false, defaultValue: new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified));
            migrationBuilder.AddColumn<Guid>(name: "Token", table: "Orders", nullable: false, defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));
            migrationBuilder.AddColumn<string>(name: "Code", table: "Orders", nullable: false, defaultValue: "");
            migrationBuilder.AddColumn<string>(name: "Region", table: "Orders", nullable: false);
            migrationBuilder.AddColumn<int>(name: "Count", table: "Orders", nullable: false, defaultValue: 0);
            migrationBuilder.AddColumn<bool>(name: "IsArchived", table: "Orders", nullable: false, defaultValue: false);
            migrationBuilder.AddColumn<string>(name: "Status", table: "Orders", nullable: false, defaultValue: "pending");
            migrationBuilder.AddColumn<DateTime>(name: "UpdatedAt", table: "Orders", nullable: false, defaultValueSql: "SYSUTCDATETIME()");
            """);

        Assert.Equal(Enumerable.Repeat("JOIST2006", 4), diagnostics.Ids());
    }

    [Fact]
    public async Task JOIST2008_and_JOIST2009_indexes_on_existing_tables()
    {
        var diagnostics = await Analyze("""
            migrationBuilder.CreateIndex(name: "IX_Orders_Date", table: "Orders", column: "Date");
            migrationBuilder.CreateIndex(name: "IX_Orders_Number", table: "Orders", column: "Number", unique: true)
                .Annotation("SqlServer:Online", true);
            migrationBuilder.AddUniqueConstraint(name: "AK_Orders_Code", table: "Orders", column: "Code");
            """);

        Assert.Equal(["JOIST2008", "JOIST2009", "JOIST2009"], diagnostics.Ids());
        Assert.Contains(diagnostics, d => d.Id == "JOIST2008" && d.GetMessage().Contains("IX_Orders_Date"));
    }

    [Fact]
    public async Task JOIST2008_needs_a_known_provider()
    {
        var diagnostics = await Analyze("""migrationBuilder.CreateIndex(name: "IX_Orders_Date", table: "Orders", column: "Date");""", sqlServer: false);

        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task JOIST2010_destructive_SQL_and_JOIST2011_possible_rename()
    {
        var diagnostics = await Analyze("""
            migrationBuilder.Sql("TRUNCATE TABLE AuditLog");
            migrationBuilder.Sql("DELETE FROM Sessions WHERE ExpiresAt < SYSUTCDATETIME()");
            migrationBuilder.DropColumn(name: "Surname", table: "People");
            migrationBuilder.AddColumn<string>(name: "LastName", table: "People", nullable: true);
            """);

        Assert.Equal(["JOIST2010", "JOIST2011"], diagnostics.Ids());
    }

    [Fact]
    public async Task AllowUnsafeMigration_and_pragmas_suppress_findings()
    {
        var allowed = await Analyze(
            """migrationBuilder.DropTable(name: "OldLogs"); migrationBuilder.DropColumn(name: "Fax", table: "Customers");""",
            attributes: """[AllowUnsafeMigration("JOIST2001", "Archived in 3.1")]""");
        var pragma = await Analyze("""
            #pragma warning disable JOIST2001
            migrationBuilder.DropTable(name: "OldLogs");
            #pragma warning restore JOIST2001
            """);

        Assert.Equal(["JOIST2002"], allowed.Ids());
        Assert.DoesNotContain(pragma, d => !d.IsSuppressed);
    }

    [Fact]
    public async Task Baseline_build_property_skips_migrations_already_in_production()
    {
        const string up = """migrationBuilder.DropTable(name: "Invoices");""";

        Assert.Empty(await Analyze(up, id: "20260401000000_Change", properties: new Dictionary<string, string> { ["JoistMigrationBaseline"] = "20260401000000_Change" }));
        Assert.Empty(await Analyze(up, id: "20260301000000_Old", properties: new Dictionary<string, string> { ["JoistMigrationBaseline"] = "20260401000000" }));
        Assert.Single(await Analyze(up, id: "20260501000000_New", properties: new Dictionary<string, string> { ["JoistMigrationBaseline"] = "20260401000000_Change" }));
    }

    [Fact]
    public async Task Code_outside_migrations_is_ignored()
    {
        var diagnostics = await AnalyzerHarness.AnalyzeAsync(new MigrationSafetyAnalyzer(), """
            using Microsoft.EntityFrameworkCore.Migrations;
            public static class Program
            {
                public static void Main()
                {
                    var builder = new MigrationBuilder("Microsoft.EntityFrameworkCore.SqlServer");
                    builder.DropTable(name: "Invoices");
                }
            }
            """);

        Assert.Empty(diagnostics);
    }
}
