// Compiled into both the runtime package and its Roslyn analyzer (netstandard2.0), so the two report
// the same rules with the same words. Keep it free of APIs newer than netstandard2.0.
using System;
using System.Text.RegularExpressions;

namespace Joist.EntityFrameworkCore.Migrations;

internal sealed class MigrationRule
{
    public MigrationRule(string id, string title, int severity, string message)
    {
        Id = id;
        Title = title;
        Severity = severity;
        Message = message;
    }

    public string Id { get; }

    public string Title { get; }

    /// <summary>0 = info, 1 = warning, 2 = error; the values of <c>MigrationSeverity</c>.</summary>
    public int Severity { get; }

    /// <summary>A composite format string; the arguments depend on the rule.</summary>
    public string Message { get; }

    public string HelpUri => "https://github.com/ashokkari/joist/tree/main/src/Joist.EntityFrameworkCore.Migrations#" + Id.ToLowerInvariant();

    public string Format(params object?[] args) => string.Format(Message, args);
}

internal static class MigrationRules
{
    public static readonly MigrationRule DropTable = new(
        "JOIST2001", "Table is dropped", 2,
        "Table '{0}' is dropped, and all of its data is deleted. Check that no running version of the app still uses it, and back up the data first.");

    public static readonly MigrationRule DropColumn = new(
        "JOIST2002", "Column is dropped", 2,
        "Column '{0}.{1}' is dropped, and its data is deleted. The app version still running during a deploy may read it: stop using the column in one release, and drop it in a later one.");

    public static readonly MigrationRule RenameColumn = new(
        "JOIST2003", "Column is renamed", 1,
        "Column '{0}.{1}' is renamed to '{2}'. The app version still running during a deploy uses the old name and fails. Add the new column and copy the data in one release, then drop the old column in a later one.");

    public static readonly MigrationRule RenameTable = new(
        "JOIST2004", "Table is renamed", 1,
        "Table '{0}' is renamed to '{1}'. The app version still running during a deploy uses the old name and fails. Rename in steps (for example, keep a view with the old name for one release), or plan for downtime.");

    public static readonly MigrationRule MakeRequired = new(
        "JOIST2005", "Column becomes required", 2,
        "Column '{0}.{1}' becomes required (NOT NULL), so the migration fails if any row has NULL in it. Fill those rows earlier in this migration, for example with migrationBuilder.Sql(\"UPDATE ... SET {1} = ... WHERE {1} IS NULL\").");

    public static readonly MigrationRule PlaceholderDefault = new(
        "JOIST2006", "Required column added with a placeholder value", 1,
        "Required column '{0}.{1}' is added to an existing table {2}. Give it a real default (defaultValue or defaultValueSql), or add it as nullable, fill it, then make it required.");

    public static readonly MigrationRule LossyTypeChange = new(
        "JOIST2007", "Column type change can lose data", 2,
        "Column '{0}.{1}' changes from {2} to {3}. Existing values can be cut off or fail to convert, and the database may rewrite and lock the whole table. Add a new column, copy and check the data, then switch over.");

    public static readonly MigrationRule BlockingIndex = new(
        "JOIST2008", "Index build blocks writes", 1,
        "Index '{0}' is built on existing table '{1}' as a blocking operation: writes to the table wait until the index is complete, which can take minutes on a large table. Build it {2} by adding .Annotation(\"{3}\", true) to CreateIndex.");

    public static readonly MigrationRule UniqueOnExistingData = new(
        "JOIST2009", "Uniqueness added to existing data", 1,
        "Unique {0} '{1}' is added to existing table '{2}', so the migration fails if existing rows have duplicate values. Check for duplicates and clean them up first.");

    public static readonly MigrationRule DestructiveSql = new(
        "JOIST2010", "SQL deletes data", 2,
        "This SQL {0}. Check that it is intended, and back up the data first.");

    public static readonly MigrationRule DropAndAdd = new(
        "JOIST2011", "Column dropped and another added: possible rename", 2,
        "Column '{0}.{1}' is dropped and column '{0}.{2}' is added in the same migration. If this is a rename that EF Core didn't detect, the data in '{1}' is lost: use migrationBuilder.RenameColumn instead.");

    public static readonly MigrationRule SqliteRebuild = new(
        "JOIST2012", "SQLite rebuilds the table", 0,
        "SQLite can't {0} directly, so EF Core rebuilds table '{1}' by copying every row into a new table. This is slow for large tables: try it on a copy of production data.");

    public static readonly MigrationRule[] All =
    {
        DropTable, DropColumn, RenameColumn, RenameTable, MakeRequired, PlaceholderDefault,
        LossyTypeChange, BlockingIndex, UniqueOnExistingData, DestructiveSql, DropAndAdd, SqliteRebuild,
    };

    public const string SqlServer = "Microsoft.EntityFrameworkCore.SqlServer";
    public const string Npgsql = "Npgsql.EntityFrameworkCore.PostgreSQL";
    public const string Sqlite = "Microsoft.EntityFrameworkCore.Sqlite";

    /// <summary>The annotation that builds an index without blocking writes, or null if the provider has none.</summary>
    public static (string Annotation, string How)? OnlineIndexAnnotation(string? provider) => provider switch
    {
        SqlServer => ("SqlServer:Online", "online"),
        Npgsql => ("Npgsql:CreatedConcurrently", "concurrently"),
        _ => null,
    };
}

/// <summary>Column type comparisons shared by the runtime checks and the analyzer.</summary>
internal static class ColumnTypes
{
    private static readonly string[] s_widening =
    {
        "Byte>Int16", "Byte>Int32", "Byte>Int64", "Int16>Int32", "Int16>Int64", "Int32>Int64",
        "Byte>Decimal", "Int16>Decimal", "Int32>Decimal", "Int64>Decimal", "Single>Double",
        "tinyint>smallint", "tinyint>int", "tinyint>bigint", "smallint>int", "smallint>bigint", "int>bigint",
        "smallint>integer", "integer>bigint", "real>double precision", "real>float", "float4>float8",
        "int2>int4", "int2>int8", "int4>int8", "varchar>nvarchar", "char>nchar", "varchar>text", "character varying>text",
        "date>datetime2", "datetime>datetime2", "datetime2>datetimeoffset",
    };

    /// <summary>
    /// True when a column type change can lose data or fail on existing rows; false when it only widens
    /// the column (a longer string, a bigger integer) or the types aren't known. Store types such as
    /// "nvarchar(50)" decide when both are known; otherwise the maximum lengths and CLR type names do.
    /// </summary>
    public static bool IsLossy(string? oldStore, string? newStore, string? oldClr, string? newClr, int? oldMaxLength, int? newMaxLength)
    {
        if (oldStore is not null && newStore is not null)
        {
            var (oldBase, oldArgs) = Split(oldStore);
            var (newBase, newArgs) = Split(newStore);
            if (oldBase != newBase)
            {
                return !IsWidening(oldBase, newBase);
            }

            if (oldArgs.Length == 0)
            {
                // varchar to varchar(50): PostgreSQL's plain varchar is unlimited.
                return newArgs.Length > 0 && IsUnlimitedWithoutLength(oldBase);
            }

            if (oldBase is "decimal" or "numeric" && oldArgs.Length == 2 && newArgs.Length == 2)
            {
                // Fewer digits before the point, or fewer after it.
                return Size(newArgs[0]) - Size(newArgs[1]) < Size(oldArgs[0]) - Size(oldArgs[1]) || Size(newArgs[1]) < Size(oldArgs[1]);
            }

            for (var i = 0; i < Math.Min(oldArgs.Length, newArgs.Length); i++)
            {
                if (Size(newArgs[i]) < Size(oldArgs[i]))
                {
                    return true;
                }
            }

            return false;
        }

        if (newMaxLength is not null && (oldMaxLength is null || newMaxLength < oldMaxLength))
        {
            return true;
        }

        return oldClr is not null && newClr is not null && Strip(oldClr) != Strip(newClr) && !IsWidening(Strip(oldClr), Strip(newClr));
    }

    public static string Describe(string? store, string? clr, int? maxLength) =>
        store ?? (clr is null ? "its previous type" : Strip(clr) + (maxLength is null ? "" : "(" + maxLength + ")"));

    private static bool IsWidening(string from, string to) => Array.IndexOf(s_widening, from + ">" + to) >= 0;

    private static bool IsUnlimitedWithoutLength(string baseType) => baseType is "varchar" or "character varying" or "bit varying" or "varbit";

    private static (string Base, string[] Args) Split(string store)
    {
        var open = store.IndexOf('(');
        if (open < 0)
        {
            return (store.Trim().ToLowerInvariant(), Array.Empty<string>());
        }

        var close = store.IndexOf(')', open);
        var args = store.Substring(open + 1, (close < 0 ? store.Length : close) - open - 1).Split(',');
        for (var i = 0; i < args.Length; i++)
        {
            args[i] = args[i].Trim().ToLowerInvariant();
        }

        return (store.Substring(0, open).Trim().ToLowerInvariant(), args);
    }

    private static long Size(string arg) => arg == "max" ? int.MaxValue : long.TryParse(arg, out var n) ? n : int.MaxValue;

    private static string Strip(string clr)
    {
        var name = clr.TrimEnd('?');
        var dot = name.LastIndexOf('.');
        return dot >= 0 ? name.Substring(dot + 1) : name;
    }
}

/// <summary>Finds raw SQL that deletes data.</summary>
internal static class DestructiveSql
{
    private static readonly Regex s_comments = new(@"--[^\r\n]*|/\*.*?\*/", RegexOptions.Singleline);
    private static readonly Regex s_strings = new(@"'(?:[^']|'')*'", RegexOptions.Singleline);
    private static readonly Regex s_dropTable = new(@"\bDROP\s+TABLE\s+(?:IF\s+EXISTS\s+)?(?![#@])", RegexOptions.IgnoreCase);
    private static readonly Regex s_dropColumn = new(@"\bDROP\s+COLUMN\b", RegexOptions.IgnoreCase);
    private static readonly Regex s_truncate = new(@"^\s*TRUNCATE\b", RegexOptions.IgnoreCase);
    private static readonly Regex s_delete = new(@"^\s*DELETE\b", RegexOptions.IgnoreCase);
    private static readonly Regex s_where = new(@"\bWHERE\b", RegexOptions.IgnoreCase);

    /// <summary>What the SQL does that deletes data, or null.</summary>
    public static string? Describe(string sql)
    {
        var code = s_strings.Replace(s_comments.Replace(sql, " "), "''");
        foreach (var statement in code.Split(';'))
        {
            if (s_dropTable.IsMatch(statement))
            {
                return "drops a table";
            }

            if (s_dropColumn.IsMatch(statement))
            {
                return "drops a column";
            }

            if (s_truncate.IsMatch(statement))
            {
                return "empties a table (TRUNCATE)";
            }

            if (s_delete.IsMatch(statement) && !s_where.IsMatch(statement))
            {
                return "deletes every row of a table (DELETE without WHERE)";
            }
        }

        return null;
    }
}
