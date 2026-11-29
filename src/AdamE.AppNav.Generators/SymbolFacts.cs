using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace AdamE.AppNav.Generators;

internal static class SymbolFacts
{
    private static readonly SymbolDisplayFormat FullyQualifiedNullableTypeFormat =
        SymbolDisplayFormat.FullyQualifiedFormat.WithMiscellaneousOptions(
            SymbolDisplayFormat.FullyQualifiedFormat.MiscellaneousOptions |
            SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    public static bool InheritsFrom(ITypeSymbol? type, INamedTypeSymbol baseType)
    {
        for (ITypeSymbol? current = type; current is not null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current, baseType))
                return true;
        }

        return false;
    }

    public static AttributeData? GetAttribute(ISymbol symbol, string metadataName)
    {
        return symbol.GetAttributes()
            .FirstOrDefault(attribute => IsAttribute(attribute, metadataName));
    }

    public static IEnumerable<AttributeData> GetAttributes(ISymbol symbol, string metadataName)
    {
        return symbol.GetAttributes()
            .Where(attribute => IsAttribute(attribute, metadataName));
    }

    private static bool IsAttribute(AttributeData attribute, string metadataName)
    {
        INamedTypeSymbol? attributeClass = attribute.AttributeClass;
        if (attributeClass is null)
            return false;

        return attributeClass.ToDisplayString() == metadataName ||
               attributeClass.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) == "global::" + metadataName;
    }

    public static Location? GetLocation(ISymbol symbol, AttributeData? attribute = null)
    {
        SyntaxReference? syntaxReference = attribute?.ApplicationSyntaxReference;
        return syntaxReference?.GetSyntax().GetLocation() ?? symbol.Locations.FirstOrDefault();
    }

    public static AttributeData? GetGeneratorAttribute(GeneratorAttributeSyntaxContext context, string metadataName)
    {
        // A partial type can appear in multiple callbacks if the marker is duplicated.
        // Analyze it at the first application, as when discovering the type by symbol.
        AttributeData? attribute = GetAttribute(context.TargetSymbol, metadataName);
        SyntaxReference? reference = attribute?.ApplicationSyntaxReference;
        return reference is not null &&
               reference.SyntaxTree == context.TargetNode.SyntaxTree &&
               context.TargetNode.Span.Contains(reference.Span)
            ? attribute
            : null;
    }

    public static bool ContainsTypeParameters(INamedTypeSymbol type)
    {
        for (INamedTypeSymbol? current = type; current is not null; current = current.ContainingType)
        {
            if (current.TypeParameters.Length > 0)
                return true;
        }

        return false;
    }

    public static bool IsAccessibleFromGeneratedCode(INamedTypeSymbol type, Compilation compilation)
    {
        for (INamedTypeSymbol? current = type; current is not null; current = current.ContainingType)
        {
            if (current.IsFileLocal)
                return false;
        }

        return compilation.IsSymbolAccessibleWithin(type, compilation.Assembly);
    }

    public static bool HasRequiredMembers(INamedTypeSymbol type)
    {
        for (INamedTypeSymbol? current = type; current is not null; current = current.BaseType)
        {
            if (current.GetMembers().Any(static member =>
                member is IPropertySymbol { IsRequired: true } or IFieldSymbol { IsRequired: true }))
                return true;
        }

        return false;
    }

    public static bool SetsRequiredMembers(IMethodSymbol constructor)
    {
        return GetAttribute(constructor, "System.Diagnostics.CodeAnalysis.SetsRequiredMembersAttribute") is not null;
    }

    public static string TypeName(ITypeSymbol type)
    {
        return type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
    }

    public static string TypeNameWithNullability(ITypeSymbol type)
    {
        return type.ToDisplayString(FullyQualifiedNullableTypeFormat);
    }

    public static ITypeSymbol GetConstructorParameterType(IParameterSymbol parameter)
    {
        // Generated files enable nullable annotations. Oblivious parameters can accept null.
        ITypeSymbol type = parameter.Type;
        return type.IsReferenceType && parameter.NullableAnnotation == NullableAnnotation.None
            ? type.WithNullableAnnotation(NullableAnnotation.Annotated)
            : type;
    }

    public static string CastConstructorArgument(IParameterSymbol parameter, string expression)
    {
        // A dynamic argument would defer overload resolution to runtime.
        ITypeSymbol type = GetConstructorParameterType(parameter);
        string typeName = type.TypeKind == TypeKind.Dynamic ? "object?" : TypeNameWithNullability(type);
        return "(" + typeName + ")(" + expression + ")";
    }

    public static string Identifier(string name)
    {
        return SyntaxFacts.IsValidIdentifier(name) &&
               SyntaxFacts.GetKeywordKind(name) == SyntaxKind.None &&
               SyntaxFacts.GetContextualKeywordKind(name) == SyntaxKind.None
            ? name
            : "@" + name;
    }

    public static string NamespaceSyntax(string namespaceName)
    {
        // Escape only the source spelling. Metadata names use the original segments.
        string[] parts = namespaceName.Split('.');
        for (var index = 0; index < parts.Length; index++)
        {
            if (SyntaxFacts.GetKeywordKind(parts[index]) != SyntaxKind.None)
                parts[index] = "@" + parts[index];
        }

        return string.Join(".", parts);
    }

    public static bool IsAssignableTo(ITypeSymbol source, ITypeSymbol target)
    {
        if (SymbolEqualityComparer.Default.Equals(source, target))
            return true;

        if (target.SpecialType == SpecialType.System_Object)
            return true;

        for (ITypeSymbol? current = source.BaseType; current is not null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current, target))
                return true;
        }

        return source.AllInterfaces.Any(interfaceType => SymbolEqualityComparer.Default.Equals(interfaceType, target));
    }
}
