using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace Joist.EntityFrameworkCore.Migrations;

/// <summary>Applies the rules to the operations of one migration.</summary>
internal static class MigrationOperationChecker
{
    /// <param name="migrationId">The migration the operations belong to.</param>
    /// <param name="operations">Its Up operations.</param>
    /// <param name="provider">The EF Core provider name, which decides provider-specific rules.</param>
    /// <param name="newTables">
    /// Tables created by migrations checked earlier in the same batch. They hold no data yet, so most
    /// rules don't apply to them. Tables this migration creates are added.
    /// </param>
    public static IEnumerable<(MigrationRule Rule, string? Table, string? Column, string Message)> Check(
        IReadOnlyList<MigrationOperation> operations, string? provider, ISet<string> newTables)
    {
        foreach (var create in operations.OfType<CreateTableOperation>())
        {
            newTables.Add(Key(create.Schema, create.Name));
        }

        bool IsNew(string? schema, string table) => newTables.Contains(Key(schema, table));

        // A table with exactly one dropped and one added column is probably a rename EF Core missed.
        var renames = operations.OfType<DropColumnOperation>().Where(d => !IsNew(d.Schema, d.Table))
            .GroupBy(d => Key(d.Schema, d.Table))
            .Select(g => (Drops: g.ToList(), Adds: operations.OfType<AddColumnOperation>().Where(a => Key(a.Schema, a.Table) == g.Key).ToList()))
            .Where(x => x.Drops.Count == 1 && x.Adds.Count == 1)
            .ToDictionary(x => (MigrationOperation)x.Drops[0], x => x.Adds[0]);

        var online = MigrationRules.OnlineIndexAnnotation(provider);
        var dataFixed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var operation in operations)
        {
            switch (operation)
            {
                case SqlOperation sql:
                    var destructive = DestructiveSql.Describe(sql.Sql);
                    if (destructive is not null)
                    {
                        yield return (MigrationRules.DestructiveSql, null, null, MigrationRules.DestructiveSql.Format(destructive));
                    }

                    // SQL earlier in the migration may fill NULLs before a column becomes required.
                    dataFixed.Add("*");
                    break;

                case UpdateDataOperation update:
                    dataFixed.Add(Key(update.Schema, update.Table));
                    break;

                case DropTableOperation drop when !IsNew(drop.Schema, drop.Name):
                    yield return (MigrationRules.DropTable, Key(drop.Schema, drop.Name), null, MigrationRules.DropTable.Format(Key(drop.Schema, drop.Name)));
                    break;

                case DropColumnOperation drop when !IsNew(drop.Schema, drop.Table):
                    var table = Key(drop.Schema, drop.Table);
                    yield return renames.TryGetValue(drop, out var added)
                        ? (MigrationRules.DropAndAdd, table, drop.Name, MigrationRules.DropAndAdd.Format(table, drop.Name, added.Name))
                        : (MigrationRules.DropColumn, table, drop.Name, MigrationRules.DropColumn.Format(table, drop.Name));
                    break;

                case RenameColumnOperation rename when !IsNew(rename.Schema, rename.Table):
                    yield return (MigrationRules.RenameColumn, Key(rename.Schema, rename.Table), rename.Name,
                        MigrationRules.RenameColumn.Format(Key(rename.Schema, rename.Table), rename.Name, rename.NewName));
                    break;

                case RenameTableOperation rename when !IsNew(rename.Schema, rename.Name):
                    yield return (MigrationRules.RenameTable, Key(rename.Schema, rename.Name), null,
                        MigrationRules.RenameTable.Format(Key(rename.Schema, rename.Name), Key(rename.NewSchema ?? rename.Schema, rename.NewName ?? rename.Name)));
                    break;

                case AlterColumnOperation alter when !IsNew(alter.Schema, alter.Table):
                    var altered = Key(alter.Schema, alter.Table);
                    if (!alter.IsNullable && alter.OldColumn.IsNullable && !dataFixed.Contains("*") && !dataFixed.Contains(altered)
                        && alter.DefaultValueSql is null && alter.ComputedColumnSql is null)
                    {
                        yield return (MigrationRules.MakeRequired, altered, alter.Name, MigrationRules.MakeRequired.Format(altered, alter.Name));
                    }

                    var old = alter.OldColumn;
                    if (ColumnTypes.IsLossy(old.ColumnType, alter.ColumnType, old.ClrType?.Name, alter.ClrType?.Name, old.MaxLength, alter.MaxLength)
                        || Smaller(alter.Precision, old.Precision) || Smaller(alter.Scale, old.Scale))
                    {
                        yield return (MigrationRules.LossyTypeChange, altered, alter.Name, MigrationRules.LossyTypeChange.Format(altered, alter.Name,
                            ColumnTypes.Describe(old.ColumnType, old.ClrType?.Name, old.MaxLength),
                            ColumnTypes.Describe(alter.ColumnType, alter.ClrType?.Name, alter.MaxLength)));
                    }

                    break;

                case AddColumnOperation add when !IsNew(add.Schema, add.Table) && !add.IsNullable
                    && add.DefaultValueSql is null && add.ComputedColumnSql is null:
                    var placeholder = Placeholder(add.DefaultValue, add.ClrType);
                    if (placeholder is not null)
                    {
                        yield return (MigrationRules.PlaceholderDefault, Key(add.Schema, add.Table), add.Name,
                            MigrationRules.PlaceholderDefault.Format(Key(add.Schema, add.Table), add.Name, placeholder));
                    }

                    break;

                case CreateIndexOperation index when !IsNew(index.Schema, index.Table):
                    var indexed = Key(index.Schema, index.Table);
                    if (online is { } annotation && index[annotation.Annotation] is not true)
                    {
                        yield return (MigrationRules.BlockingIndex, indexed, null,
                            MigrationRules.BlockingIndex.Format(index.Name, indexed, annotation.How, annotation.Annotation));
                    }

                    if (index.IsUnique)
                    {
                        yield return (MigrationRules.UniqueOnExistingData, indexed, null, MigrationRules.UniqueOnExistingData.Format("index", index.Name, indexed));
                    }

                    break;

                case AddUniqueConstraintOperation unique when !IsNew(unique.Schema, unique.Table):
                    yield return (MigrationRules.UniqueOnExistingData, Key(unique.Schema, unique.Table), null,
                        MigrationRules.UniqueOnExistingData.Format("constraint", unique.Name, Key(unique.Schema, unique.Table)));
                    break;
            }

            if (provider == MigrationRules.Sqlite && SqliteRebuild(operation) is { } rebuild && !IsNew(rebuild.Schema, rebuild.Table))
            {
                yield return (MigrationRules.SqliteRebuild, Key(rebuild.Schema, rebuild.Table), null,
                    MigrationRules.SqliteRebuild.Format(rebuild.What, Key(rebuild.Schema, rebuild.Table)));
            }
        }
    }

    internal static string Key(string? schema, string table) => string.IsNullOrEmpty(schema) ? table : schema + "." + table;

    private static bool Smaller(int? value, int? old) => value is not null && old is not null && value < old;

    /// <summary>
    /// Describes the value existing rows get when it is a placeholder rather than a real value: no
    /// default at all, an empty string, the year 1 or an empty GUID. Zero and false are often meant.
    /// </summary>
    private static string? Placeholder(object? value, Type clrType) => value switch
    {
        null => "without a default, so the migration fails if the table has rows (or each row gets the database's own placeholder value)",
        "" => "with an empty string as the value for every existing row",
        DateTime d when d == DateTime.MinValue => "with 0001-01-01 as the value for every existing row",
        DateTimeOffset d when d == DateTimeOffset.MinValue => "with 0001-01-01 as the value for every existing row",
        DateOnly d when d == DateOnly.MinValue => "with 0001-01-01 as the value for every existing row",
        Guid g when g == Guid.Empty => "with an empty GUID as the value for every existing row",
        _ => null,
    };

    private static (string? Schema, string Table, string What)? SqliteRebuild(MigrationOperation operation) => operation switch
    {
        AlterColumnOperation o => (o.Schema, o.Table, $"alter column '{o.Name}'"),
        AddForeignKeyOperation o => (o.Schema, o.Table, $"add foreign key '{o.Name}'"),
        DropForeignKeyOperation o => (o.Schema, o.Table, $"drop foreign key '{o.Name}'"),
        AddPrimaryKeyOperation o => (o.Schema, o.Table, "add a primary key"),
        DropPrimaryKeyOperation o => (o.Schema, o.Table, "drop a primary key"),
        AddUniqueConstraintOperation o => (o.Schema, o.Table, $"add unique constraint '{o.Name}'"),
        DropUniqueConstraintOperation o => (o.Schema, o.Table, $"drop unique constraint '{o.Name}'"),
        AddCheckConstraintOperation o => (o.Schema, o.Table, $"add check constraint '{o.Name}'"),
        DropCheckConstraintOperation o => (o.Schema, o.Table, $"drop check constraint '{o.Name}'"),
        _ => null,
    };
}
