using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Joist.EntityFrameworkCore.Migrations.Analyzers;

/// <summary>
/// Reports risky operations in the <c>Up</c> method of EF Core migrations, as they are written. It
/// reads the MigrationBuilder calls, so it sees what the scaffolded code says: the runtime checks of
/// Joist.EntityFrameworkCore.Migrations see the operations themselves and cover a few more cases.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class MigrationSafetyAnalyzer : DiagnosticAnalyzer
{
    private const string Category = "Joist.Migrations";

    private static readonly ImmutableDictionary<string, DiagnosticDescriptor> s_descriptors = MigrationRules.All
        .Where(r => r != MigrationRules.SqliteRebuild)
        .ToImmutableDictionary(r => r.Id, r => new DiagnosticDescriptor(
            r.Id,
            r.Title,
            "{0}",
            Category,
            // Errors are warnings in the build: an intended drop shouldn't break it. Escalate in .editorconfig.
            r.Severity == 0 ? DiagnosticSeverity.Info : DiagnosticSeverity.Warning,
            isEnabledByDefault: true,
            helpLinkUri: r.HelpUri));

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = s_descriptors.Values.OrderBy(d => d.Id).ToImmutableArray();

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        // Scaffolded migrations can look generated; they are exactly the code to check.
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.Analyze | GeneratedCodeAnalysisFlags.ReportDiagnostics);
        context.RegisterCompilationStartAction(start =>
        {
            var migrationType = start.Compilation.GetTypeByMetadataName("Microsoft.EntityFrameworkCore.Migrations.Migration");
            var builderType = start.Compilation.GetTypeByMetadataName("Microsoft.EntityFrameworkCore.Migrations.MigrationBuilder");
            if (migrationType is null || builderType is null)
            {
                return;
            }

            var providers = start.Compilation.ReferencedAssemblyNames.Select(a => a.Name)
                .Where(n => n is MigrationRules.SqlServer or MigrationRules.Npgsql).ToList();
            var online = providers.Count == 1 ? MigrationRules.OnlineIndexAnnotation(providers[0]) : null;

            start.Options.AnalyzerConfigOptionsProvider.GlobalOptions.TryGetValue("build_property.JoistMigrationBaseline", out var baseline);

            start.RegisterOperationBlockStartAction(block =>
            {
                if (block.OwningSymbol is not IMethodSymbol { Name: "Up", IsOverride: true, Parameters.Length: 1 } method
                    || !DerivesFrom(method.ContainingType, migrationType)
                    || IsBaselined(method.ContainingType, baseline))
                {
                    return;
                }

                var calls = new ConcurrentBag<IInvocationOperation>();
                block.RegisterOperationAction(op =>
                {
                    var call = (IInvocationOperation)op.Operation;
                    if (SymbolEqualityComparer.Default.Equals(call.TargetMethod.ContainingType, builderType))
                    {
                        calls.Add(call);
                    }
                }, OperationKind.Invocation);

                block.RegisterOperationBlockEndAction(end =>
                {
                    var allowed = AllowedRules(method.ContainingType);
                    foreach (var (rule, location, message) in Analyze(calls.OrderBy(c => c.Syntax.SpanStart).ToList(), online))
                    {
                        if (!allowed.Contains(rule.Id))
                        {
                            end.ReportDiagnostic(Diagnostic.Create(s_descriptors[rule.Id], location, message));
                        }
                    }
                });
            });
        });
    }

    private static IEnumerable<(MigrationRule Rule, Location Location, string Message)> Analyze(List<IInvocationOperation> calls, (string Annotation, string How)? online)
    {
        string? Text(IInvocationOperation call, string parameter) => Argument(call, parameter)?.ConstantValue is { HasValue: true, Value: string s } ? s : null;
        string Table(IInvocationOperation call, string parameter = "table")
        {
            var schema = Text(call, "schema");
            var table = Text(call, parameter) ?? "?";
            return string.IsNullOrEmpty(schema) ? table : schema + "." + table;
        }

        var newTables = new HashSet<string>(calls.Where(c => c.TargetMethod.Name == "CreateTable").Select(c => Table(c, "name")), StringComparer.OrdinalIgnoreCase);
        var drops = calls.Where(c => c.TargetMethod.Name == "DropColumn" && !newTables.Contains(Table(c))).ToList();
        var adds = calls.Where(c => c.TargetMethod.Name == "AddColumn").ToList();
        var dataFixed = false;

        foreach (var call in calls)
        {
            var location = call.Syntax.GetLocation();
            switch (call.TargetMethod.Name)
            {
                case "Sql":
                    dataFixed = true;
                    var sql = Text(call, "sql");
                    var destructive = sql is null ? null : DestructiveSql.Describe(sql);
                    if (destructive is not null)
                    {
                        yield return (MigrationRules.DestructiveSql, location, MigrationRules.DestructiveSql.Format(destructive));
                    }

                    break;

                case "UpdateData":
                    dataFixed = true;
                    break;

                case "DropTable" when !newTables.Contains(Table(call, "name")):
                    yield return (MigrationRules.DropTable, location, MigrationRules.DropTable.Format(Table(call, "name")));
                    break;

                case "DropColumn" when !newTables.Contains(Table(call)):
                    var table = Table(call);
                    var sameTableDrops = drops.Count(d => Table(d) == table);
                    var sameTableAdds = adds.Where(a => Table(a) == table).ToList();
                    yield return sameTableDrops == 1 && sameTableAdds.Count == 1
                        ? (MigrationRules.DropAndAdd, location, MigrationRules.DropAndAdd.Format(table, Text(call, "name"), Text(sameTableAdds[0], "name")))
                        : (MigrationRules.DropColumn, location, MigrationRules.DropColumn.Format(table, Text(call, "name")));
                    break;

                case "RenameColumn" when !newTables.Contains(Table(call)):
                    yield return (MigrationRules.RenameColumn, location, MigrationRules.RenameColumn.Format(Table(call), Text(call, "name"), Text(call, "newName")));
                    break;

                case "RenameTable" when !newTables.Contains(Table(call, "name")):
                    yield return (MigrationRules.RenameTable, location, MigrationRules.RenameTable.Format(Table(call, "name"), Text(call, "newName") ?? Text(call, "newSchema")));
                    break;

                case "AlterColumn" when !newTables.Contains(Table(call)):
                    var column = Text(call, "name");
                    if (Bool(call, "nullable") == false && Bool(call, "oldNullable") == true && !dataFixed
                        && Text(call, "defaultValueSql") is null && Text(call, "computedColumnSql") is null)
                    {
                        yield return (MigrationRules.MakeRequired, location, MigrationRules.MakeRequired.Format(Table(call), column));
                    }

                    var newClr = call.TargetMethod.TypeArguments.FirstOrDefault()?.Name;
                    var oldClr = (Argument(call, "oldClrType") as ITypeOfOperation)?.TypeOperand.Name;
                    var newLength = Int(call, "maxLength");
                    var oldLength = Int(call, "oldMaxLength");
                    if (ColumnTypes.IsLossy(Text(call, "oldType"), Text(call, "type"), oldClr ?? newClr, newClr, oldLength, newLength)
                        || Int(call, "precision") < Int(call, "oldPrecision") || Int(call, "scale") < Int(call, "oldScale"))
                    {
                        yield return (MigrationRules.LossyTypeChange, location, MigrationRules.LossyTypeChange.Format(Table(call), column,
                            ColumnTypes.Describe(Text(call, "oldType"), oldClr ?? newClr, oldLength),
                            ColumnTypes.Describe(Text(call, "type"), newClr, newLength)));
                    }

                    break;

                case "AddColumn" when !newTables.Contains(Table(call)) && Bool(call, "nullable") == false
                    && Text(call, "defaultValueSql") is null && Text(call, "computedColumnSql") is null:
                    var placeholder = Placeholder(Argument(call, "defaultValue"));
                    if (placeholder is not null)
                    {
                        yield return (MigrationRules.PlaceholderDefault, location, MigrationRules.PlaceholderDefault.Format(Table(call), Text(call, "name"), placeholder));
                    }

                    break;

                case "CreateIndex" when !newTables.Contains(Table(call)):
                    if (online is { } annotation && !HasAnnotation(call, annotation.Annotation))
                    {
                        yield return (MigrationRules.BlockingIndex, location, MigrationRules.BlockingIndex.Format(Text(call, "name"), Table(call), annotation.How, annotation.Annotation));
                    }

                    if (Bool(call, "unique") == true)
                    {
                        yield return (MigrationRules.UniqueOnExistingData, location, MigrationRules.UniqueOnExistingData.Format("index", Text(call, "name"), Table(call)));
                    }

                    break;

                case "AddUniqueConstraint" when !newTables.Contains(Table(call)):
                    yield return (MigrationRules.UniqueOnExistingData, location, MigrationRules.UniqueOnExistingData.Format("constraint", Text(call, "name"), Table(call)));
                    break;
            }
        }
    }

    private static IOperation? Argument(IInvocationOperation call, string parameter)
    {
        var value = call.Arguments.FirstOrDefault(a => a.Parameter?.Name == parameter)?.Value;
        while (value is IConversionOperation conversion)
        {
            value = conversion.Operand;
        }

        return value;
    }

    private static bool? Bool(IInvocationOperation call, string parameter) =>
        Argument(call, parameter)?.ConstantValue is { HasValue: true, Value: bool b } ? b : null;

    private static int? Int(IInvocationOperation call, string parameter) =>
        Argument(call, parameter)?.ConstantValue is { HasValue: true, Value: int i } ? i : null;

    /// <summary>The same placeholders as the runtime checks: none, "", the year 1, an empty GUID.</summary>
    private static string? Placeholder(IOperation? value)
    {
        const string Every = " as the value for every existing row";
        switch (value)
        {
            case null:
            case { ConstantValue: { HasValue: true, Value: null } }:
                return "without a default, so the migration fails if the table has rows (or each row gets the database's own placeholder value)";
            case { ConstantValue: { HasValue: true, Value: "" } }:
                return "with an empty string" + Every;
            case IObjectCreationOperation creation when creation.Type?.Name is "DateTime" or "DateTimeOffset" or "DateOnly"
                && creation.Arguments.Length >= 3 && creation.Arguments.Take(3).All(a => a.Value.ConstantValue is { HasValue: true, Value: 1 }):
                return "with 0001-01-01" + Every;
            case IObjectCreationOperation creation when creation.Type?.Name == "Guid"
                && creation.Arguments.Length == 1 && creation.Arguments[0].Value.ConstantValue is { HasValue: true, Value: string g } && g.Trim('0', '-', '{', '}').Length == 0:
                return "with an empty GUID" + Every;
            case IFieldReferenceOperation { Field.Name: "MinValue" or "Empty" } field when field.Field.ContainingType.Name is "DateTime" or "DateTimeOffset" or "DateOnly" or "Guid":
                return (field.Field.ContainingType.Name == "Guid" ? "with an empty GUID" : "with 0001-01-01") + Every;
            default:
                return null;
        }
    }

    private static bool HasAnnotation(IInvocationOperation call, string annotation)
    {
        IOperation current = call;
        while (current.Parent is IInvocationOperation outer && outer.Instance == current)
        {
            if (outer.TargetMethod.Name == "Annotation" && outer.Arguments.Length == 2
                && outer.Arguments[0].Value.ConstantValue is { HasValue: true, Value: string name } && name == annotation
                && Unwrap(outer.Arguments[1].Value).ConstantValue is { HasValue: true, Value: true })
            {
                return true;
            }

            current = outer;
        }

        return false;
    }

    private static IOperation Unwrap(IOperation value) => value is IConversionOperation conversion ? Unwrap(conversion.Operand) : value;

    private static bool DerivesFrom(INamedTypeSymbol? type, INamedTypeSymbol baseType)
    {
        for (var t = type?.BaseType; t is not null; t = t.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(t, baseType))
            {
                return true;
            }
        }

        return false;
    }

    private static string? MigrationId(INamedTypeSymbol type) =>
        type.GetAttributes().FirstOrDefault(a => a.AttributeClass?.Name == "MigrationAttribute")?.ConstructorArguments.FirstOrDefault().Value as string;

    private static bool IsBaselined(INamedTypeSymbol type, string? baseline)
    {
        if (string.IsNullOrWhiteSpace(baseline) || MigrationId(type) is not { } id)
        {
            return false;
        }

        // The baseline is an id such as 20261201093000_AddOrders, or its timestamp; ids sort by time.
        var cut = baseline!.Trim();
        var underscore = cut.IndexOf('_');
        var stamp = underscore > 0 ? cut.Substring(0, underscore) : cut;
        var idUnderscore = id.IndexOf('_');
        var idStamp = idUnderscore > 0 ? id.Substring(0, idUnderscore) : id;
        return string.CompareOrdinal(idStamp, stamp) <= 0;
    }

    private static HashSet<string> AllowedRules(INamedTypeSymbol type) =>
        new(type.GetAttributes()
            .Where(a => a.AttributeClass?.Name == "AllowUnsafeMigrationAttribute" && a.ConstructorArguments.Length >= 1)
            .Select(a => a.ConstructorArguments[0].Value as string)
            .Where(id => id is not null)!, StringComparer.OrdinalIgnoreCase);
}
