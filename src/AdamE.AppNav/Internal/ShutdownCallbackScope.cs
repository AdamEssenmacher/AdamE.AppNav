namespace AdamE.AppNav.Internal;

// Tracks callbacks that hold a shutdown drain open, independently of navigation operation admission.
internal sealed class ShutdownCallbackScope : IDisposable
{
    private static readonly AsyncLocal<ShutdownCallbackScope?> Current = new();

    private readonly ShutdownCallbackScope? _parent;
    private object? _owner;

    public ShutdownCallbackScope(object owner)
    {
        _owner = owner;
        _parent = Current.Value;
        Current.Value = this;
    }

    public static bool IsActiveFor(object owner)
    {
        for (ShutdownCallbackScope? scope = Current.Value; scope is not null; scope = scope._parent)
        {
            if (ReferenceEquals(Volatile.Read(ref scope._owner), owner))
                return true;
        }

        return false;
    }

    public void Dispose()
    {
        // Work that captured the callback context can outlive the callback itself.
        Interlocked.Exchange(ref _owner, null);
        Current.Value = _parent;
    }
}
