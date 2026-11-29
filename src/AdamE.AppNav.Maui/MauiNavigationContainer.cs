using Microsoft.Maui.Controls;

namespace AdamE.AppNav.Maui;

internal static class MauiNavigationContainer
{
    public static bool IsContainer(Page? page, IReadOnlyDictionary<Page, IMauiBranchHost>? branchHosts)
    {
        return page is not null &&
               (page is NavigationPage or TabbedPage or FlyoutPage or Shell ||
                branchHosts?.ContainsKey(page) == true);
    }
}
