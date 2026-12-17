using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Joist.AspNetCore.Analyzers;

/// <summary>
/// Finds ASP.NET Core configuration mistakes that break or weaken an app in production. Rules that
/// depend on the whole project only report when every relevant call can be seen: if setup code lives in
/// another project of the solution (such as Aspire's ServiceDefaults), they stay quiet.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ProductionReadinessAnalyzer : DiagnosticAnalyzer
{
    /// <summary>Middleware and endpoint calls that throw at startup unless one of the listed registrations exists.</summary>
    private static readonly (string Call, string[] Registrations, string Needs)[] s_requiredServices =
    [
        ("MapHealthChecks", ["AddHealthChecks"], "services.AddHealthChecks()"),
        ("UseRateLimiter", ["AddRateLimiter"], "services.AddRateLimiter(...)"),
        ("UseOutputCache", ["AddOutputCache"], "services.AddOutputCache()"),
        ("UseResponseCaching", ["AddResponseCaching"], "services.AddResponseCaching()"),
        ("UseResponseCompression", ["AddResponseCompression"], "services.AddResponseCompression()"),
        ("UseSession", ["AddSession"], "services.AddSession()"),
        ("UseRequestTimeouts", ["AddRequestTimeouts"], "services.AddRequestTimeouts()"),
        ("UseCors", ["AddCors", "AddControllers", "AddControllersWithViews", "AddMvc"], "services.AddCors()"),
    ];

    /// <summary>Endpoint settings that need middleware, and the endpoint-level ways to request them.</summary>
    private static readonly (string Middleware, string[] Conventions, string[] Attributes)[] s_requiredMiddleware =
    [
        ("UseRateLimiter", ["RequireRateLimiting"], ["EnableRateLimitingAttribute"]),
        ("UseCors", ["RequireCors"], ["EnableCorsAttribute"]),
        ("UseOutputCache", ["CacheOutput"], ["OutputCacheAttribute"]),
        ("UseRequestTimeouts", ["WithRequestTimeout"], ["RequestTimeoutAttribute"]),
    ];

    private static readonly string[] s_setupTypes =
    [
        "Microsoft.Extensions.DependencyInjection.IServiceCollection",
        "Microsoft.Extensions.Hosting.IHostApplicationBuilder",
        "Microsoft.AspNetCore.Builder.WebApplicationBuilder",
        "Microsoft.Extensions.Hosting.IHostBuilder",
        "Microsoft.AspNetCore.Hosting.IWebHostBuilder",
        "Microsoft.AspNetCore.Builder.IApplicationBuilder",
        "Microsoft.AspNetCore.Builder.WebApplication",
        "Microsoft.AspNetCore.Routing.IEndpointRouteBuilder",
        "Microsoft.Extensions.Hosting.IHost",
    ];

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = ImmutableArray.Create(
        Descriptors.AnyOriginWithCredentials,
        Descriptors.AnyOriginAllowedWithCredentials,
        Descriptors.ForwardedHeadersNotConfigured,
        Descriptors.AuthorizationBeforeAuthentication,
        Descriptors.CorsAfterAuthorization,
        Descriptors.DeveloperExceptionPageUnguarded,
        Descriptors.MissingServices,
        Descriptors.MissingMiddleware,
        Descriptors.InsecureCookie,
        Descriptors.UnlimitedRequestBody,
        Descriptors.AnyProxyTrusted,
        Descriptors.NoHealthChecks,
        Descriptors.NoRateLimiting,
        Descriptors.NoExceptionHandler);

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(start =>
        {
            var applicationBuilder = start.Compilation.GetTypeByMetadataName("Microsoft.AspNetCore.Builder.IApplicationBuilder");
            if (applicationBuilder is null)
            {
                return;
            }

            var setupTypes = s_setupTypes.Select(start.Compilation.GetTypeByMetadataName).Where(t => t is not null).ToImmutableHashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
            var facts = new ProjectFacts();
            start.RegisterOperationBlockStartAction(block => AnalyzeBlock(block, facts, setupTypes));
            start.RegisterSymbolAction(symbol => RecordAttributes(symbol, facts), SymbolKind.Method, SymbolKind.NamedType);
            start.RegisterCompilationEndAction(end => ReportProjectRules(end, facts));
        });
    }

    private static void AnalyzeBlock(OperationBlockStartAnalysisContext block, ProjectFacts facts, ImmutableHashSet<ITypeSymbol> setupTypes)
    {
        var pipeline = new ConcurrentQueue<(string Name, IInvocationOperation Operation)>();
        var cleared = new ConcurrentDictionary<string, Location>();

        block.RegisterOperationAction(context =>
        {
            var invocation = (IInvocationOperation)context.Operation;
            var method = invocation.TargetMethod;
            var name = method.Name;
            var assembly = method.ContainingAssembly?.Name ?? "";
            var fromAspNet = assembly.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal) || assembly.StartsWith("Microsoft.Extensions", StringComparison.Ordinal);

            if (fromAspNet || name.StartsWith("AddJoist", StringComparison.Ordinal) || name.StartsWith("UseJoist", StringComparison.Ordinal))
            {
                facts.Called.TryAdd(name, invocation.Syntax.GetLocation());
            }

            if (IsOpaqueSetup(method, setupTypes, context.Compilation))
            {
                facts.OpaqueSetup = true;
            }

            if (method.TypeArguments.Any(t => t.Name == "ForwardedHeadersOptions" || t.Name == "ExceptionHandlerOptions"))
            {
                facts.Called.TryAdd("Configure<" + method.TypeArguments.First(t => t.Name is "ForwardedHeadersOptions" or "ExceptionHandlerOptions").Name + ">", invocation.Syntax.GetLocation());
            }

            // KnownProxies.Clear() is a List<T> method, so check it before the ASP.NET Core filter.
            if (name == "Clear" && invocation.Instance is IPropertyReferenceOperation { Property.Name: "KnownNetworks" or "KnownIPNetworks" or "KnownProxies" } list
                && list.Property.ContainingType.Name == "ForwardedHeadersOptions")
            {
                cleared.TryAdd(list.Property.Name == "KnownProxies" ? "proxies" : "networks", invocation.Syntax.GetLocation());
                return;
            }

            if (!fromAspNet)
            {
                return;
            }

            switch (name)
            {
                case "UseAuthentication" or "UseAuthorization" or "UseCors":
                    pipeline.Enqueue((name, invocation));
                    break;
                case "UseForwardedHeaders" when invocation.Arguments.Length == 1:
                    facts.Uses.Enqueue(("UseForwardedHeaders()", invocation.Syntax.GetLocation()));
                    break;
                case "UseExceptionHandler" when invocation.Arguments.Length == 1:
                    facts.Uses.Enqueue(("UseExceptionHandler()", invocation.Syntax.GetLocation()));
                    break;
                case "UseDeveloperExceptionPage" when !IsEnvironmentGuarded(invocation.Syntax):
                    context.ReportDiagnostic(Diagnostic.Create(Descriptors.DeveloperExceptionPageUnguarded, invocation.Syntax.GetLocation()));
                    break;
                case "AllowCredentials" when method.ContainingType?.Name == "CorsPolicyBuilder":
                    AnalyzeCorsPolicy(context, invocation);
                    break;
            }

            if (s_requiredServices.Any(r => r.Call == name) || s_requiredMiddleware.Any(r => r.Conventions.Contains(name)))
            {
                facts.Uses.Enqueue((name, invocation.Syntax.GetLocation()));
            }
        }, OperationKind.Invocation);

        block.RegisterOperationAction(context =>
        {
            var reference = (IPropertyReferenceOperation)context.Operation;
            if (reference.Property.Name == "ForwardedHeaders" && reference.Property.ContainingType.Name == "ForwardedHeadersOptions")
            {
                facts.Called.TryAdd("Configure<ForwardedHeadersOptions>", reference.Syntax.GetLocation());
            }
        }, OperationKind.PropertyReference);

        block.RegisterOperationAction(context => AnalyzeAssignment(context, (ISimpleAssignmentOperation)context.Operation), OperationKind.SimpleAssignment);

        block.RegisterOperationBlockEndAction(end =>
        {
            var calls = pipeline.OrderBy(c => c.Operation.Syntax.SpanStart).ToList();
            int First(string name) => calls.FindIndex(c => c.Name == name);

            var authentication = First("UseAuthentication");
            var authorization = First("UseAuthorization");
            if (authorization >= 0 && authentication > authorization)
            {
                end.ReportDiagnostic(Diagnostic.Create(Descriptors.AuthorizationBeforeAuthentication, calls[authorization].Operation.Syntax.GetLocation()));
            }

            var cors = First("UseCors");
            if (cors >= 0 && authorization >= 0 && cors > authorization)
            {
                end.ReportDiagnostic(Diagnostic.Create(Descriptors.CorsAfterAuthorization, calls[cors].Operation.Syntax.GetLocation()));
            }

            if (cleared.TryGetValue("proxies", out var proxies) && cleared.ContainsKey("networks"))
            {
                end.ReportDiagnostic(Diagnostic.Create(Descriptors.AnyProxyTrusted, proxies));
            }
        });
    }

    private static void AnalyzeCorsPolicy(OperationAnalysisContext context, IInvocationOperation allowCredentials)
    {
        var calls = PolicyCalls(allowCredentials);
        if (calls.Any(c => c.TargetMethod.Name == "AllowAnyOrigin"))
        {
            context.ReportDiagnostic(Diagnostic.Create(Descriptors.AnyOriginWithCredentials, allowCredentials.Syntax.GetLocation()));
        }

        if (calls.Any(c => c.TargetMethod.Name == "SetIsOriginAllowed" && c.Arguments.Length == 1 && AlwaysTrue(c.Arguments[0].Value)))
        {
            context.ReportDiagnostic(Diagnostic.Create(Descriptors.AnyOriginAllowedWithCredentials, allowCredentials.Syntax.GetLocation()));
        }
    }

    /// <summary>
    /// The CorsPolicyBuilder calls that configure the same policy as <paramref name="call"/>: its fluent
    /// chain, and other calls on the same variable or lambda parameter in the same body.
    /// </summary>
    private static List<IInvocationOperation> PolicyCalls(IInvocationOperation call)
    {
        var result = new List<IInvocationOperation>();
        var root = call.Instance;
        while (root is IInvocationOperation inner)
        {
            result.Add(inner);
            root = inner.Instance;
        }

        // Calls chained after this one: walk up through parent invocations that use it as their instance.
        IOperation current = call;
        while (current.Parent is IInvocationOperation outer && outer.Instance == current)
        {
            result.Add(outer);
            current = outer;
        }

        var symbol = root switch
        {
            IParameterReferenceOperation p => (ISymbol)p.Parameter,
            ILocalReferenceOperation l => l.Local,
            _ => null,
        };
        if (symbol is null)
        {
            return result;
        }

        var body = (IOperation)call;
        while (body.Parent is not null && body is not IAnonymousFunctionOperation && body is not IMethodBodyOperation)
        {
            body = body.Parent;
        }

        foreach (var other in body.Descendants().OfType<IInvocationOperation>())
        {
            var otherRoot = other.Instance;
            while (otherRoot is IInvocationOperation chained)
            {
                otherRoot = chained.Instance;
            }

            var otherSymbol = otherRoot switch
            {
                IParameterReferenceOperation p => (ISymbol)p.Parameter,
                ILocalReferenceOperation l => l.Local,
                _ => null,
            };
            if (SymbolEqualityComparer.Default.Equals(symbol, otherSymbol))
            {
                result.Add(other);
            }
        }

        return result;
    }

    private static bool AlwaysTrue(IOperation value)
    {
        while (value is IConversionOperation or IDelegateCreationOperation)
        {
            value = value is IConversionOperation conversion ? conversion.Operand : ((IDelegateCreationOperation)value).Target;
        }

        if (value is not IAnonymousFunctionOperation lambda)
        {
            return false;
        }

        var returns = lambda.Body.Descendants().OfType<IReturnOperation>().ToList();
        return returns.Count > 0 && returns.All(r => r.ReturnedValue?.ConstantValue is { HasValue: true, Value: true });
    }

    private static void AnalyzeAssignment(OperationAnalysisContext context, ISimpleAssignmentOperation assignment)
    {
        if (assignment.Target is not IPropertyReferenceOperation target)
        {
            return;
        }

        var property = target.Property;
        var type = property.ContainingType?.Name;
        var value = assignment.Value.ConstantValue;

        string? cookieProblem = (property.Name, type, value.HasValue ? value.Value : "<unknown>") switch
        {
            ("SecurePolicy", "CookieBuilder", 2) =>
                "CookieSecurePolicy.None lets this cookie be sent over plain HTTP, where it can be intercepted. Use CookieSecurePolicy.Always.",
            ("HttpOnly", "CookieBuilder" or "CookieOptions", false) =>
                "HttpOnly = false lets scripts on the page read this cookie, so an XSS flaw can steal it. Leave HttpOnly on unless client script must read it.",
            ("Secure", "CookieOptions", false) =>
                "Secure = false lets this cookie be sent over plain HTTP, where it can be intercepted. Set Secure = true.",
            _ => null,
        };
        if (cookieProblem is not null)
        {
            context.ReportDiagnostic(Diagnostic.Create(Descriptors.InsecureCookie, assignment.Syntax.GetLocation(), cookieProblem));
            return;
        }

        if (property.Name == "MaxRequestBodySize" && type is "KestrelServerLimits" or "IISServerOptions"
            && value.HasValue && value.Value is null)
        {
            context.ReportDiagnostic(Diagnostic.Create(Descriptors.UnlimitedRequestBody, assignment.Syntax.GetLocation()));
        }
    }

    private static void RecordAttributes(SymbolAnalysisContext context, ProjectFacts facts)
    {
        foreach (var attribute in context.Symbol.GetAttributes())
        {
            var name = attribute.AttributeClass?.Name;
            if (name is not null && s_requiredMiddleware.Any(r => r.Attributes.Contains(name)) && attribute.ApplicationSyntaxReference is { } syntax)
            {
                facts.Uses.Enqueue((name, syntax.GetSyntax(context.CancellationToken).GetLocation()));
            }
        }
    }

    private static void ReportProjectRules(CompilationAnalysisContext context, ProjectFacts facts)
    {
        bool Called(params string[] names) => names.Any(facts.Called.ContainsKey);
        var uses = facts.Uses.ToList();
        var webApp = Called("CreateBuilder", "CreateSlimBuilder", "CreateEmptyBuilder") && Called("Run", "RunAsync", "Start", "StartAsync");

        // Setup hidden in another project of the solution may register what seems to be missing.
        if (!facts.OpaqueSetup)
        {
            foreach (var (call, location) in uses)
            {
                var required = s_requiredServices.FirstOrDefault(r => r.Call == call);
                if (required.Call is not null && !Called(required.Registrations))
                {
                    context.ReportDiagnostic(Diagnostic.Create(Descriptors.MissingServices, location, call + "()", required.Needs));
                }

                if (call == "UseExceptionHandler()" && !Called("AddProblemDetails", "AddExceptionHandler", "Configure<ExceptionHandlerOptions>")
                    && !facts.Called.Keys.Any(k => k.StartsWith("AddJoist", StringComparison.Ordinal)))
                {
                    context.ReportDiagnostic(Diagnostic.Create(Descriptors.MissingServices, location, "UseExceptionHandler() without arguments",
                        "services.AddProblemDetails(), services.AddExceptionHandler(...) or an exception handling path"));
                }

                if (call == "UseForwardedHeaders()" && !Called("Configure<ForwardedHeadersOptions>"))
                {
                    context.ReportDiagnostic(Diagnostic.Create(Descriptors.ForwardedHeadersNotConfigured, location));
                }

                var middleware = s_requiredMiddleware.FirstOrDefault(r => r.Conventions.Contains(call) || r.Attributes.Contains(call));
                if (middleware.Middleware is not null && !Called(middleware.Middleware))
                {
                    var what = call.EndsWith("Attribute", StringComparison.Ordinal) ? "[" + call.Substring(0, call.Length - "Attribute".Length) + "]" : call + "()";
                    context.ReportDiagnostic(Diagnostic.Create(Descriptors.MissingMiddleware, location, what, "app." + middleware.Middleware + "()"));
                }
            }

            var builder = facts.Called.TryGetValue("CreateBuilder", out var b) ? b
                : facts.Called.TryGetValue("CreateSlimBuilder", out b) ? b
                : facts.Called.TryGetValue("CreateEmptyBuilder", out b) ? b : null;
            if (webApp && builder is not null)
            {
                if (!Called("AddHealthChecks"))
                {
                    context.ReportDiagnostic(Diagnostic.Create(Descriptors.NoHealthChecks, builder));
                }

                if (!Called("AddRateLimiter"))
                {
                    context.ReportDiagnostic(Diagnostic.Create(Descriptors.NoRateLimiting, builder));
                }

                if (!Called("UseExceptionHandler", "UseJoist"))
                {
                    context.ReportDiagnostic(Diagnostic.Create(Descriptors.NoExceptionHandler, builder));
                }
            }
        }
    }

    /// <summary>
    /// True for an extension method on a setup type (services, builders, the app) that is defined in
    /// another project of the solution: its body can't be seen, and may register services or middleware.
    /// Methods from NuGet packages and the framework don't count, as they don't set up unrelated features.
    /// </summary>
    private static bool IsOpaqueSetup(IMethodSymbol method, ImmutableHashSet<ITypeSymbol> setupTypes, Compilation compilation)
    {
        var original = method.ReducedFrom ?? method;
        if (!original.IsExtensionMethod || original.Parameters.Length == 0
            || !setupTypes.Contains(original.Parameters[0].Type.OriginalDefinition))
        {
            return false;
        }

        var assembly = original.ContainingAssembly;
        if (assembly is null || SymbolEqualityComparer.Default.Equals(assembly, compilation.Assembly))
        {
            return false;
        }

        var reference = compilation.GetMetadataReference(assembly);
        if (reference is CompilationReference)
        {
            return true;
        }

        var path = (reference as PortableExecutableReference)?.FilePath?.Replace('\\', '/');
        return path is not null
            && path.IndexOf("/.nuget/", StringComparison.OrdinalIgnoreCase) < 0
            && path.IndexOf("/packs/", StringComparison.OrdinalIgnoreCase) < 0
            && path.IndexOf("/shared/Microsoft.", StringComparison.OrdinalIgnoreCase) < 0
            && path.IndexOf("NuGetFallbackFolder", StringComparison.OrdinalIgnoreCase) < 0;
    }

    private static bool IsEnvironmentGuarded(SyntaxNode node)
    {
        foreach (var ancestor in node.Ancestors())
        {
            var condition = ancestor switch
            {
                IfStatementSyntax ifStatement => ifStatement.Condition.ToString(),
                ConditionalExpressionSyntax conditional => conditional.Condition.ToString(),
                MethodDeclarationSyntax method => method.Identifier.Text,
                _ => null,
            };
            if (condition is not null && (condition.Contains("Development") || condition.Contains("IsEnvironment")
                || condition.Contains("IsStaging") || condition.Contains("IsProduction")))
            {
                return true;
            }
        }

        return false;
    }

    private sealed class ProjectFacts
    {
        public ConcurrentDictionary<string, Location> Called { get; } = new(StringComparer.Ordinal);

        public ConcurrentQueue<(string Call, Location Location)> Uses { get; } = new();

        public volatile bool OpaqueSetup;
    }
}
