using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using SymbolFacts = AdamE.AppNav.Generators.SymbolFacts;

namespace AdamE.AppNav.Maui.Generators;

// XAML can supply the page's base class in another generator's output.
// Check the bound factory in the completed compilation and report from the page's symbol action.
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class MauiPageConstructionAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        ImmutableArray.Create(MauiPageDiagnostics.UnsetRequiredPageMembers);

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.Analyze | GeneratedCodeAnalysisFlags.ReportDiagnostics);
        context.RegisterCompilationStartAction(start =>
        {
            if (start.Compilation.GetTypeByMetadataName(MauiPageSymbols.MauiRoutePageAttributeName) is null)
                return;

            ImmutableHashSet<INamedTypeSymbol>? pagesWithViolations = null;
            start.RegisterSymbolAction(symbolContext =>
            {
                var page = (INamedTypeSymbol)symbolContext.Symbol;
                AttributeData? mapping = SymbolFacts.GetAttribute(page, MauiPageSymbols.MauiRoutePageAttributeName);
                if (mapping is null || !SymbolFacts.HasRequiredMembers(page))
                    return;

                var pages = Volatile.Read(ref pagesWithViolations);
                if (pages is null)
                {
                    pages = FindPagesWithViolations(symbolContext);
                    // A canceled analysis leaves the cache empty so a later request can populate it.
                    pages = Interlocked.CompareExchange(ref pagesWithViolations, pages, null) ?? pages;
                }

                if (pages.Contains(page))
                {
                    symbolContext.ReportDiagnostic(Diagnostic.Create(
                        MauiPageDiagnostics.UnsetRequiredPageMembers,
                        SymbolFacts.GetLocation(page, mapping),
                        page.ToDisplayString()));
                }
            }, SymbolKind.NamedType);
        });
    }

    private static ImmutableHashSet<INamedTypeSymbol> FindPagesWithViolations(SymbolAnalysisContext context)
    {
        Compilation compilation = context.Compilation;
        string rootNamespace = NamespaceFacts.GetRootNamespace(compilation.AssemblyName, context.Options.AnalyzerConfigOptionsProvider);
        string moduleName = rootNamespace + "." + MauiPageSourceEmitter.GeneratedTypeName +
            "+" + MauiPageSourceEmitter.PageModuleTypeName;
        var pages = ImmutableHashSet.CreateBuilder<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        INamedTypeSymbol? module = compilation.Assembly.GetTypeByMetadataName(moduleName);
        AttributeData? generatedCode = module is null
            ? null
            : SymbolFacts.GetAttribute(module, MauiPageSourceEmitter.GeneratedCodeAttributeName);
        if (module is null || generatedCode is null || generatedCode.ConstructorArguments.Length == 0 ||
            generatedCode.ConstructorArguments[0].Value as string != typeof(MauiPageSourceGenerator).FullName)
        {
            return pages.ToImmutable();
        }

        foreach (ISymbol member in module.GetMembers(MauiPageSourceEmitter.MapPagesMethodName))
        {
            if (member is not IMethodSymbol method)
                continue;

            foreach (SyntaxReference reference in method.DeclaringSyntaxReferences)
            {
                // Document analysis supplies the page's model. Bind the emitted call in the factory's model.
#pragma warning disable RS1030
                SemanticModel model = compilation.GetSemanticModel(reference.SyntaxTree);
#pragma warning restore RS1030
                foreach (var creation in reference.GetSyntax(context.CancellationToken).DescendantNodes().OfType<ObjectCreationExpressionSyntax>())
                {
                    if (model.GetSymbolInfo(creation, context.CancellationToken).Symbol is IMethodSymbol constructor &&
                        !SymbolFacts.SetsRequiredMembers(constructor))
                    {
                        pages.Add(constructor.ContainingType);
                    }
                }
            }
        }

        return pages.ToImmutable();
    }
}
