using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Joist.Tests.Analyzers;

/// <summary>Compiles source against the framework and packages the tests run with, and runs an analyzer.</summary>
internal static class AnalyzerHarness
{
    private static readonly Lazy<ImmutableArray<MetadataReference>> s_references = new(() =>
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
            .ToImmutableArray());

    private const string WebUsings = """
        global using System;
        global using System.Collections.Generic;
        global using System.Linq;
        global using System.Threading;
        global using System.Threading.Tasks;
        global using Microsoft.AspNetCore.Builder;
        global using Microsoft.AspNetCore.Hosting;
        global using Microsoft.AspNetCore.Http;
        global using Microsoft.AspNetCore.Routing;
        global using Microsoft.Extensions.Configuration;
        global using Microsoft.Extensions.DependencyInjection;
        global using Microsoft.Extensions.Hosting;
        global using Microsoft.Extensions.Logging;
        """;

    public static CSharpCompilation Compile(string source, IEnumerable<MetadataReference>? extra = null, OutputKind kind = OutputKind.ConsoleApplication, string name = "App") =>
        CSharpCompilation.Create(
            name,
            [CSharpSyntaxTree.ParseText(WebUsings, path: "Usings.cs"), CSharpSyntaxTree.ParseText(source, path: "Program.cs")],
            s_references.Value.AddRange(extra ?? []),
            new CSharpCompilationOptions(kind, nullableContextOptions: NullableContextOptions.Enable));

    public static async Task<IReadOnlyList<Diagnostic>> AnalyzeAsync(DiagnosticAnalyzer analyzer, string source, IEnumerable<MetadataReference>? extra = null, bool enableAll = false,
        IReadOnlyDictionary<string, string>? buildProperties = null)
    {
        var compilation = Compile(source, extra);
        var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        Assert.True(errors.Count == 0, "The test source doesn't compile:\n" + string.Join("\n", errors));

        var options = compilation.Options;
        if (enableAll)
        {
            options = options.WithSpecificDiagnosticOptions(analyzer.SupportedDiagnostics.ToDictionary(d => d.Id, _ => ReportDiagnostic.Warn));
        }

        var analyzerOptions = new AnalyzerOptions([], new GlobalOptionsProvider(buildProperties ?? new Dictionary<string, string>()));
        return await compilation.WithOptions(options).WithAnalyzers([analyzer], analyzerOptions).GetAnalyzerDiagnosticsAsync();
    }

    /// <summary>A reference to a stand-in assembly with the given name, such as a database provider.</summary>
    public static MetadataReference FakeAssembly(string name)
    {
        var compilation = CSharpCompilation.Create(name, [CSharpSyntaxTree.ParseText("namespace Fake { public class Marker { } }")],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)], new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        return compilation.ToMetadataReference();
    }

    private sealed class GlobalOptionsProvider(IReadOnlyDictionary<string, string> properties) : AnalyzerConfigOptionsProvider
    {
        private readonly Options _global = new(properties.ToDictionary(p => "build_property." + p.Key, p => p.Value));

        public override AnalyzerConfigOptions GlobalOptions => _global;

        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => Options.Empty;

        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => Options.Empty;

        private sealed class Options(Dictionary<string, string> values) : AnalyzerConfigOptions
        {
            public static readonly Options Empty = new([]);

            public override bool TryGetValue(string key, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? value) => values.TryGetValue(key, out value);
        }
    }

    public static string[] Ids(this IEnumerable<Diagnostic> diagnostics) => diagnostics.Select(d => d.Id).Order().ToArray();
}
