using Joist.EntityFrameworkCore.Migrations;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Joist.Tests.Migrations;

/// <summary>A context with hand-written migrations: one safe, one with a warning, one that drops a table.</summary>
public sealed class ShopContext(DbContextOptions<ShopContext> options) : DbContext(options)
{
    public static ShopContext Create(SqliteConnection connection) =>
        new(new DbContextOptionsBuilder<ShopContext>().UseSqlite(connection).Options);
}

[DbContext(typeof(ShopContext))]
[Migration("20260101000000_CreateShop")]
public sealed class CreateShop : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "Customers",
            columns: table => new
            {
                Id = table.Column<int>(nullable: false).Annotation("Sqlite:Autoincrement", true),
                Name = table.Column<string>(nullable: true),
                Email = table.Column<string>(nullable: true),
            },
            constraints: table => table.PrimaryKey("PK_Customers", x => x.Id));
        migrationBuilder.CreateTable(name: "LegacyNotes", columns: table => new { Id = table.Column<int>(nullable: false), Text = table.Column<string>(nullable: true) });

        // Changes to a table created in the same migration hold no data, so they are safe.
        migrationBuilder.CreateIndex(name: "IX_Customers_Email", table: "Customers", column: "Email", unique: true);
        migrationBuilder.AddColumn<DateTime>(name: "CreatedAt", table: "Customers", nullable: false, defaultValue: new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified));
    }
}

[DbContext(typeof(ShopContext))]
[Migration("20260201000000_AddPhone")]
public sealed class AddPhone : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(name: "Phone", table: "Customers", nullable: true);
        migrationBuilder.CreateIndex(name: "IX_Customers_Phone", table: "Customers", column: "Phone", unique: true);
    }
}

[DbContext(typeof(ShopContext))]
[Migration("20260301000000_DropLegacyNotes")]
public sealed class DropLegacyNotes : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable(name: "LegacyNotes");
}

/// <summary>A context whose only risky migration is accepted with the attribute.</summary>
public sealed class ArchiveContext(DbContextOptions<ArchiveContext> options) : DbContext(options)
{
    public static ArchiveContext Create(SqliteConnection connection) =>
        new(new DbContextOptionsBuilder<ArchiveContext>().UseSqlite(connection).Options);
}

[DbContext(typeof(ArchiveContext))]
[Migration("20260101000000_CreateArchive")]
public sealed class CreateArchive : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(name: "Logs", columns: table => new { Id = table.Column<int>(nullable: false), Text = table.Column<string>(nullable: true) });
        migrationBuilder.CreateTable(name: "OldLogs", columns: table => new { Id = table.Column<int>(nullable: false) });
    }
}

[DbContext(typeof(ArchiveContext))]
[Migration("20260201000000_DropOldLogs")]
[AllowUnsafeMigration("JOIST2001", "OldLogs was emptied and archived to cold storage in release 3.1")]
public sealed class DropOldLogs : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable(name: "OldLogs");
}
