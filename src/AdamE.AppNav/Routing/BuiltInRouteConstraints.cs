using System.Globalization;

namespace AdamE.AppNav.Routing;

internal static class BuiltInRouteConstraints
{
    // Declare only proven disjoint pairs, once in either direction. For example,
    // the N-format GUID 00000000000000000000000000000001 also matches all three numeric constraints.
    public static IReadOnlyDictionary<string, RouteConstraint> Definitions { get; } =
        new Dictionary<string, RouteConstraint>(StringComparer.OrdinalIgnoreCase)
        {
            ["int"] = Define(value =>
                int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)),
            ["long"] = Define(value =>
                long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)),
            ["guid"] = Define(value => Guid.TryParse(value, out _)),
            ["bool"] = Define(value => bool.TryParse(value, out _), "int", "long", "decimal", "guid"),
            ["decimal"] = Define(value =>
                decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out _)),
            ["alpha"] = Define(value => value.Length > 0 && value.All(char.IsLetter), "int", "long", "decimal")
        };

    // The generator has no predicates or disjoint declarations for custom constraints.
    public static bool MaySatisfyLiteral(string literal, string? name)
    {
        return name is null || !Definitions.TryGetValue(name, out RouteConstraint? constraint) ||
               constraint.Matches(literal);
    }

    public static bool CanOverlap(string? leftName, string? rightName)
    {
        return leftName is null || rightName is null ||
               !Definitions.TryGetValue(leftName, out RouteConstraint? left) ||
               !Definitions.TryGetValue(rightName, out RouteConstraint? right) ||
               !RouteConstraint.AreDisjoint(leftName, left, rightName, right);
    }

    private static RouteConstraint Define(Func<string, bool> matches, params string[] disjointWith)
    {
        return new RouteConstraint(matches, new HashSet<string>(disjointWith, StringComparer.OrdinalIgnoreCase));
    }
}

internal sealed class RouteConstraint
{
    private readonly HashSet<string> _disjointWith;

    public RouteConstraint(Func<string, bool> matches, HashSet<string> disjointWith)
    {
        Matches = matches;
        _disjointWith = disjointWith;
    }

    public Func<string, bool> Matches { get; }

    public static bool AreDisjoint(string leftName, RouteConstraint left, string rightName, RouteConstraint right)
    {
        return left._disjointWith.Contains(rightName) || right._disjointWith.Contains(leftName);
    }
}
