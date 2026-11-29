using System.Globalization;

namespace AdamE.AppNav.Routing;

internal static class RouteParameterName
{
    public static string? GetValidationError(string name, string segment)
    {
        if (IsValid(name))
            return null;

        return $"Route parameter name in segment '{segment}' must be nonempty and contain only " +
               "Unicode letters, letter numbers, decimal digits, combining marks, underscores, or hyphens.";
    }

    private static bool IsValid(string name)
    {
        if (name.Length == 0)
            return false;

        for (int index = 0; index < name.Length; index++)
        {
            if (name[index] is '_' or '-')
                continue;

            UnicodeCategory category = CharUnicodeInfo.GetUnicodeCategory(name, index);
            if (category is not (UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or
                UnicodeCategory.TitlecaseLetter or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter or
                UnicodeCategory.LetterNumber or UnicodeCategory.DecimalDigitNumber or
                UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark))
                return false;

            if (char.IsSurrogatePair(name, index))
                index++;
        }

        return true;
    }
}
