namespace AdamE.AppNav.Routing;

internal static class RouteQueryFormatter
{
    internal static void AppendValues(
        List<string> query,
        string name,
        IEnumerable<string?> values,
        bool omitWhenNull)
    {
        foreach (string? value in values)
            AppendValue(query, name, value, omitWhenNull);
    }

    internal static string Complete(
        string path,
        List<string> query,
        IReadOnlyList<MetadataQueryBinding> metadataBindings,
        IReadOnlyDictionary<string, object?>? metadata,
        RouteValueCodecRegistry codecs)
    {
        foreach (MetadataQueryBinding binding in metadataBindings)
        {
            object? metadataValue = null;
            metadata?.TryGetValue(binding.Name, out metadataValue);
            string? value = RouteValueFormatting.Format(metadataValue, binding.ValueType, binding.Name, codecs);
            AppendValue(query, binding.Name, value, binding.OmitWhenNull);
        }

        return query.Count == 0 ? path : $"{path}?{string.Join("&", query)}";
    }

    private static void AppendValue(List<string> query, string name, string? value, bool omitWhenNull)
    {
        if (value is not null || !omitWhenNull)
            query.Add($"{Uri.EscapeDataString(name)}={Uri.EscapeDataString(value ?? string.Empty)}");
    }
}

internal sealed record MetadataQueryBinding(string Name, Type ValueType, bool OmitWhenNull);
