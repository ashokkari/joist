using Joist.AspNetCore.Analyzers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Joist.Tests.Analyzers;

public class ProductionReadinessAnalyzerTests
{
    private static Task<IReadOnlyList<Diagnostic>> Analyze(string source, IEnumerable<MetadataReference>? extra = null, bool enableAll = false) =>
        AnalyzerHarness.AnalyzeAsync(new ProductionReadinessAnalyzer(), source, extra, enableAll);

    [Fact]
    public async Task A_well_configured_app_has_no_findings_even_with_optional_rules_on()
    {
        var diagnostics = await Analyze("""
            using Microsoft.AspNetCore.HttpOverrides;
            using Microsoft.AspNetCore.RateLimiting;

            var builder = WebApplication.CreateBuilder(args);
            builder.Services.AddProblemDetails();
            builder.Services.AddHealthChecks();
            builder.Services.AddCors(o => o.AddPolicy("web", p => p.WithOrigins("https://app.example.com").AllowCredentials()));
            builder.Services.AddRateLimiter(o => o.AddFixedWindowLimiter("login", w => { w.PermitLimit = 5; w.Window = TimeSpan.FromMinutes(1); }));
            builder.Services.Configure<ForwardedHeadersOptions>(o => o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto);
            builder.Services.ConfigureApplicationCookie(o => { o.Cookie.HttpOnly = true; o.Cookie.SecurePolicy = CookieSecurePolicy.Always; });

            var app = builder.Build();
            app.UseForwardedHeaders();
            if (app.Environment.IsDevelopment())
            {
                app.UseDeveloperExceptionPage();
            }

            app.UseExceptionHandler();
            app.UseCors();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseRateLimiter();
            app.MapHealthChecks("/health");
            app.MapPost("/login", () => "ok").RequireRateLimiting("login").RequireCors("web");
            app.Run();
            """, enableAll: true);

        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task JOIST1001_any_origin_with_credentials_in_a_chain_or_in_statements()
    {
        var diagnostics = await Analyze("""
            var builder = WebApplication.CreateBuilder(args);
            builder.Services.AddCors(o =>
            {
                o.AddPolicy("chained", p => p.AllowAnyOrigin().AllowAnyHeader().AllowCredentials());
                o.AddPolicy("statements", p =>
                {
                    p.AllowAnyOrigin();
                    p.AllowCredentials();
                });
                o.AddPolicy("fine", p => p.WithOrigins("https://a.example").AllowCredentials());
            });
            """);

        Assert.Equal(["JOIST1001", "JOIST1001"], diagnostics.Ids());
        Assert.All(diagnostics, d => Assert.Equal(DiagnosticSeverity.Error, d.Severity));
    }

    [Fact]
    public async Task JOIST1002_origin_predicate_that_always_allows_with_credentials()
    {
        var diagnostics = await Analyze("""
            var builder = WebApplication.CreateBuilder(args);
            builder.Services.AddCors(o =>
            {
                o.AddPolicy("any", p => p.SetIsOriginAllowed(_ => true).AllowCredentials());
                o.AddPolicy("block", p => p.SetIsOriginAllowed(origin => { return true; }).AllowCredentials());
                o.AddPolicy("checked", p => p.SetIsOriginAllowed(origin => origin.EndsWith(".example.com")).AllowCredentials());
                o.AddPolicy("noCredentials", p => p.SetIsOriginAllowed(_ => true));
            });
            """);

        Assert.Equal(["JOIST1002", "JOIST1002"], diagnostics.Ids());
    }

    [Fact]
    public async Task JOIST1003_forwarded_headers_without_options()
    {
        var bare = await Analyze("""
            var app = WebApplication.CreateBuilder(args).Build();
            app.UseForwardedHeaders();
            """);
        var withOptions = await Analyze("""
            using Microsoft.AspNetCore.HttpOverrides;
            var app = WebApplication.CreateBuilder(args).Build();
            app.UseForwardedHeaders(new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.All });
            """);

        Assert.Equal(["JOIST1003"], bare.Ids());
        Assert.Empty(withOptions);
    }

    [Fact]
    public async Task JOIST1004_and_JOIST1005_middleware_order()
    {
        var diagnostics = await Analyze("""
            var builder = WebApplication.CreateBuilder(args);
            builder.Services.AddCors();
            builder.Services.AddAuthorization();
            var app = builder.Build();
            app.UseAuthorization();
            app.UseAuthentication();
            app.UseCors();
            """);

        Assert.Equal(["JOIST1004", "JOIST1005"], diagnostics.Ids());
    }

    [Fact]
    public async Task JOIST1006_developer_exception_page_outside_an_environment_check()
    {
        var diagnostics = await Analyze("""
            var app = WebApplication.CreateBuilder(args).Build();
            app.UseDeveloperExceptionPage();
            if (app.Environment.IsDevelopment()) { app.UseDeveloperExceptionPage(); }
            if (!app.Environment.IsProduction()) { app.UseDeveloperExceptionPage(); }
            """);

        Assert.Single(diagnostics);
        Assert.Equal("JOIST1006", diagnostics[0].Id);
        Assert.Equal(1, diagnostics[0].Location.GetLineSpan().StartLinePosition.Line);
    }

    [Fact]
    public async Task JOIST1007_middleware_without_its_services()
    {
        var diagnostics = await Analyze("""
            var app = WebApplication.CreateBuilder(args).Build();
            app.UseExceptionHandler();
            app.UseRateLimiter();
            app.UseOutputCache();
            app.UseSession();
            app.MapHealthChecks("/health");
            """);

        Assert.Equal(Enumerable.Repeat("JOIST1007", 5), diagnostics.Ids());
        Assert.Contains(diagnostics, d => d.GetMessage().Contains("services.AddHealthChecks()"));
        Assert.Contains(diagnostics, d => d.GetMessage().Contains("services.AddProblemDetails()"));
    }

    [Fact]
    public async Task JOIST1007_UseCors_is_satisfied_by_AddControllers()
    {
        var diagnostics = await Analyze("""
            var builder = WebApplication.CreateBuilder(args);
            builder.Services.AddControllers();
            var app = builder.Build();
            app.UseCors();
            """);

        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task JOIST1008_endpoint_settings_without_middleware()
    {
        var diagnostics = await Analyze("""
            using Microsoft.AspNetCore.Mvc;
            using Microsoft.AspNetCore.RateLimiting;
            using Microsoft.AspNetCore.Cors;

            var builder = WebApplication.CreateBuilder(args);
            builder.Services.AddRateLimiter(_ => { });
            builder.Services.AddCors();
            var app = builder.Build();
            app.MapPost("/login", () => "ok").RequireRateLimiting("login");
            app.MapGet("/data", () => "ok").RequireCors("web");
            app.Run();

            [EnableRateLimiting("api")]
            public class ApiController : ControllerBase
            {
                [EnableCors("web")]
                public string Get() => "ok";
            }
            """);

        Assert.Equal(Enumerable.Repeat("JOIST1008", 4), diagnostics.Ids());
        Assert.Contains(diagnostics, d => d.GetMessage() == "RequireRateLimiting() has no effect because app.UseRateLimiter() isn't called anywhere in this project");
        Assert.Contains(diagnostics, d => d.GetMessage().StartsWith("[EnableCors] has no effect"));
    }

    [Fact]
    public async Task JOIST1009_insecure_cookies()
    {
        var diagnostics = await Analyze("""
            var builder = WebApplication.CreateBuilder(args);
            builder.Services.ConfigureApplicationCookie(o =>
            {
                o.Cookie.SecurePolicy = CookieSecurePolicy.None;
                o.Cookie.HttpOnly = false;
            });
            var app = builder.Build();
            app.MapGet("/", (HttpContext c) => c.Response.Cookies.Append("a", "b", new CookieOptions { Secure = false, HttpOnly = true }));
            """);

        Assert.Equal(["JOIST1009", "JOIST1009", "JOIST1009"], diagnostics.Ids());
    }

    [Fact]
    public async Task JOIST1010_unlimited_request_body()
    {
        var diagnostics = await Analyze("""
            var builder = WebApplication.CreateBuilder(args);
            builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = null);
            builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = 100_000_000);
            """);

        Assert.Equal(["JOIST1010"], diagnostics.Ids());
    }

    [Fact]
    public async Task JOIST1011_all_proxies_trusted()
    {
        var diagnostics = await Analyze("""
            using Microsoft.AspNetCore.HttpOverrides;
            var builder = WebApplication.CreateBuilder(args);
            builder.Services.Configure<ForwardedHeadersOptions>(o =>
            {
                o.ForwardedHeaders = ForwardedHeaders.All;
                o.KnownNetworks.Clear();
                o.KnownProxies.Clear();
            });
            """);

        Assert.Equal(["JOIST1011"], diagnostics.Ids());
        Assert.Equal(DiagnosticSeverity.Info, diagnostics[0].Severity);
    }

    [Fact]
    public async Task Optional_rules_are_off_by_default_and_report_when_turned_on()
    {
        const string source = """
            var app = WebApplication.CreateBuilder(args).Build();
            app.MapGet("/", () => "hi");
            app.Run();
            """;

        Assert.Empty(await Analyze(source));
        Assert.Equal(["JOIST1012", "JOIST1013", "JOIST1014"], (await Analyze(source, enableAll: true)).Ids());
    }

    [Fact]
    public async Task Project_wide_rules_stay_quiet_when_setup_lives_in_another_project()
    {
        // Like Aspire's ServiceDefaults: the registration happens in a referenced project.
        var defaults = AnalyzerHarness.Compile("""
            namespace Microsoft.Extensions.Hosting;
            public static class Defaults
            {
                public static IHostApplicationBuilder AddServiceDefaults(this IHostApplicationBuilder builder)
                {
                    builder.Services.AddHealthChecks();
                    return builder;
                }
            }
            """, kind: Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary, name: "ServiceDefaults");
        using var image = new MemoryStream();
        Assert.True(defaults.Emit(image).Success);
        var projectReference = MetadataReference.CreateFromImage(image.ToArray(), filePath: "/src/ServiceDefaults/bin/Debug/net10.0/ServiceDefaults.dll");

        const string source = """
            var builder = WebApplication.CreateBuilder(args);
            builder.AddServiceDefaults();
            var app = builder.Build();
            app.MapHealthChecks("/health");
            app.Run();
            """;

        Assert.Empty(await Analyze(source, [projectReference]));
        Assert.Empty(await Analyze(source, [defaults.ToMetadataReference()]));
    }

    [Fact]
    public async Task Projects_without_ASP_NET_Core_are_ignored()
    {
        var compilation = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create("Lib",
            [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText("public class C { }")],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
            new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var diagnostics = await compilation.WithAnalyzers([new ProductionReadinessAnalyzer()]).GetAnalyzerDiagnosticsAsync();

        Assert.Empty(diagnostics);
    }
}
