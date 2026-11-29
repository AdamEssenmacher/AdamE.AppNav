using System.Globalization;

namespace AdamE.AppNav.Routing;

internal sealed class RouteValueCodecRegistry
{
    private readonly IReadOnlyDictionary<Type, IRouteValueCodec> _codecs;

    public RouteValueCodecRegistry(IReadOnlyDictionary<Type, IRouteValueCodec> codecs)
    {
        _codecs = new Dictionary<Type, IRouteValueCodec>(codecs);
    }

    public bool Contains(Type type)
    {
        return _codecs.ContainsKey(Normalize(type));
    }

    public T Convert<T>(string value, string name)
    {
        return (T)Convert(value, typeof(T), name)!;
    }

    public object? Convert(string value, Type targetType, string name)
    {
        Type conversionType = Normalize(targetType);
        if (!_codecs.TryGetValue(conversionType, out IRouteValueCodec? codec))
            throw new NotSupportedException(
                $"Route value type '{conversionType.FullName}' has no registered codec.");

        try
        {
            return codec.Parse(value);
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException)
        {
            throw new FormatException(
                $"Route value '{name}' could not be converted to {conversionType.Name}.",
                ex);
        }
    }

    public object ConvertMany(
        IReadOnlyList<string> values,
        Type elementType,
        RouteQueryCollectionMaterialization materialization,
        string name)
    {
        Type conversionType = Normalize(elementType);
        if (!_codecs.TryGetValue(conversionType, out IRouteValueCodec? codec))
            throw new NotSupportedException(
                $"Route value type '{conversionType.FullName}' has no registered codec.");

        try
        {
            return codec.ParseMany(values, materialization);
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException)
        {
            throw new FormatException(
                $"Route value '{name}' could not be converted to {conversionType.Name}.",
                ex);
        }
    }

    public string Format(object value, string name)
    {
        ArgumentNullException.ThrowIfNull(value);
        return Format(value, value.GetType(), name);
    }

    public string Format(object value, Type declaredType, string name)
    {
        ArgumentNullException.ThrowIfNull(value);

        Type valueType = Normalize(declaredType);
        if (!_codecs.TryGetValue(valueType, out IRouteValueCodec? codec))
            throw new NotSupportedException(
                $"Route value type '{valueType.FullName}' has no registered codec.");

        if (!valueType.IsInstanceOfType(value))
            throw new FormatException(
                $"Route value '{name}' could not be formatted as {valueType.FullName}. " +
                $"The supplied value has type {value.GetType().FullName}.");

        try
        {
            return codec.Format(value) ?? throw new InvalidOperationException(
                $"The route value codec for '{valueType.FullName}' returned null while formatting '{name}'.");
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException)
        {
            throw new FormatException(
                $"Route value '{name}' could not be formatted as {valueType.Name}.",
                ex);
        }
    }

    internal static Type Normalize(Type type)
    {
        ArgumentNullException.ThrowIfNull(type);
        return Nullable.GetUnderlyingType(type) ?? type;
    }
}

internal sealed class RouteValueCodecCollection
{
    private readonly Dictionary<Type, IRouteValueCodec> _codecs = CreateBuiltIns();

    public bool Contains(Type type)
    {
        return _codecs.ContainsKey(RouteValueCodecRegistry.Normalize(type));
    }

    public void Add<TValue>(Func<string, TValue> parse, Func<TValue, string> format)
    {
        ArgumentNullException.ThrowIfNull(parse);
        ArgumentNullException.ThrowIfNull(format);

        Type valueType = typeof(TValue);
        if (Nullable.GetUnderlyingType(valueType) is not null)
            throw new ArgumentException(
                $"Register the non-nullable underlying type for '{valueType.FullName}'.",
                nameof(TValue));

        if (valueType.ContainsGenericParameters)
            throw new ArgumentException("Open generic route value codecs are not supported.", nameof(TValue));

        if (!_codecs.TryAdd(valueType, new RouteValueCodec<TValue>(parse, format)))
            throw new InvalidOperationException(
                $"A route value codec for '{valueType.FullName}' is already registered.");
    }

    public void AddEnum<TEnum>()
        where TEnum : struct, Enum
    {
        if (_codecs.ContainsKey(typeof(TEnum)))
            return;

        _codecs.Add(
            typeof(TEnum),
            new RouteValueCodec<TEnum>(
                EnumRouteValue<TEnum>.Parse,
                EnumRouteValue<TEnum>.Format));
    }

    public RouteValueCodecRegistry Build()
    {
        return new RouteValueCodecRegistry(_codecs);
    }

    private static Dictionary<Type, IRouteValueCodec> CreateBuiltIns()
    {
        var codecs = new Dictionary<Type, IRouteValueCodec>();
        Add(codecs, static value => value, static value => value);
        Add(codecs, bool.Parse, static value => value.ToString());
        Add(codecs, static value => byte.Parse(value, NumberStyles.Integer, CultureInfo.InvariantCulture),
            static value => value.ToString(CultureInfo.InvariantCulture));
        Add(codecs, static value => sbyte.Parse(value, NumberStyles.Integer, CultureInfo.InvariantCulture),
            static value => value.ToString(CultureInfo.InvariantCulture));
        Add(codecs, static value => short.Parse(value, NumberStyles.Integer, CultureInfo.InvariantCulture),
            static value => value.ToString(CultureInfo.InvariantCulture));
        Add(codecs, static value => ushort.Parse(value, NumberStyles.Integer, CultureInfo.InvariantCulture),
            static value => value.ToString(CultureInfo.InvariantCulture));
        Add(codecs, static value => int.Parse(value, NumberStyles.Integer, CultureInfo.InvariantCulture),
            static value => value.ToString(CultureInfo.InvariantCulture));
        Add(codecs, static value => uint.Parse(value, NumberStyles.Integer, CultureInfo.InvariantCulture),
            static value => value.ToString(CultureInfo.InvariantCulture));
        Add(codecs, static value => long.Parse(value, NumberStyles.Integer, CultureInfo.InvariantCulture),
            static value => value.ToString(CultureInfo.InvariantCulture));
        Add(codecs, static value => ulong.Parse(value, NumberStyles.Integer, CultureInfo.InvariantCulture),
            static value => value.ToString(CultureInfo.InvariantCulture));
        Add(codecs, static value => decimal.Parse(value, NumberStyles.Number, CultureInfo.InvariantCulture),
            static value => value.ToString(CultureInfo.InvariantCulture));
        Add(codecs, static value => float.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture),
            static value => value.ToString("R", CultureInfo.InvariantCulture));
        Add(codecs, static value => double.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture),
            static value => value.ToString("R", CultureInfo.InvariantCulture));
        Add(codecs, Guid.Parse, static value => value.ToString());
        return codecs;
    }

    private static void Add<TValue>(
        IDictionary<Type, IRouteValueCodec> codecs,
        Func<string, TValue> parse,
        Func<TValue, string> format)
    {
        codecs.Add(typeof(TValue), new RouteValueCodec<TValue>(parse, format));
    }
}

internal static class EnumRouteValue<TEnum> where TEnum : struct, Enum
{
    private static readonly string[] Names = Enum.GetNames<TEnum>();
    private static readonly bool IsFlags = typeof(TEnum).IsDefined(typeof(FlagsAttribute), inherit: false);
    private static readonly bool IsSigned = Type.GetTypeCode(Enum.GetUnderlyingType(typeof(TEnum)))
        is TypeCode.SByte or TypeCode.Int16 or TypeCode.Int32 or TypeCode.Int64;
    private static readonly ulong[] DeclaredFlags = IsFlags ? Array.ConvertAll(Enum.GetValues<TEnum>(), ToBits) : [];

    public static TEnum Parse(string value)
    {
        if (TryParseName(value, out TEnum result))
            return result;

        if (IsFlags && value.Length == value.AsSpan().Trim().Length)
        {
            if (value.Contains(','))
                return ParseFlagNames(value);

            // Preserve valid numeric spellings already emitted into canonical URIs.
            if (Enum.TryParse(value, out result) && result.ToString() == value && IsFlagCombination(result))
                return result;
        }

        throw InvalidValue(value);
    }

    public static string Format(TEnum value)
    {
        string formatted = value.ToString();
        if (IsFlags ? IsFlagCombination(value) : Enum.IsDefined(value))
            return formatted;

        throw InvalidValue(formatted);
    }

    private static TEnum ParseFlagNames(ReadOnlySpan<char> value)
    {
        ulong bits = 0;
        foreach (Range range in value.Split(','))
        {
            if (!TryParseName(value[range].Trim(), out TEnum flag))
                throw InvalidValue(value.ToString());

            bits |= ToBits(flag);
        }

        return (TEnum)Enum.ToObject(typeof(TEnum), bits);
    }

    private static bool TryParseName(ReadOnlySpan<char> value, out TEnum result)
    {
        string? matchingName = null;
        foreach (string name in Names)
        {
            if (value.SequenceEqual(name))
                return Enum.TryParse(name, out result);

            if (matchingName is null && value.Equals(name, StringComparison.OrdinalIgnoreCase))
                matchingName = name;
        }

        return Enum.TryParse(matchingName, out result);
    }

    private static bool IsFlagCombination(TEnum value)
    {
        ulong bits = ToBits(value);
        ulong combined = 0;
        foreach (ulong flag in DeclaredFlags)
        {
            if ((bits & flag) == flag)
                combined |= flag;
        }

        return combined == bits;
    }

    private static ulong ToBits(TEnum value) =>
        IsSigned
            ? unchecked((ulong)System.Convert.ToInt64(value, CultureInfo.InvariantCulture))
            : System.Convert.ToUInt64(value, CultureInfo.InvariantCulture);

    private static FormatException InvalidValue(string value) =>
        new($"'{value}' is not a valid {typeof(TEnum).Name} value.");
}

internal interface IRouteValueCodec
{
    object? Parse(string value);

    object ParseMany(
        IReadOnlyList<string> values,
        RouteQueryCollectionMaterialization materialization);

    string Format(object value);
}

internal sealed class RouteValueCodec<TValue>(
    Func<string, TValue> parse,
    Func<TValue, string> format) : IRouteValueCodec
{
    public object? Parse(string value)
    {
        return parse(value);
    }

    public object ParseMany(
        IReadOnlyList<string> values,
        RouteQueryCollectionMaterialization materialization)
    {
        var parsed = new TValue[values.Count];
        for (var index = 0; index < values.Count; index++)
            parsed[index] = parse(values[index]);

        return materialization == RouteQueryCollectionMaterialization.List
            ? new List<TValue>(parsed)
            : parsed;
    }

    public string Format(object value)
    {
        return format((TValue)value);
    }
}

internal static class RouteValueFormatting
{
    public static string? Format(object? value, string name, RouteValueCodecRegistry codecs)
    {
        return value is null ? null : codecs.Format(value, name);
    }

    public static string? Format(
        object? value,
        Type declaredType,
        string name,
        RouteValueCodecRegistry codecs)
    {
        ArgumentNullException.ThrowIfNull(declaredType);
        return value is null ? null : codecs.Format(value, declaredType, name);
    }

    public static IEnumerable<string?> FormatMany(
        object? value,
        string name,
        RouteValueCodecRegistry codecs,
        Type? collectionElementType = null)
    {
        if (collectionElementType is not null)
        {
            if (value is null)
            {
                yield return null;
                yield break;
            }

            if (value is not System.Collections.IEnumerable collection)
                throw new InvalidOperationException(
                    $"Route query value '{name}' must be a supported collection.");

            foreach (object? item in collection)
                yield return item is null ? null : codecs.Format(item, collectionElementType, name);

            yield break;
        }

        switch (value)
        {
            case null or string:
                yield return Format(value, name, codecs);
                yield break;
            case System.Collections.IEnumerable enumerable:
                foreach (object? item in enumerable)
                    yield return Format(item, name, codecs);
                yield break;
            default:
                yield return Format(value, name, codecs);
                yield break;
        }
    }

    public static IEnumerable<string?> FormatMany(
        object? value,
        Type declaredType,
        string name,
        RouteValueCodecRegistry codecs,
        Type? collectionElementType = null)
    {
        ArgumentNullException.ThrowIfNull(declaredType);

        if (collectionElementType is null)
        {
            yield return Format(value, declaredType, name, codecs);
            yield break;
        }

        if (value is null)
        {
            yield return null;
            yield break;
        }

        if (value is not System.Collections.IEnumerable collection)
            throw new InvalidOperationException(
                $"Route query value '{name}' must be a supported collection.");

        foreach (object? item in collection)
            yield return item is null ? null : codecs.Format(item, collectionElementType, name);
    }
}
