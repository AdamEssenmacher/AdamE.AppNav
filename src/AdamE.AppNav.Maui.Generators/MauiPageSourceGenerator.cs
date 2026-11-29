using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using ConstantEmitter = AdamE.AppNav.Generators.ConstantEmitter;
using SymbolFacts = AdamE.AppNav.Generators.SymbolFacts;

namespace AdamE.AppNav.Maui.Generators;

[Generator(LanguageNames.CSharp)]
public sealed class MauiPageSourceGenerator : IIncrementalGenerator
{
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var declarations = context.SyntaxProvider.ForAttributeWithMetadataName(
                MauiPageSymbols.MauiRoutePageAttributeName,
                static (node, _) => node is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax,
                static (attributeContext, _) => AnalyzePage(attributeContext))
            .Where(static result => result is not null)
            .Select(static (result, _) => result!);

        var rootNamespace = context.CompilationProvider
            .Select(static (compilation, _) => compilation.AssemblyName)
            .Combine(context.AnalyzerConfigOptionsProvider)
            .Select(static (input, _) => NamespaceFacts.GetRootNamespace(input.Left, input.Right));

        var mappings = declarations.Where(static result => result.Mapping is not null)
            .Select(static (result, _) => result.Mapping!).Collect();
        var source = mappings.Combine(rootNamespace).WithTrackingName("PageSource");
        context.RegisterSourceOutput(source, static (production, input) =>
        {
            if (!input.Left.IsEmpty)
                production.AddSource("AppNavMauiPages.g.cs", SourceText.From(
                    MauiPageSourceEmitter.Emit(input.Right, input.Left), Encoding.UTF8));
        });

        context.RegisterSourceOutput(
            declarations.SelectMany(static (result, _) => result.Diagnostics),
            static (production, diagnostic) => production.ReportDiagnostic(diagnostic));

        var pages = declarations.Where(static result => result.Page.HasValue)
            .Select(static (result, _) => result.Page!.Value).Collect();
        context.RegisterSourceOutput(pages, static (production, input) =>
            ValidatePageMappings(input, production.ReportDiagnostic));
    }

    private static PageAnalysis? AnalyzePage(GeneratorAttributeSyntaxContext context)
    {
        if (context.TargetSymbol is not INamedTypeSymbol type ||
            SymbolFacts.GetGeneratorAttribute(context, MauiPageSymbols.MauiRoutePageAttributeName) is not { } attribute)
            return null;

        Compilation compilation = context.SemanticModel.Compilation;
        MauiPageSymbols symbols = MauiPageSymbols.Create(compilation);
        if (symbols.AppRoute is null || symbols.MauiRoutePageAttribute is null)
            return null;

        var diagnostics = ImmutableArray.CreateBuilder<Diagnostic>();
        PageModel? model = PageModelFactory.TryCreate(type, attribute, symbols, compilation, diagnostics.Add);
        return model is null
            ? new PageAnalysis(null, null, diagnostics.ToImmutable())
            : new PageAnalysis(
                MauiPageSourceEmitter.EmitMapping(model),
                (model.RouteType.ContainingAssembly.Identity, SymbolFacts.TypeName(model.RouteType),
                    model.RouteType.ToDisplayString(), type.ToDisplayString(), model.Location),
                diagnostics.ToImmutable());
    }

    private sealed class PageAnalysis(
        string? mapping,
        (AssemblyIdentity Assembly, string RouteKey, string RouteName, string PageName, Location? Location)? page,
        ImmutableArray<Diagnostic> diagnostics)
    {
        public string? Mapping { get; } = mapping;
        public (AssemblyIdentity Assembly, string RouteKey, string RouteName, string PageName, Location? Location)? Page { get; } = page;
        public ImmutableArray<Diagnostic> Diagnostics { get; } = diagnostics;
    }

    private static void ValidatePageMappings(
        ImmutableArray<(AssemblyIdentity Assembly, string RouteKey, string RouteName, string PageName, Location? Location)> pages,
        Action<Diagnostic> reportDiagnostic)
    {
        for (var i = 0; i < pages.Length; i++)
        {
            for (int j = i + 1; j < pages.Length; j++)
            {
                var left = pages[i];
                var right = pages[j];
                if (!left.Assembly.Equals(right.Assembly) || !StringComparer.Ordinal.Equals(left.RouteKey, right.RouteKey))
                    continue;

                reportDiagnostic(Diagnostic.Create(
                    MauiPageDiagnostics.DuplicatePageRoute,
                    right.Location,
                    right.RouteName,
                    left.PageName,
                    right.PageName));
            }
        }
    }
}

internal sealed class MauiPageSymbols
{
    public const string AppRouteName = "AdamE.AppNav.AppRoute";
    public const string RouteAttributeName = "AdamE.AppNav.Routing.AppNavRouteAttribute";
    public const string MauiRoutePageAttributeName = "AdamE.AppNav.Maui.MauiRoutePageAttribute";
    public const string MauiPageName = "Microsoft.Maui.Controls.Page";
    public const string ActivatorUtilitiesConstructorAttributeName =
        "Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructorAttribute";

    private MauiPageSymbols(
        INamedTypeSymbol? appRoute,
        INamedTypeSymbol? mauiPage,
        INamedTypeSymbol? mauiRoutePageAttribute)
    {
        AppRoute = appRoute;
        MauiPage = mauiPage;
        MauiRoutePageAttribute = mauiRoutePageAttribute;
    }

    public INamedTypeSymbol? AppRoute { get; }

    public INamedTypeSymbol? MauiPage { get; }

    public INamedTypeSymbol? MauiRoutePageAttribute { get; }

    public static MauiPageSymbols Create(Compilation compilation)
    {
        return new MauiPageSymbols(
            compilation.GetTypeByMetadataName(AppRouteName),
            compilation.GetTypeByMetadataName(MauiPageName),
            compilation.GetTypeByMetadataName(MauiRoutePageAttributeName));
    }
}

internal static class NamespaceFacts
{
    public static string GetRootNamespace(
        string? assemblyName,
        AnalyzerConfigOptionsProvider options)
    {
        if (options.GlobalOptions.TryGetValue("build_property.RootNamespace", out string? rootNamespace) &&
            IsValidNamespace(rootNamespace))
            return rootNamespace!;

        string fallback = assemblyName ?? "AppNavGeneratedAssembly";
        var builder = new StringBuilder(fallback.Length);
        var nextMustStart = true;
        foreach (char ch in fallback)
        {
            if (ch == '.')
            {
                if (builder.Length > 0 && builder[builder.Length - 1] != '.')
                {
                    builder.Append('.');
                    nextMustStart = true;
                }

                continue;
            }

            if (SyntaxFacts.IsIdentifierPartCharacter(ch) &&
                (!nextMustStart || SyntaxFacts.IsIdentifierStartCharacter(ch)))
            {
                builder.Append(ch);
                nextMustStart = false;
                continue;
            }

            if (nextMustStart)
            {
                builder.Append('_');
                nextMustStart = false;
            }
        }

        string candidate = builder.ToString().Trim('.');
        return IsValidNamespace(candidate) ? candidate : "AppNavGeneratedAssembly";
    }

    private static bool IsValidNamespace(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;

        foreach (string part in value.Split('.'))
        {
            if (part.Length == 0 || !SyntaxFacts.IsValidIdentifier(part))
                return false;
        }

        return true;
    }
}

internal static class PageModelFactory
{
    public static PageModel? TryCreate(
        INamedTypeSymbol pageType,
        AttributeData attribute,
        MauiPageSymbols symbols,
        Compilation compilation,
        Action<Diagnostic> reportDiagnostic)
    {
        Location? location = SymbolFacts.GetLocation(pageType, attribute);
        INamedTypeSymbol? routeType = attribute.ConstructorArguments.Length == 1
            ? attribute.ConstructorArguments[0].Value as INamedTypeSymbol
            : null;

        if (routeType is null ||
            symbols.AppRoute is null ||
            !SymbolFacts.InheritsFrom(routeType, symbols.AppRoute) ||
            routeType.IsAbstract ||
            SymbolFacts.ContainsTypeParameters(routeType) ||
            !SymbolFacts.IsAccessibleFromGeneratedCode(routeType, compilation) ||
            SymbolFacts.GetAttribute(routeType, MauiPageSymbols.RouteAttributeName) is null)
        {
            reportDiagnostic(Diagnostic.Create(
                MauiPageDiagnostics.InvalidPageRoute,
                location,
                pageType.ToDisplayString(),
                routeType?.ToDisplayString() ?? string.Empty));
            return null;
        }

        if (SymbolFacts.ContainsTypeParameters(pageType) ||
            !SymbolFacts.IsAccessibleFromGeneratedCode(pageType, compilation))
        {
            reportDiagnostic(Diagnostic.Create(
                MauiPageDiagnostics.InvalidPageType,
                location,
                pageType.ToDisplayString(),
                "must be non-generic and accessible from generated code"));
            return null;
        }

        if (symbols.MauiPage is not null &&
            !SymbolFacts.IsAssignableTo(pageType, symbols.MauiPage) &&
            !CanDeferPageTypeValidation(pageType))
        {
            reportDiagnostic(Diagnostic.Create(
                MauiPageDiagnostics.InvalidPageType,
                location,
                pageType.ToDisplayString(),
                "must derive from Microsoft.Maui.Controls.Page"));
            return null;
        }

        bool fromServices = false;
        INamedTypeSymbol? pageModelType = null;
        foreach (KeyValuePair<string, TypedConstant> argument in attribute.NamedArguments)
        {
            if (argument.Key == "FromServices" && argument.Value.Value is bool value)
            {
                fromServices = value;
                continue;
            }

            if (argument.Key == "PageModelType")
                pageModelType = argument.Value.Value as INamedTypeSymbol;
        }

        if (pageModelType is not null &&
            (SymbolFacts.ContainsTypeParameters(pageModelType) ||
             !SymbolFacts.IsAccessibleFromGeneratedCode(pageModelType, compilation)))
        {
            reportDiagnostic(Diagnostic.Create(
                MauiPageDiagnostics.InvalidPageModelType,
                location,
                pageType.ToDisplayString(),
                pageModelType.ToDisplayString()));
            return null;
        }

        IMethodSymbol? constructor = null;
        IParameterSymbol? routeParameter = null;
        if (!fromServices && pageModelType is null)
        {
            if (pageType.IsAbstract)
            {
                reportDiagnostic(Diagnostic.Create(
                    MauiPageDiagnostics.InvalidPageType,
                    location,
                    pageType.ToDisplayString(),
                    "must be concrete when the generator constructs the page"));
                return null;
            }

            constructor = SelectPageConstructor(pageType, routeType, location, reportDiagnostic);
            if (constructor is null)
                return null;

            routeParameter = SelectPageRouteParameter(constructor, routeType);
        }

        return new PageModel(pageType, routeType, fromServices, pageModelType, constructor, routeParameter, location);
    }

    private static bool CanDeferPageTypeValidation(INamedTypeSymbol pageType)
    {
        if (pageType.TypeKind != TypeKind.Class)
            return false;

        if (pageType.BaseType is { SpecialType: not SpecialType.System_Object })
            return false;

        return pageType.DeclaringSyntaxReferences
            .Select(static reference => reference.GetSyntax())
            .OfType<ClassDeclarationSyntax>()
            .Any(static declaration =>
                declaration.BaseList is null &&
                declaration.Modifiers.Any(SyntaxKind.PartialKeyword));
    }

    private static IMethodSymbol? SelectPageConstructor(
        INamedTypeSymbol pageType,
        INamedTypeSymbol routeType,
        Location? location,
        Action<Diagnostic> reportDiagnostic)
    {
        IMethodSymbol[] constructors = pageType.Constructors
            .Where(constructor => constructor.DeclaredAccessibility == Accessibility.Public)
            .ToArray();

        IMethodSymbol[] markedConstructors = constructors
            .Where(constructor => SymbolFacts.GetAttribute(
                constructor,
                MauiPageSymbols.ActivatorUtilitiesConstructorAttributeName) is not null)
            .ToArray();

        IMethodSymbol? selected = markedConstructors.Length switch
        {
            1 => markedConstructors[0],
            > 1 => null,
            _ => constructors.Length == 1 ? constructors[0] : null
        };

        if (selected is null)
        {
            reportDiagnostic(Diagnostic.Create(
                MauiPageDiagnostics.AmbiguousPageConstructor,
                location,
                pageType.ToDisplayString()));
            return null;
        }

        if (SymbolFacts.HasRequiredMembers(pageType) && !SymbolFacts.SetsRequiredMembers(selected))
        {
            reportDiagnostic(Diagnostic.Create(
                MauiPageDiagnostics.UnsetRequiredPageMembers,
                location,
                pageType.ToDisplayString()));
            return null;
        }

        if (SelectPageRouteParameter(selected, routeType) is null)
        {
            reportDiagnostic(Diagnostic.Create(
                MauiPageDiagnostics.MissingPageRouteParameter,
                location,
                pageType.ToDisplayString(),
                routeType.ToDisplayString()));
            return null;
        }

        return selected;
    }

    private static IParameterSymbol? SelectPageRouteParameter(IMethodSymbol constructor, INamedTypeSymbol routeType)
    {
        return constructor.Parameters
            .Where(parameter => SymbolFacts.IsAssignableTo(routeType, parameter.Type))
            .OrderBy(parameter => RouteParameterScore(routeType, parameter.Type))
            .FirstOrDefault();
    }

    private static int RouteParameterScore(INamedTypeSymbol routeType, ITypeSymbol parameterType)
    {
        if (SymbolEqualityComparer.Default.Equals(routeType, parameterType))
            return 0;

        if (parameterType.SpecialType == SpecialType.System_Object)
            return 1000;

        var distance = 1;
        for (INamedTypeSymbol? current = routeType.BaseType; current is not null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current, parameterType))
                return distance;

            distance++;
        }

        return 500;
    }
}

internal sealed class PageModel
{
    public PageModel(
        INamedTypeSymbol pageType,
        INamedTypeSymbol routeType,
        bool fromServices,
        INamedTypeSymbol? pageModelType,
        IMethodSymbol? constructor,
        IParameterSymbol? routeParameter,
        Location? location)
    {
        PageType = pageType;
        RouteType = routeType;
        FromServices = fromServices;
        PageModelType = pageModelType;
        Constructor = constructor;
        RouteParameter = routeParameter;
        Location = location;
    }

    public INamedTypeSymbol PageType { get; }

    public INamedTypeSymbol RouteType { get; }

    public bool FromServices { get; }

    public INamedTypeSymbol? PageModelType { get; }

    public IMethodSymbol? Constructor { get; }

    public IParameterSymbol? RouteParameter { get; }

    public Location? Location { get; }
}

internal static class MauiPageSourceEmitter
{
    internal const string GeneratedTypeName = "AppNavGenerated";
    internal const string PageModuleTypeName = "GeneratedMauiPageModule";
    internal const string MapPagesMethodName = "MapPages";
    internal const string GeneratedCodeAttributeName = "System.CodeDom.Compiler.GeneratedCodeAttribute";

    public static string Emit(string rootNamespace, ImmutableArray<string> mappings)
    {
        var builder = new StringBuilder();
        builder.AppendLine("// <auto-generated />");
        builder.AppendLine("#nullable enable");
        builder.AppendLine();
        builder.Append("namespace ").Append(SymbolFacts.NamespaceSyntax(rootNamespace)).AppendLine(";");
        builder.AppendLine();
        builder.Append("public static partial class ").AppendLine(GeneratedTypeName);
        builder.AppendLine("{");
        builder.Append("    public static global::AdamE.AppNav.Maui.IMauiRoutePageModule MauiPageModule { get; } = new ")
            .Append(PageModuleTypeName).AppendLine("();");
        builder.AppendLine();
        builder.Append("    [global::").Append(GeneratedCodeAttributeName).Append("(\"")
            .Append(typeof(MauiPageSourceGenerator).FullName).AppendLine("\", \"\")]");
        builder.Append("    private sealed class ").Append(PageModuleTypeName)
            .AppendLine(" : global::AdamE.AppNav.Maui.IMauiRoutePageModule");
        builder.AppendLine("    {");
        builder.Append("        public void ").Append(MapPagesMethodName)
            .AppendLine("(global::AdamE.AppNav.Maui.MauiRoutePageRegistry pages)");
        builder.AppendLine("        {");

        foreach (string mapping in mappings)
            builder.Append(mapping);

        builder.AppendLine("        }");
        builder.AppendLine("    }");
        builder.AppendLine("}");
        return builder.ToString();
    }

    public static string EmitMapping(PageModel page)
    {
        var builder = new StringBuilder();
        EmitPageMapping(builder, page);
        return builder.ToString();
    }

    private static void EmitPageMapping(StringBuilder builder, PageModel page)
    {
        string routeTypeName = SymbolFacts.TypeName(page.RouteType);
        string pageTypeName = SymbolFacts.TypeName(page.PageType);
        if (page.PageModelType is not null)
        {
            string pageModelTypeName = SymbolFacts.TypeName(page.PageModelType);
            builder.AppendLine("            pages.MapPage<" + routeTypeName + ">(static (services, route) =>");
            builder.AppendLine("            {");
            builder.AppendLine("                var page = global::Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<" +
                               pageTypeName + ">(services);");
            builder.AppendLine("                page.BindingContext ??= global::Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<" +
                               pageModelTypeName + ">(services);");
            builder.AppendLine("                return page;");
            builder.AppendLine("            });");
            return;
        }

        if (page.FromServices)
        {
            builder.AppendLine("            pages.MapPageFromServices<" + routeTypeName + ", " + pageTypeName + ">();");
            return;
        }

        IMethodSymbol constructor = page.Constructor!;
        // Preserve the generator's constructor selection during C# overload resolution.
        bool bindSelectedOverload = page.PageType.InstanceConstructors.Length > 1;
        string arguments = string.Join(", ", constructor.Parameters.Select(parameter =>
        {
            string expression = EmitConstructorArgument(page, parameter);
            return bindSelectedOverload
                ? SymbolFacts.CastConstructorArgument(parameter, expression)
                : expression;
        }));

        builder.AppendLine("            pages.MapPage<" + routeTypeName + ">(static (services, route) =>");
        builder.AppendLine("                new " + pageTypeName + "(" + arguments + "));");
    }

    private static string EmitConstructorArgument(PageModel page, IParameterSymbol parameter)
    {
        if (SymbolEqualityComparer.Default.Equals(parameter, page.RouteParameter))
            return "route";

        if (parameter.Type.ToDisplayString() == "System.IServiceProvider")
            return "services";

        if (parameter.HasExplicitDefaultValue || parameter.IsOptional)
            return EmitOptionalArgument(parameter);

        return "global::Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<" +
               SymbolFacts.TypeName(parameter.Type) + ">(services)";
    }

    private static string EmitOptionalArgument(IParameterSymbol parameter)
    {
        ITypeSymbol type = SymbolFacts.GetConstructorParameterType(parameter);
        bool isDynamic = type.TypeKind == TypeKind.Dynamic;
        string lookupType = isDynamic ? "object" : SymbolFacts.TypeName(type);
        string fallback = parameter.HasExplicitDefaultValue
            ? ConstantEmitter.Emit(type, parameter.ExplicitDefaultValue)
            : "default(" + lookupType + ")";

        // IServiceProvider returns object, so these types can only use their defaults.
        if (type.IsRefLikeType || type.TypeKind is TypeKind.Pointer or TypeKind.FunctionPointer)
            return fallback;

        string argumentType = isDynamic
            ? "object?"
            : SymbolFacts.TypeNameWithNullability(type);
        string service = "service" + parameter.Ordinal.ToString(CultureInfo.InvariantCulture);
        return "services.GetService(typeof(" + lookupType + ")) is { } " + service +
               " ? (" + argumentType + ")" + service + " : (" + argumentType + ")(" + fallback + ")";
    }
}
