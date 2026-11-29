namespace AdamE.AppNav.Routing;

internal enum RouteQueryCollectionMaterialization
{
    Array,
    List
}

internal static class QueryCollectionShape
{
    // Array rank and element restrictions belong to the binding policy.
    public static Type? GetElementType(Type type, out RouteQueryCollectionMaterialization materialization)
    {
        materialization = RouteQueryCollectionMaterialization.Array;
        if (type.IsArray)
            return type.GetElementType();

        if (!type.IsGenericType ||
            GetGenericMaterialization(type.GetGenericTypeDefinition(), static (definition, supported) =>
                definition == supported) is not { } genericMaterialization)
            return null;

        materialization = genericMaterialization;
        return type.GetGenericArguments()[0];
    }

    public static RouteQueryCollectionMaterialization? GetGenericMaterialization<TDefinition>(
        TDefinition definition,
        Func<TDefinition, Type, bool> matches)
    {
        if (matches(definition, typeof(List<>)))
            return RouteQueryCollectionMaterialization.List;

        return matches(definition, typeof(IEnumerable<>)) ||
               matches(definition, typeof(IReadOnlyCollection<>)) ||
               matches(definition, typeof(IReadOnlyList<>)) ||
               matches(definition, typeof(ICollection<>)) ||
               matches(definition, typeof(IList<>))
            ? RouteQueryCollectionMaterialization.Array
            : null;
    }
}
