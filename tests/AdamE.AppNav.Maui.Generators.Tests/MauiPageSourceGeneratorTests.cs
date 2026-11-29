using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Reflection;
using AdamE.AppNav;
using AdamE.AppNav.Generators;
using AdamE.AppNav.Maui;
using AdamE.AppNav.Maui.Generators;
using AdamE.AppNav.Routing;
using AdamE.AppNav.State;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Maui.Controls;

namespace AdamE.AppNav.Maui.Generators.Tests;

public sealed class MauiPageSourceGeneratorTests
{
    [Fact]
    public void PageEmissionIsCachedUntilMappingChanges()
    {
        const string declarations = """
            using AdamE.AppNav;
            using AdamE.AppNav.Routing;
            using PageMapping = AdamE.AppNav.Maui.MauiRoutePageAttribute;
            using Microsoft.Maui.Controls;

            [AppNavRoute("/first")]
            public sealed record FirstRoute : AppRoute;
            [AppNavRoute("/second")]
            public sealed record SecondRoute : AppRoute;

            [PageMapping(typeof(FirstRoute), FromServices = true)]
            public sealed partial class FirstPage : ContentPage;
            public sealed partial class FirstPage;

            [PageMapping(typeof(FirstRoute), FromServices = true)]
            public sealed class SecondPage : ContentPage;
            """;
        CSharpCompilation compilation = CreateCompilation("Commerce.Sample", declarations);
        SyntaxTree declarationTree = compilation.SyntaxTrees.Single();
        SyntaxTree unrelatedTree = CSharpSyntaxTree.ParseText("class Unrelated { int Value() => 1; }");
        compilation = compilation.AddSyntaxTrees(unrelatedTree);

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new MauiPageSourceGenerator().AsSourceGenerator()],
            driverOptions: new GeneratorDriverOptions(default, trackIncrementalGeneratorSteps: true));
        driver = driver.RunGenerators(compilation);
        GeneratorRunResult initial = driver.GetRunResult().Results.Single();
        Diagnostic initialDiagnostic = Assert.Single(initial.Diagnostics, diagnostic => diagnostic.Id == "APPNAV024");

        compilation = compilation.ReplaceSyntaxTree(
            unrelatedTree, unrelatedTree.WithChangedText(SourceText.From(
                "class Unrelated { int Value() => 2; }")));
        driver = driver.RunGenerators(compilation);
        Assert.Equal(IncrementalStepRunReason.Cached, GetEmissionReason(driver.GetRunResult().Results.Single()));

        const string comment = "// Moved declarations\n";
        SyntaxTree movedTree = declarationTree.WithChangedText(SourceText.From(comment + declarations));
        compilation = compilation.ReplaceSyntaxTree(declarationTree, movedTree);
        driver = driver.RunGenerators(compilation);
        GeneratorRunResult moved = driver.GetRunResult().Results.Single();
        Assert.Equal(IncrementalStepRunReason.Cached, GetEmissionReason(moved));
        Diagnostic movedDiagnostic = Assert.Single(moved.Diagnostics, diagnostic => diagnostic.Id == "APPNAV024");
        Assert.Same(movedTree, movedDiagnostic.Location.SourceTree);
        Assert.Equal(initialDiagnostic.Location.SourceSpan.Start + comment.Length, movedDiagnostic.Location.SourceSpan.Start);

        string changed = declarations.Replace(
            "typeof(FirstRoute), FromServices = true)]\npublic sealed class SecondPage",
            "typeof(SecondRoute), FromServices = true)]\npublic sealed class SecondPage",
            StringComparison.Ordinal);
        compilation = compilation.ReplaceSyntaxTree(movedTree, movedTree.WithChangedText(
            SourceText.From(comment + changed)));
        driver = driver.RunGenerators(compilation);
        GeneratorRunResult updated = driver.GetRunResult().Results.Single();
        Assert.Equal(IncrementalStepRunReason.Modified, GetEmissionReason(updated));
        Assert.Empty(updated.Diagnostics);
        Assert.Contains("global::SecondRoute", Assert.Single(updated.GeneratedSources).SourceText.ToString(), StringComparison.Ordinal);

        static IncrementalStepRunReason GetEmissionReason(GeneratorRunResult result)
        {
            IncrementalGeneratorRunStep step = Assert.Single(result.TrackedOutputSteps.Values
                .SelectMany(static steps => steps),
                static step => step.Inputs.Single().Source.Name == "PageSource");
            return Assert.Single(step.Outputs).Reason;
        }
    }

    [Theory]
    [InlineData("""
        [MauiRoutePage(typeof(TestRoute))]
        file sealed class TestPage(TestRoute route) : ContentPage;
        """, "APPNAV021")]
    [InlineData("""
        file static class Container
        {
            [MauiRoutePage(typeof(TestRoute))]
            public sealed class TestPage(TestRoute route) : ContentPage;
        }
        """, "APPNAV021")]
    [InlineData("""
        [AppNavRoute("/local/{id}")]
        file sealed record LocalRoute(int Id) : AppRoute;

        [MauiRoutePage(typeof(LocalRoute), FromServices = true)]
        public sealed class TestPage : ContentPage;
        """, "APPNAV020")]
    [InlineData("""
        file sealed class Model;

        [MauiRoutePage(typeof(TestRoute), PageModelType = typeof(Model))]
        public sealed class TestPage : ContentPage;
        """, "APPNAV025")]
    [InlineData("""
        [MauiRoutePage(typeof(TestRoute))]
        public abstract class TestPage : ContentPage
        {
            public TestPage(TestRoute route) { }
        }
        """, "APPNAV021")]
    [InlineData("""
        [MauiRoutePage(typeof(TestRoute))]
        public sealed class TestPage(TestRoute route) : ContentPage
        {
            public required string TitleText { get; init; }
        }
        """, "APPNAV026")]
    [InlineData("""
        public abstract class BasePage : ContentPage
        {
            public required string TitleText;
        }

        [MauiRoutePage(typeof(TestRoute))]
        public sealed class TestPage(TestRoute route) : BasePage;
        """, "APPNAV026")]
    public void UnconstructibleOrUnnameablePageMappingReportsDiagnostic(string declaration, string diagnosticId)
    {
        GeneratorResult result = RunGenerators(PageSource(declaration));

        Assert.Contains(Errors(result), diagnostic =>
            diagnostic.Id == diagnosticId && diagnostic.Location.IsInSource);
        Assert.Empty(result.HintNames);
        AssertCompileClean(result.Compilation);
    }

    [Fact]
    public void PageFactoryBindsSelectedConstructorThatSetsInheritedRequiredMembers()
    {
        const string declaration = """
            public abstract class BasePage : ContentPage
            {
                public required string TitleText { get; init; }
            }

            [MauiRoutePage(typeof(TestRoute))]
            public sealed class TestPage : BasePage
            {
                [ActivatorUtilitiesConstructor, SetsRequiredMembers]
                public TestPage(AppRoute route) => TitleText = "Test";

                public TestPage(TestRoute route) { }
            }
            """;

        GeneratorResult result = RunGenerators(PageSource(declaration));

        Assert.Empty(Errors(result));
        Assert.Single(result.HintNames);
        AssertCompileClean(result.Compilation);
    }

    [Theory]
    [InlineData("FromServices = true")]
    [InlineData("PageModelType = typeof(Model)")]
    public void ServiceResolvedPageMayBeAbstractAndHaveRequiredMembers(string option)
    {
        string declaration = $$"""
            public sealed class Model;

            [MauiRoutePage(typeof(TestRoute), {{option}})]
            public abstract class TestPage : ContentPage
            {
                public required string TitleText { get; init; }
            }
            """;

        GeneratorResult result = RunGenerators(PageSource(declaration));

        Assert.Empty(Errors(result));
        Assert.Single(result.HintNames);
        AssertCompileClean(result.Compilation);
    }

    [Theory]
    [InlineData("")]
    [InlineData(", dynamic? dependency = null")]
    public void PageFactoryBindsMarkedConstructorOverMoreSpecificRouteOverload(string optionalParameter)
    {
        string declaration = $$"""
            [MauiRoutePage(typeof(TestRoute))]
            public sealed class TestPage : ContentPage
            {
                [ActivatorUtilitiesConstructor]
                public TestPage(AppRoute route{{optionalParameter}}) { }

                public TestPage(TestRoute route{{optionalParameter}}) { }
            }
            """;

        GeneratorResult result = RunGenerators(PageSource(declaration));

        Assert.Empty(Errors(result));
        AssertCompileClean(result.Compilation);
        ObjectCreationExpressionSyntax creation = Assert.Single(result.Compilation.SyntaxTrees
            .SelectMany(static tree => tree.GetRoot().DescendantNodes().OfType<ObjectCreationExpressionSyntax>()),
            static creation => creation.Type.ToString() == "global::Commerce.Sample.TestPage");
        SemanticModel semanticModel = result.Compilation.GetSemanticModel(creation.SyntaxTree);
        var constructor = Assert.IsAssignableFrom<IMethodSymbol>(semanticModel.GetSymbolInfo(creation).Symbol);
        Assert.Equal(typeof(AppRoute).FullName, constructor.Parameters[0].Type.ToDisplayString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("public TestPage(TestRoute route) { }")]
    public void NullableObliviousOptionalServiceCompilesWithoutWarnings(string otherConstructor)
    {
        string declaration = $$"""
            #nullable disable
            [MauiRoutePage(typeof(TestRoute))]
            public sealed class TestPage : ContentPage
            {
                [ActivatorUtilitiesConstructor]
                public TestPage(AppRoute route, string title = null) { }

                {{otherConstructor}}
            }
            """;

        GeneratorResult result = RunGenerators(PageSource(declaration));

        Assert.Empty(Errors(result));
        Assert.Single(result.HintNames);
        Assert.Empty(result.Compilation.GetDiagnostics()
            .Where(static diagnostic => diagnostic.Severity is DiagnosticSeverity.Warning or DiagnosticSeverity.Error));
    }

    [Theory]
    [InlineData("", "", "", true)]
    [InlineData("", "", "[SetsRequiredMembers]", true)]
    [InlineData("", "[SetsRequiredMembers]", "", false)]
    [InlineData(", FromServices = true", "", "", false)]
    [InlineData(", PageModelType = typeof(object)", "", "", false)]
    public async Task XamlBaseRequiredMembersAreCheckedAtThePageMapping(
        string option, string constructorAttributes, string otherConstructorAttributes, bool expectError)
    {
        string source = PageSource($$"""
            public class BasePage : ContentPage
            {
                public required string TitleText { get; init; }
            }

            [MauiRoutePage(typeof(TestRoute){{option}})]
            public partial class TestPage
            {
                [ActivatorUtilitiesConstructor]
                {{constructorAttributes}}
                public TestPage(AppRoute route) => TitleText = "Test";

                {{otherConstructorAttributes}}
                public TestPage(TestRoute route) => TitleText = "Other";
            }
            """);

        GeneratorResult result = RunGenerators(source);
        Assert.Single(result.HintNames);
        var xamlPartial = CSharpSyntaxTree.ParseText(
            "namespace Commerce.Sample; public partial class TestPage : BasePage { }",
            path: "TestPage.xaml.g.cs");
        SyntaxTree pageTree = result.Compilation.SyntaxTrees.First();
        SyntaxTree factoryTree = result.Compilation.SyntaxTrees.Last();
        SyntaxTree renamedFactoryTree = factoryTree.WithFilePath("host/GeneratedFactory.cs");
        var compilation = result.Compilation.ReplaceSyntaxTree(factoryTree, renamedFactoryTree).AddSyntaxTrees(xamlPartial);

        var documentAnalysis = compilation.WithAnalyzers([new MauiPageConstructionAnalyzer()]);
        var documentDiagnostics = await documentAnalysis.GetAnalyzerSemanticDiagnosticsAsync(
            compilation.GetSemanticModel(pageTree), null, CancellationToken.None);
        var diagnostics = await compilation.WithAnalyzers([new MauiPageConstructionAnalyzer()])
            .GetAnalyzerDiagnosticsAsync();

        if (expectError)
        {
            var diagnostic = Assert.Single(diagnostics);
            var documentDiagnostic = Assert.Single(documentDiagnostics);
            Assert.Equal("APPNAV026", diagnostic.Id);
            Assert.Same(pageTree, diagnostic.Location.SourceTree);
            Assert.Equal("MauiRoutePage(typeof(TestRoute))",
                pageTree.GetText().ToString(diagnostic.Location.SourceSpan));
            Assert.Equal(diagnostic.Id, documentDiagnostic.Id);
            Assert.Equal(diagnostic.Location, documentDiagnostic.Location);
        }
        else
        {
            Assert.Empty(documentDiagnostics);
            Assert.Empty(diagnostics);
            AssertCompileClean(compilation);
        }
    }

    [Fact]
    public async Task UserCodeWithTheGeneratedModuleNameDoesNotReportAppNav026()
    {
        string source = PageSource("""
            [MauiRoutePage(typeof(TestRoute), FromServices = true)]
            public class TestPage : ContentPage
            {
                public required string TitleText { get; init; }
            }

            public static class AppNavGenerated
            {
                private sealed class GeneratedMauiPageModule
                {
                    public TestPage MapPages() => new TestPage { TitleText = "Set by user code" };
                }
            }
            """);

        // Analyze a compilation without any emitted factory.
        var compilation = CreateCompilation("Commerce.Sample", source);
        var diagnostics = await compilation.WithAnalyzers([new MauiPageConstructionAnalyzer()])
            .GetAnalyzerDiagnosticsAsync();

        Assert.Empty(diagnostics);
        AssertCompileClean(compilation);
    }

    private static string PageSource(string declaration) => """
        using System.Diagnostics.CodeAnalysis;
        using AdamE.AppNav;
        using AdamE.AppNav.Maui;
        using AdamE.AppNav.Routing;
        using Microsoft.Extensions.DependencyInjection;
        using Microsoft.Maui.Controls;

        namespace Commerce.Sample;

        [AppNavRoute("/test/{id}")]
        public sealed record TestRoute(int Id) : AppRoute;
        """ + "\n" + declaration;

    [Fact]
    public void RouteAndMauiGeneratorsEmitIndependentComposingSources()
    {
        const string source = """
            using AdamE.AppNav;
            using AdamE.AppNav.Maui;
            using AdamE.AppNav.Routing;
            using Microsoft.Maui.Controls;

            namespace Commerce.Sample;

            [AppNavRoute("/stores/{storeId}")]
            public sealed record StoreRoute(string StoreId) : AppRoute;

            [MauiRoutePage(typeof(StoreRoute))]
            public sealed class StorePage : ContentPage
            {
                public StorePage(StoreRoute route) { }
            }
            """;

        GeneratorResult result = RunGenerators(source, includeRouteGenerator: true);

        Assert.Empty(Errors(result));
        Assert.Equal(["AppNavRoutes.g.cs", "AppNavMauiPages.g.cs"], result.HintNames);
        Assert.Contains("RouteTableModule", result.GeneratedSources["AppNavRoutes.g.cs"]);
        Assert.DoesNotContain("MauiPageModule", result.GeneratedSources["AppNavRoutes.g.cs"]);
        Assert.Contains("MauiPageModule", result.GeneratedSources["AppNavMauiPages.g.cs"]);
        Assert.DoesNotContain("CreateRouteTable", result.GeneratedSources["AppNavMauiPages.g.cs"]);
        AssertCompileClean(result.Compilation);
    }

    [Theory]
    [InlineData("checkout.internal", "Ordinary.App", "checkout.internal", "checkout.@internal")]
    [InlineData(null, "event.app", "event.app", "@event.app")]
    [InlineData("checkout.record", "Ordinary.App", "checkout.record", "checkout.record")]
    public void GeneratorsEscapeReservedNamespaceSegments(
        string? rootNamespace, string assemblyName, string metadataNamespace, string sourceNamespace)
    {
        string source = PageSource("""
            [MauiRoutePage(typeof(TestRoute))]
            public sealed class TestPage : ContentPage
            {
                public TestPage(TestRoute route) { }
            }
            """);

        CSharpCompilation compilation = CreateCompilation(assemblyName, source);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new AppNavSourceGenerator().AsSourceGenerator(), new MauiPageSourceGenerator().AsSourceGenerator()],
            optionsProvider: new RootNamespaceOptionsProvider(rootNamespace));

        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out Compilation output, out var diagnostics);

        Assert.Empty(diagnostics);
        var generated = driver.GetRunResult().Results.SelectMany(result => result.GeneratedSources).ToArray();
        Assert.Equal(["AppNavRoutes.g.cs", "AppNavMauiPages.g.cs"], generated.Select(item => item.HintName));
        Assert.All(generated, item => Assert.Contains($"namespace {sourceNamespace};", item.SourceText.ToString()));
        AssertCompileClean(output);
        Assert.NotNull(output.Assembly.GetTypeByMetadataName(
            metadataNamespace + ".AppNavGenerated+GeneratedMauiPageModule"));
    }

    [Theory]
    [InlineData("public", "protected internal")]
    [InlineData("protected internal", "public")]
    public void ProtectedInternalMappingsCompileInTheDeclaringAssembly(string containerAccess, string typeAccess)
    {
        string source = $$"""
            using AdamE.AppNav;
            using AdamE.AppNav.Maui;
            using AdamE.AppNav.Routing;
            using Microsoft.Maui.Controls;

            namespace Commerce.Sample;

            public class Store
            {
                {{containerAccess}} class Details
                {
                    [AppNavRoute("/store")]
                    {{typeAccess}} sealed record Route : AppRoute;

                    {{typeAccess}} sealed class Model { }

                    [MauiRoutePage(typeof(Route), PageModelType = typeof(Model))]
                    {{typeAccess}} sealed class Page : ContentPage { }
                }
            }
            """;

        GeneratorResult result = RunGenerators(source, includeRouteGenerator: true);

        Assert.Empty(Errors(result));
        Assert.Contains("global::Commerce.Sample.Store.Details.Route", result.GeneratedSources["AppNavRoutes.g.cs"]);
        Assert.Contains("MapPage<global::Commerce.Sample.Store.Details.Route>", result.GeneratedSources["AppNavMauiPages.g.cs"]);
        AssertCompileClean(result.Compilation);
    }

    [Theory]
    [InlineData("public", "private protected")]
    [InlineData("file", "public")]
    public void InaccessibleContainerIsRejectedByBothGenerators(string outerAccess, string innerAccess)
    {
        string source = $$"""
            using AdamE.AppNav;
            using AdamE.AppNav.Maui;
            using AdamE.AppNav.Routing;
            using Microsoft.Maui.Controls;

            {{outerAccess}} class Store
            {
                {{innerAccess}} class Details
                {
                    [AppNavRoute("/store")]
                    public sealed record Route : AppRoute;

                    [MauiRoutePage(typeof(Route))]
                    public sealed class Page : ContentPage
                    {
                        public Page(Route route) { }
                    }
                }
            }
            """;

        GeneratorResult result = RunGenerators(source, includeRouteGenerator: true);

        Assert.Contains(Errors(result), diagnostic => diagnostic.Id == "APPNAV012");
        Assert.Contains(Errors(result), diagnostic => diagnostic.Id == "APPNAV020");
        AssertCompileClean(result.Compilation);
    }

    [Fact]
    public void GeneratedModuleUsesRouteServicesAndPreservesDefaults()
    {
        const string source = """
            using System;
            using System.Threading;
            using AdamE.AppNav;
            using AdamE.AppNav.Maui;
            using AdamE.AppNav.Navigation;
            using AdamE.AppNav.Routing;
            using Microsoft.Maui.Controls;

            namespace Commerce.Sample;

            public enum SignedValue : long
            {
                Minimum = long.MinValue,
                Negative = -1,
                Positive = 1
            }

            public enum BigValue : ulong { Max = ulong.MaxValue }

            [AppNavRoute("/stores/{storeId}")]
            public sealed record StoreRoute(string StoreId) : AppRoute;

            [MauiRoutePage(typeof(StoreRoute))]
            public sealed class StorePage : ContentPage
            {
                public StorePage(
                    StoreRoute route,
                    IRouterNavigator navigator,
                    string title = "Details",
                    CancellationToken cancellationToken = default,
                    SignedValue negative = SignedValue.Negative,
                    SignedValue? nullableNegative = SignedValue.Negative,
                    SignedValue minimum = SignedValue.Minimum,
                    SignedValue positive = SignedValue.Positive,
                    BigValue value = BigValue.Max,
                    double scale = double.NaN,
                    double offset = 0.84551240822557006,
                    float ratio = 0.1f,
                    double doubleNegativeZero = -0.0,
                    float floatNegativeZero = -0.0f,
                    Span<byte> buffer = default) { }
            }
            """;

        GeneratorResult result = RunGenerators(source);
        string generated = Assert.Single(result.GeneratedSources).Value;

        Assert.Empty(Errors(result));
        Assert.Contains("GetRequiredService<global::AdamE.AppNav.Navigation.IRouterNavigator>(services)", generated);
        Assert.Contains("\"Details\"", generated);
        Assert.Contains("default(global::System.Threading.CancellationToken)", generated);
        Assert.Contains("default(global::System.Span<byte>)", generated);
        Assert.Contains("(global::Commerce.Sample.SignedValue)(-1)", generated);
        Assert.Contains("(global::Commerce.Sample.SignedValue)(-9223372036854775808)", generated);
        Assert.Contains("(global::Commerce.Sample.SignedValue)(1)", generated);
        Assert.Contains("(global::Commerce.Sample.BigValue)18446744073709551615UL", generated);
        Assert.Contains("global::System.Double.NaN", generated);
        Assert.Contains("0.84551240822557006d", generated);
        Assert.Contains("0.100000001f", generated);
        Assert.Contains("-0.0d", generated);
        Assert.Contains("-0.0f", generated);
        AssertCompileClean(result.Compilation);
    }

    [Fact]
    public void GeneratedModuleResolvesOptionalServicesBeforeUsingDefaults()
    {
        const string source = """
            using AdamE.AppNav;
            using AdamE.AppNav.Maui;
            using AdamE.AppNav.Routing;
            using Microsoft.Maui.Controls;

            namespace Commerce.Sample;

            [AppNavRoute("/probe")]
            public sealed record ProbeRoute : AppRoute;

            public interface IProbeService;
            public sealed class ProbeService : IProbeService;

            [MauiRoutePage(typeof(ProbeRoute))]
            public sealed class ProbePage(
                ProbeRoute route,
                [System.Runtime.InteropServices.Optional, System.Runtime.CompilerServices.DateTimeConstant(123456789)]
                System.DateTime since,
                IProbeService? service = null,
                int count = 7)
                : ContentPage
            {
                public IProbeService? Service { get; } = service;
                public int Count { get; } = count;
                public System.DateTime Since { get; } = since;
                public ProbeRoute Route { get; } = route;
            }
            """;

        GeneratorResult result = RunGenerators(source);
        using var stream = new MemoryStream();
        EmitResult emit = result.Compilation.Emit(stream);
        Assert.True(emit.Success, string.Join(Environment.NewLine, emit.Diagnostics));

        Assembly assembly = Assembly.Load(stream.ToArray());
        Type generatedType = assembly.GetType("Commerce.Sample.AppNavGenerated", throwOnError: true)!;
        var module = (IMauiRoutePageModule)generatedType.GetProperty("MauiPageModule")!.GetValue(null)!;
        var registry = new MauiRoutePageRegistry().AddModule(module);

        var route = (AppRoute)Activator.CreateInstance(assembly.GetType("Commerce.Sample.ProbeRoute")!)!;
        var entry = new RouteEntry("probe", route);
        MethodInfo tryCreatePage = typeof(MauiRoutePageRegistry)
            .GetMethod("TryCreatePage", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var service = Activator.CreateInstance(assembly.GetType("Commerce.Sample.ProbeService")!)!;
        using ServiceProvider registered = new ServiceCollection()
            .AddSingleton(assembly.GetType("Commerce.Sample.IProbeService")!, service)
            .AddSingleton(typeof(int), 0)
            .BuildServiceProvider();
        using ServiceProvider missing = new ServiceCollection().BuildServiceProvider();

        Page CreatePage(IServiceProvider provider)
        {
            object?[] arguments = [provider, entry, null];
            Assert.Equal(true, tryCreatePage.Invoke(registry, arguments));
            return Assert.IsAssignableFrom<Page>(arguments[2]);
        }

        Page injectedPage = CreatePage(registered);
        Page defaultPage = CreatePage(missing);
        Type pageType = injectedPage.GetType();
        Assert.Same(route, pageType.GetProperty("Route")!.GetValue(injectedPage));
        Assert.Same(service, pageType.GetProperty("Service")!.GetValue(injectedPage));
        Assert.Equal(0, pageType.GetProperty("Count")!.GetValue(injectedPage));
        Assert.Null(pageType.GetProperty("Service")!.GetValue(defaultPage));
        Assert.Equal(7, pageType.GetProperty("Count")!.GetValue(defaultPage));
        var since = Assert.IsType<DateTime>(pageType.GetProperty("Since")!.GetValue(defaultPage));
        Assert.Equal(123456789L, since.Ticks);
        Assert.Equal(DateTimeKind.Unspecified, since.Kind);
    }

    [Fact]
    public void GeneratedModuleBindsOnlyBestRouteConstructorParameter()
    {
        const string source = """
            #nullable enable
            using AdamE.AppNav;
            using AdamE.AppNav.Maui;
            using AdamE.AppNav.Routing;
            using Microsoft.Maui.Controls;

            namespace Commerce.Sample;

            [AppNavRoute("/stores/{storeId}")]
            public sealed record StoreRoute(string StoreId) : AppRoute;

            [MauiRoutePage(typeof(StoreRoute))]
            public sealed class StorePage : ContentPage
            {
                public StorePage(StoreRoute route, object? bindingContext = null) { }
            }
            """;

        GeneratorResult result = RunGenerators(source);
        string generated = Assert.Single(result.GeneratedSources).Value;

        Assert.Empty(Errors(result));
        Assert.Contains("new global::Commerce.Sample.StorePage(route, services.GetService(typeof(object))", generated);
        AssertCompileClean(result.Compilation);
    }

    [Fact]
    public void GeneratedModulePrefersRouteInterfaceOverObjectParameter()
    {
        const string source = """
            using AdamE.AppNav;
            using AdamE.AppNav.Maui;
            using AdamE.AppNav.Routing;
            using Microsoft.Maui.Controls;

            namespace Commerce.Sample;

            public interface IStoreRoute { }

            [AppNavRoute("/stores/{storeId}")]
            public sealed record StoreRoute(string StoreId) : AppRoute, IStoreRoute;

            [MauiRoutePage(typeof(StoreRoute))]
            public sealed class StorePage : ContentPage
            {
                public StorePage(IStoreRoute routeInfo, object state) { }
            }
            """;

        GeneratorResult result = RunGenerators(source);
        string generated = Assert.Single(result.GeneratedSources).Value;

        Assert.Empty(Errors(result));
        Assert.Contains(
            "new global::Commerce.Sample.StorePage(route, global::Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<object>(services))",
            generated);
        Assert.DoesNotContain(
            "GetRequiredService<global::Commerce.Sample.IStoreRoute>(services)",
            generated);
        AssertCompileClean(result.Compilation);
    }

    [Fact]
    public void GeneratedModuleUsesObjectWhenItIsOnlyRouteParameter()
    {
        const string source = """
            using AdamE.AppNav;
            using AdamE.AppNav.Maui;
            using AdamE.AppNav.Routing;
            using Microsoft.Maui.Controls;

            namespace Commerce.Sample;

            [AppNavRoute("/stores/{storeId}")]
            public sealed record StoreRoute(string StoreId) : AppRoute;

            [MauiRoutePage(typeof(StoreRoute))]
            public sealed class StorePage : ContentPage
            {
                public StorePage(object route) { }
            }
            """;

        GeneratorResult result = RunGenerators(source);
        string generated = Assert.Single(result.GeneratedSources).Value;

        Assert.Empty(Errors(result));
        Assert.Contains("new global::Commerce.Sample.StorePage(route)", generated);
        AssertCompileClean(result.Compilation);
    }

    [Fact]
    public void GeneratedModulePreservesDeclarationOrderForTiedRouteInterfaces()
    {
        const string source = """
            using AdamE.AppNav;
            using AdamE.AppNav.Maui;
            using AdamE.AppNav.Routing;
            using Microsoft.Maui.Controls;

            namespace Commerce.Sample;

            public interface IPrimaryRoute { }
            public interface ISecondaryRoute { }

            [AppNavRoute("/stores/{storeId}")]
            public sealed record StoreRoute(string StoreId) : AppRoute, IPrimaryRoute, ISecondaryRoute;

            [MauiRoutePage(typeof(StoreRoute))]
            public sealed class StorePage : ContentPage
            {
                public StorePage(IPrimaryRoute primary, ISecondaryRoute secondary) { }
            }
            """;

        GeneratorResult result = RunGenerators(source);
        string generated = Assert.Single(result.GeneratedSources).Value;

        Assert.Empty(Errors(result));
        Assert.Contains(
            "new global::Commerce.Sample.StorePage(route, global::Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<global::Commerce.Sample.ISecondaryRoute>(services))",
            generated);
        Assert.DoesNotContain(
            "GetRequiredService<global::Commerce.Sample.IPrimaryRoute>(services)",
            generated);
        AssertCompileClean(result.Compilation);
    }

    [Fact]
    public void InvalidPageRouteReportsAppNav020()
    {
        const string source = """
            using AdamE.AppNav;
            using AdamE.AppNav.Maui;
            using Microsoft.Maui.Controls;

            namespace Commerce.Sample;

            public sealed record StoreRoute(string StoreId) : AppRoute;

            [MauiRoutePage(typeof(StoreRoute))]
            public sealed class StorePage : ContentPage
            {
                public StorePage(StoreRoute route) { }
            }
            """;

        AssertDiagnostic(source, "APPNAV020");
    }

    [Fact]
    public void InvalidPageTypeReportsAppNav021()
    {
        const string source = """
            using AdamE.AppNav;
            using AdamE.AppNav.Maui;
            using AdamE.AppNav.Routing;

            namespace Commerce.Sample;

            [AppNavRoute("/stores/{storeId}")]
            public sealed record StoreRoute(string StoreId) : AppRoute;

            [MauiRoutePage(typeof(StoreRoute))]
            public sealed class StorePage
            {
                public StorePage(StoreRoute route) { }
            }
            """;

        AssertDiagnostic(source, "APPNAV021");
    }

    [Fact]
    public void AmbiguousPageConstructorReportsAppNav022()
    {
        const string source = """
            using AdamE.AppNav;
            using AdamE.AppNav.Maui;
            using AdamE.AppNav.Routing;
            using Microsoft.Maui.Controls;

            namespace Commerce.Sample;

            [AppNavRoute("/stores/{storeId}")]
            public sealed record StoreRoute(string StoreId) : AppRoute;

            [MauiRoutePage(typeof(StoreRoute))]
            public sealed class StorePage : ContentPage
            {
                public StorePage(StoreRoute route) { }
                public StorePage(StoreRoute route, string title) { }
            }
            """;

        AssertDiagnostic(source, "APPNAV022");
    }

    [Fact]
    public void MissingRouteConstructorParameterReportsAppNav023()
    {
        const string source = """
            using AdamE.AppNav;
            using AdamE.AppNav.Maui;
            using AdamE.AppNav.Routing;
            using Microsoft.Maui.Controls;

            namespace Commerce.Sample;

            [AppNavRoute("/stores/{storeId}")]
            public sealed record StoreRoute(string StoreId) : AppRoute;

            [MauiRoutePage(typeof(StoreRoute))]
            public sealed class StorePage : ContentPage
            {
                public StorePage(string title) { }
            }
            """;

        AssertDiagnostic(source, "APPNAV023");
    }

    [Fact]
    public void DuplicatePageMappingReportsAppNav024()
    {
        const string source = """
            using AdamE.AppNav;
            using AdamE.AppNav.Maui;
            using AdamE.AppNav.Routing;
            using Microsoft.Maui.Controls;

            namespace Commerce.Sample;

            [AppNavRoute("/stores/{storeId}")]
            public sealed record StoreRoute(string StoreId) : AppRoute;

            [MauiRoutePage(typeof(StoreRoute))]
            public sealed class StorePage : ContentPage
            {
                public StorePage(StoreRoute route) { }
            }

            [MauiRoutePage(typeof(StoreRoute))]
            public sealed class OtherStorePage : ContentPage
            {
                public OtherStorePage(StoreRoute route) { }
            }
            """;

        AssertDiagnostic(source, "APPNAV024");
    }

    [Fact]
    public void InvalidPageModelTypeReportsAppNav025()
    {
        const string source = """
            using AdamE.AppNav;
            using AdamE.AppNav.Maui;
            using AdamE.AppNav.Routing;
            using Microsoft.Maui.Controls;

            namespace Commerce.Sample;

            [AppNavRoute("/stores/{storeId}")]
            public sealed record StoreRoute(string StoreId) : AppRoute;

            public sealed class StorePageModel<T> { }

            [MauiRoutePage(typeof(StoreRoute), PageModelType = typeof(StorePageModel<>))]
            public sealed class StorePage : ContentPage { }
            """;

        AssertDiagnostic(source, "APPNAV025");
    }

    [Fact]
    public void ReferencedAttributedRouteCanBeMapped()
    {
        MetadataReference routeReference = EmitReference(
            "Commerce.Contracts",
            """
            using AdamE.AppNav;
            using AdamE.AppNav.Routing;

            namespace Commerce.Contracts;

            [AppNavRoute("/stores/{storeId}")]
            public sealed record StoreRoute(string StoreId) : AppRoute;
            """);

        const string source = """
            using AdamE.AppNav.Maui;
            using Commerce.Contracts;
            using Microsoft.Maui.Controls;

            namespace Commerce.Sample;

            [MauiRoutePage(typeof(StoreRoute))]
            public sealed class StorePage : ContentPage
            {
                public StorePage(StoreRoute route) { }
            }
            """;

        GeneratorResult result = RunGenerators(source, [routeReference]);

        Assert.Empty(Errors(result));
        Assert.Contains("pages.MapPage<global::Commerce.Contracts.StoreRoute>", Assert.Single(result.GeneratedSources).Value);
        AssertCompileClean(result.Compilation);
    }

    [Fact]
    public void ProtectedInternalReferencedRouteIsInaccessibleOutsideItsDerivedType()
    {
        MetadataReference routeReference = EmitReference(
            "Commerce.Contracts",
            """
            using AdamE.AppNav;
            using AdamE.AppNav.Routing;

            public class Store
            {
                [AppNavRoute("/store")]
                protected internal sealed record Route : AppRoute;
            }
            """);

        const string source = """
            using AdamE.AppNav.Maui;
            using Microsoft.Maui.Controls;

            public class StoreView : Store
            {
                [MauiRoutePage(typeof(Route), FromServices = true)]
                public sealed class Page : ContentPage { }
            }
            """;

        GeneratorResult result = RunGenerators(source, [routeReference]);

        Assert.Contains(Errors(result), diagnostic => diagnostic.Id == "APPNAV020");
        Assert.Empty(result.GeneratedSources);
        AssertCompileClean(result.Compilation);
    }

    [Fact]
    public void PageModelUsesServiceResolvedPageAndSupportsXamlPartialBase()
    {
        const string source = """
            using AdamE.AppNav;
            using AdamE.AppNav.Maui;
            using AdamE.AppNav.Routing;

            namespace Commerce.Sample;

            [AppNavRoute("/stores/{storeId}")]
            public sealed record StoreRoute(string StoreId) : AppRoute;

            [MauiRoutePage(typeof(StoreRoute), PageModelType = typeof(StorePageModel))]
            public partial class StorePage { }

            public sealed class StorePageModel { }
            """;

        GeneratorResult result = RunGenerators(source);
        string generated = Assert.Single(result.GeneratedSources).Value;

        Assert.DoesNotContain(result.Diagnostics, static diagnostic => diagnostic.Id == "APPNAV021");
        Assert.Contains("GetRequiredService<global::Commerce.Sample.StorePage>(services)", generated);
        Assert.Contains("GetRequiredService<global::Commerce.Sample.StorePageModel>(services)", generated);
        AssertCompileCleanWithAdditionalSource(
            result.Compilation,
            """
            using Microsoft.Maui.Controls;

            namespace Commerce.Sample;

            public partial class StorePage : ContentPage { }
            """);
    }

    private static void AssertDiagnostic(string source, string id)
    {
        GeneratorResult result = RunGenerators(source);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Id == id);
    }

    private static IEnumerable<Diagnostic> Errors(GeneratorResult result)
    {
        return result.Diagnostics.Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
    }

    private static GeneratorResult RunGenerators(
        string source,
        IReadOnlyList<MetadataReference>? additionalReferences = null,
        bool includeRouteGenerator = false)
    {
        CSharpCompilation compilation = CreateCompilation("Commerce.Sample", source, additionalReferences);
        var diagnostics = ImmutableArray.CreateBuilder<Diagnostic>();
        var generatedSources = new Dictionary<string, string>(StringComparer.Ordinal);

        if (includeRouteGenerator)
            compilation = RunGenerator(new AppNavSourceGenerator(), compilation, diagnostics, generatedSources);

        compilation = RunGenerator(new MauiPageSourceGenerator(), compilation, diagnostics, generatedSources);
        diagnostics.AddRange(compilation.GetDiagnostics()
            .Where(static diagnostic => diagnostic.Id.StartsWith("APPNAV", StringComparison.Ordinal)));

        return new GeneratorResult(
            compilation,
            diagnostics.ToImmutable(),
            generatedSources,
            generatedSources.Keys.ToArray());
    }

    private static CSharpCompilation RunGenerator(
        IIncrementalGenerator generator,
        CSharpCompilation compilation,
        ImmutableArray<Diagnostic>.Builder diagnostics,
        IDictionary<string, string> generatedSources)
    {
        GeneratorDriver driver = CSharpGeneratorDriver.Create(generator);
        driver = driver.RunGeneratorsAndUpdateCompilation(
            compilation,
            out Compilation outputCompilation,
            out ImmutableArray<Diagnostic> generatorDiagnostics);
        GeneratorDriverRunResult runResult = driver.GetRunResult();
        diagnostics.AddRange(runResult.Diagnostics);
        diagnostics.AddRange(runResult.Results.SelectMany(static result => result.Diagnostics));
        diagnostics.AddRange(generatorDiagnostics);

        foreach (GeneratedSourceResult generatedSource in runResult.Results.SelectMany(static result => result.GeneratedSources))
            generatedSources.Add(generatedSource.HintName, generatedSource.SourceText.ToString());

        return (CSharpCompilation)outputCompilation;
    }

    private sealed class RootNamespaceOptionsProvider(string? rootNamespace) : AnalyzerConfigOptionsProvider
    {
        public override AnalyzerConfigOptions GlobalOptions { get; } = new RootNamespaceOptions(rootNamespace);

        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => GlobalOptions;

        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => GlobalOptions;
    }

    private sealed class RootNamespaceOptions(string? rootNamespace) : AnalyzerConfigOptions
    {
        public override bool TryGetValue(string key, out string value)
        {
            value = rootNamespace ?? string.Empty;
            return key == "build_property.RootNamespace" && rootNamespace is not null;
        }
    }

    private static MetadataReference EmitReference(string assemblyName, string source)
    {
        CSharpCompilation compilation = CreateCompilation(assemblyName, source);
        using var stream = new MemoryStream();
        EmitResult result = compilation.Emit(stream);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        return MetadataReference.CreateFromImage(stream.ToArray());
    }

    private static CSharpCompilation CreateCompilation(
        string assemblyName,
        string source,
        IReadOnlyList<MetadataReference>? additionalReferences = null)
    {
        SyntaxTree syntaxTree = CSharpSyntaxTree.ParseText(
            source,
            CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Latest));
        MetadataReference[] references = additionalReferences is null
            ? References().ToArray()
            : References().Concat(additionalReferences).ToArray();

        return CSharpCompilation.Create(
            assemblyName,
            [syntaxTree],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
                .WithNullableContextOptions(NullableContextOptions.Enable));
    }

    private static IReadOnlyList<MetadataReference> References()
    {
        MetadataReference[] explicitReferences =
        [
            MetadataReference.CreateFromFile(typeof(DynamicAttribute).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(AppRoute).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(RouteTable).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(MauiRoutePageAttribute).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(Page).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(ServiceProviderServiceExtensions).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(IServiceProvider).Assembly.Location)
        ];

        return explicitReferences
            .Concat(AppDomain.CurrentDomain.GetAssemblies()
                .Where(static assembly => !assembly.IsDynamic && !string.IsNullOrWhiteSpace(assembly.Location))
                .Select(static assembly => MetadataReference.CreateFromFile(assembly.Location)))
            .DistinctBy(static reference => reference.Display)
            .ToArray();
    }

    private static void AssertCompileClean(Compilation compilation)
    {
        Diagnostic[] errors = compilation.GetDiagnostics()
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .ToArray();
        Assert.Empty(errors);
    }

    private static void AssertCompileCleanWithAdditionalSource(Compilation compilation, string source)
    {
        SyntaxTree syntaxTree = CSharpSyntaxTree.ParseText(
            source,
            CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Latest));
        AssertCompileClean(compilation.AddSyntaxTrees(syntaxTree));
    }

    private sealed record GeneratorResult(
        CSharpCompilation Compilation,
        ImmutableArray<Diagnostic> Diagnostics,
        IReadOnlyDictionary<string, string> GeneratedSources,
        IReadOnlyList<string> HintNames);
}
