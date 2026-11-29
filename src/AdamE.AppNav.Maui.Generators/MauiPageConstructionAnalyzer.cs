using System.Collections.Immutable;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using SymbolFacts = AdamE.AppNav.Generators.SymbolFacts;

namespace AdamE.AppNav.Maui.Generators;

// XAML can supply the page's base class in another generator's output.
// Analyze the emitted factory once both partial declarations have been bound.
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class MauiPageConstructionAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        ImmutableArray.Create(MauiPageDiagnostics.UnsetRequiredPageMembers);

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.Analyze | GeneratedCodeAnalysisFlags.ReportDiagnostics);
        context.RegisterSemanticModelAction(AnalyzeFactory);
    }

    private static void AnalyzeFactory(SemanticModelAnalysisContext context)
    {
        SemanticModel model = context.SemanticModel;
        string path = model.SyntaxTree.FilePath;
        if (Path.GetFileName(path) != MauiPageSourceGenerator.HintName ||
            Path.GetFileName(Path.GetDirectoryName(path)) != typeof(MauiPageSourceGenerator).FullName)
            return;

        foreach (var creation in model.SyntaxTree.GetRoot(context.CancellationToken).DescendantNodes().OfType<ObjectCreationExpressionSyntax>())
        {
            if (model.GetSymbolInfo(creation, context.CancellationToken).Symbol is not IMethodSymbol constructor)
                continue;

            INamedTypeSymbol page = constructor.ContainingType;
            AttributeData? mapping = SymbolFacts.GetAttribute(page, MauiPageSymbols.MauiRoutePageAttributeName);
            if (mapping is not null && SymbolFacts.HasRequiredMembers(page) && !SymbolFacts.SetsRequiredMembers(constructor))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    MauiPageDiagnostics.UnsetRequiredPageMembers,
                    SymbolFacts.GetLocation(page, mapping),
                    page.ToDisplayString()));
            }
        }
    }
}
