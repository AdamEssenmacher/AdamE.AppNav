namespace AdamE.AppNav.Routing;

internal sealed class RouteConstraintRegistry
{
    private readonly IReadOnlyDictionary<string, RouteConstraint> _constraints;

    private RouteConstraintRegistry(IReadOnlyDictionary<string, RouteConstraint> constraints)
    {
        _constraints = constraints;
    }

    public static RouteConstraintRegistry BuiltIn { get; } = new(BuiltInRouteConstraints.Definitions);

    public bool Contains(string name)
    {
        return _constraints.ContainsKey(name);
    }

    public RouteConstraintRegistry AddCustom(
        string name,
        Func<string, bool> matches,
        IEnumerable<string>? disjointWith)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(matches);

        if (_constraints.ContainsKey(name))
        {
            string message = BuiltInRouteConstraints.Definitions.ContainsKey(name)
                ? $"Route constraint '{name}' is built in and cannot be redefined."
                : $"Route constraint '{name}' is already registered.";
            throw new ArgumentException(message, nameof(name));
        }

        var disjointNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (disjointWith is not null)
            foreach (string disjointName in disjointWith)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(disjointName);
                disjointNames.Add(disjointName);
            }

        var constraints = new Dictionary<string, RouteConstraint>(_constraints, StringComparer.OrdinalIgnoreCase)
        {
            [name] = new(matches, disjointNames)
        };

        return new RouteConstraintRegistry(constraints);
    }

    public bool Satisfies(string value, string? constraintName)
    {
        if (constraintName is null)
            return true;

        return _constraints.TryGetValue(constraintName, out RouteConstraint? constraint) &&
               constraint.Matches(value);
    }

    public bool CanOverlap(string? leftName, RouteConstraintRegistry rightRegistry, string? rightName)
    {
        if (leftName is null || rightName is null)
            return true;

        if (StringComparer.OrdinalIgnoreCase.Equals(leftName, rightName))
            return true;

        RouteConstraint left = Get(leftName);
        RouteConstraint right = rightRegistry.Get(rightName);

        return !RouteConstraint.AreDisjoint(leftName, left, rightName, right);
    }

    private RouteConstraint Get(string name)
    {
        return _constraints.TryGetValue(name, out RouteConstraint? constraint)
            ? constraint
            : throw new InvalidOperationException($"Route constraint '{name}' is not registered.");
    }
}
