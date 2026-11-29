using AdamE.AppNav.State;

namespace AdamE.AppNav.Planning;

internal sealed class ContextualStackTail<TRoute>(
    Func<TRoute, string> getSlotId,
    Func<TRoute, string?> getScopeKey)
    where TRoute : AppRoute
{
    public void AppendTail(List<RouteEntry> entries, IReadOnlyList<RouteEntry> tailEntries)
    {
        foreach (RouteEntry tailEntry in tailEntries)
        {
            int matchIndex = FindMatchingEntryIndex(entries, tailEntry);
            if (matchIndex >= 0)
            {
                entries[matchIndex] = tailEntry;
                entries.RemoveRange(matchIndex + 1, entries.Count - matchIndex - 1);
                continue;
            }

            entries.Add(tailEntry);
        }
    }

    private bool ShouldReplaceWith(RouteEntry existingEntry, RouteEntry replacementEntry)
    {
        return StringComparer.Ordinal.Equals(existingEntry.Id, replacementEntry.Id) ||
               AreSameSlot(existingEntry, replacementEntry);
    }

    private int FindMatchingEntryIndex(List<RouteEntry> entries, RouteEntry replacementEntry)
    {
        for (var i = 0; i < entries.Count; i++)
            if (ShouldReplaceWith(entries[i], replacementEntry))
                return i;

        return -1;
    }

    private bool AreSameSlot(RouteEntry left, RouteEntry right)
    {
        if (left.Route is not TRoute leftRoute || right.Route is not TRoute rightRoute) return false;

        string leftSlotId = getSlotId(leftRoute);
        string rightSlotId = getSlotId(rightRoute);
        return !string.IsNullOrWhiteSpace(leftSlotId) &&
               !string.IsNullOrWhiteSpace(rightSlotId) &&
               StringComparer.Ordinal.Equals(leftSlotId, rightSlotId);
    }

    public bool IsEligible(
        TRoute currentRootRoute,
        TRoute targetRoute,
        ContextualStackEligibility contextualEligibility)
    {
        return contextualEligibility switch
        {
            ContextualStackEligibility.AnyScope => true,
            ContextualStackEligibility.MatchingScope => HasMatchingScope(currentRootRoute, targetRoute),
            _ => false
        };
    }

    private bool HasMatchingScope(TRoute currentRootRoute, TRoute targetRoute)
    {
        string? currentScope = getScopeKey(currentRootRoute);
        string? targetScope = getScopeKey(targetRoute);

        return !string.IsNullOrWhiteSpace(currentScope) &&
               !string.IsNullOrWhiteSpace(targetScope) &&
               StringComparer.Ordinal.Equals(currentScope, targetScope);
    }
}
