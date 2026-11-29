using System;
using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace AdamE.AppNav.Generators;

internal static class ConstantEmitter
{
    public static string Emit(ITypeSymbol type, object? value)
    {
        if (value is null)
            return type.IsValueType ? "default(" + SymbolFacts.TypeName(type) + ")" : "null";

        ITypeSymbol valueType = type;
        if (valueType.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
            valueType = ((INamedTypeSymbol)valueType).TypeArguments[0];

        if (valueType.TypeKind == TypeKind.Enum)
        {
            string enumTypeName = SymbolFacts.TypeName(valueType);
            ITypeSymbol underlyingType = ((INamedTypeSymbol)valueType).EnumUnderlyingType!;
            if (underlyingType.SpecialType is SpecialType.System_Byte or
                SpecialType.System_UInt16 or
                SpecialType.System_UInt32 or
                SpecialType.System_UInt64)
            {
                string suffix = underlyingType.SpecialType == SpecialType.System_UInt64 ? "UL" : "U";
                return "(" + enumTypeName + ")" +
                       Convert.ToUInt64(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture) + suffix;
            }

            string literal = Convert.ToInt64(value, CultureInfo.InvariantCulture)
                .ToString(CultureInfo.InvariantCulture);
            return "(" + enumTypeName + ")(" + literal + ")";
        }

        switch (value)
        {
            case string text:
                return SymbolDisplay.FormatLiteral(text, quote: true);
            case char ch:
                return SymbolDisplay.FormatLiteral(ch, quote: true);
            case bool boolean:
                return boolean ? "true" : "false";
            case float single:
                if (float.IsNaN(single))
                    return "global::System.Single.NaN";
                if (float.IsPositiveInfinity(single))
                    return "global::System.Single.PositiveInfinity";
                if (float.IsNegativeInfinity(single))
                    return "global::System.Single.NegativeInfinity";
                if (IsNegativeZero(single))
                    return "-0.0f";

                // Use explicit round-trip precision for older compiler hosts.
                return single.ToString("G9", CultureInfo.InvariantCulture) + "f";
            case double dbl:
                if (double.IsNaN(dbl))
                    return "global::System.Double.NaN";
                if (double.IsPositiveInfinity(dbl))
                    return "global::System.Double.PositiveInfinity";
                if (double.IsNegativeInfinity(dbl))
                    return "global::System.Double.NegativeInfinity";
                if (IsNegativeZero(dbl))
                    return "-0.0d";

                // "R" can lose precision on .NET Framework.
                return dbl.ToString("G17", CultureInfo.InvariantCulture) + "d";
            case decimal dec:
                return dec.ToString(CultureInfo.InvariantCulture) + "m";
            case DateTime dateTime:
                return "new global::System.DateTime(" + dateTime.Ticks.ToString(CultureInfo.InvariantCulture) + "L)";
            case long integer:
                return integer.ToString(CultureInfo.InvariantCulture) + "L";
            case ulong integer:
                return integer.ToString(CultureInfo.InvariantCulture) + "UL";
            default:
                return Convert.ToString(value, CultureInfo.InvariantCulture) ??
                       "default(" + SymbolFacts.TypeName(type) + ")";
        }
    }

    // .NET Framework formatting drops the sign of negative zero.
    private static bool IsNegativeZero(double value) =>
        BitConverter.DoubleToInt64Bits(value) == long.MinValue;
}
