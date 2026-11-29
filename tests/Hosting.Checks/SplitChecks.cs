using AdamE.AppNav.Leases;
using AdamE.AppNav.Oahu;
using AdamE.AppNav.Oahu.Hosting;
using AdamE.AppNav.State;
using AppNav.SwiftUI.Prototype;
using Oahu;
using Oahu.Testing;

// The wire carries a split's secondary column, mounts its entries, and releases them once a native Back closes it.
internal static class SplitChecks
{
    internal static async Task RunAsync(OahuTestLoop loop, Func<Action, Task> dispatch)
    {
        var leases = new RouteEntryLeaseRegistry(new LeaseHost(dispatch));
        using var presenter = ProbeRouter.CreatePresenter();
        await using var router = new ProbeRouter(presenter, leases, split: true);
        Dictionary<string, Oahu.OahuMount> mounts = [];
        NavigationShellViewModel? attached = null;
        List<Exception> reported = [];
        var shell = NavigationShellViewModel.Attach(presenter, leases, (entry, _, _) =>
        {
            var owner = attached ?? throw new InvalidOperationException("The shell mounted a screen before it attached.");
            var mount = loop.Mount<INavigationShellViewModel>(owner);
            mounts[entry.Id] = mount;
            return new(mount);
        }, dispatch, reported.Add, presentsSplits: true);
        attached = shell;
        Check(shell.PresentsSplits, "The SwiftUI-style shell must declare split support");
        try
        {
            var start = router.StartAsync();
            var home = await StagedAsync(shell, 0);
            Check(home.Split is { SplitId: "games", SecondaryId: "", SecondaryEntries.Count: 0, CompactColumn: "primary" } &&
                home.SelectedBranch == "home-stack" && !home.IsBranchHost, $"Split root on the wire: {home.Split}");
            Report(loop, shell, home, ["home"], [], "primary");
            await start.WaitAsync(TimeSpan.FromSeconds(5));

            var select = router.SelectGameAsync("game-a", "split-cover-a", default);
            var game = await StagedAsync(shell, home.Revision);
            var secondary = game.Split.SecondaryEntries.Single();
            Check(game.Split is { SecondaryId: "game-a-stack", CompactColumn: "secondary" } && secondary.EntryId == "game-a" &&
                mounts.TryGetValue("game-a", out var gameMount) && secondary.Mount == gameMount.Id,
                $"The secondary column was not mounted on the wire: {game.Split}");
            Report(loop, shell, game, ["home"], ["game-a"], "secondary");
            await select.WaitAsync(TimeSpan.FromSeconds(5));

            // Selecting another game replaces the column: its mount is staged and the old game's mount is released.
            var gameA = mounts["game-a"];
            var replace = router.SelectGameAsync("game-b", "", default);
            var switched = await StagedAsync(shell, game.Revision);
            Check(switched.Split is { SecondaryId: "game-b-stack" } && mounts.TryGetValue("game-b", out var gameBMount) &&
                switched.Split.SecondaryEntries.Single().Mount == gameBMount.Id && !gameA.IsDisposed,
                $"The replacement game was not mounted beside the old one before acceptance: {switched.Split}");
            Report(loop, shell, switched, ["home"], ["game-b"], "secondary");
            await replace.WaitAsync(TimeSpan.FromSeconds(5));
            await WaitUntilAsync(() => gameA.IsDisposed, () => "The replaced game's mount stayed attached");
            Check(!mounts["game-b"].IsDisposed && !mounts["home"].IsDisposed, "Replacing the game released a shown screen");

            // A collapsed window's Back from the game's root closes the column and releases its mount.
            Report(loop, shell, switched, ["home"], [], "primary");
            await WaitUntilAsync(() => router.Status.StartsWith("split[home]@primary history=4", StringComparison.Ordinal),
                () => $"Closing the secondary column did not reconcile: {router.Status}");
            await WaitUntilAsync(() => mounts["game-b"].IsDisposed && shell.Target.Current.Split.SecondaryEntries.Count == 0,
                () => "The closed column's mount stayed attached");
            Check(!mounts["home"].IsDisposed, "Closing the secondary column released Home");

            // A reading with a compact column the contract does not know is reported, not reconciled.
            var history = router.HistoryCount;
            var closed = shell.Target.Current;
            using (loop.NativeCall())
                _ = shell.Report(new(closed.Revision, closed.SelectedBranch, ["home"], "", [], [], "sideways"));
            await WaitUntilAsync(() => reported.Count == 1, () => "An unknown compact column was not reported");
            Check(reported[0] is ArgumentException && router.HistoryCount == history,
                $"An unknown compact column must fail the reading: {reported[0]}");
            reported.Clear();

            // A screen that does not map the split wire reports a split reading without its columns. The shell
            // names the gap instead of letting the presentation stall.
            using (loop.NativeCall())
                _ = shell.Report(new(closed.Revision, closed.SelectedBranch, ["home"], "", [], [], ""));
            await WaitUntilAsync(() => reported.Count == 1, () => "A split reading without its columns was not reported");
            Check(reported[0] is InvalidOperationException missing && missing.Message.Contains("split 'games'", StringComparison.Ordinal) &&
                missing.Message.Contains("CompactColumn", StringComparison.Ordinal) && router.HistoryCount == history,
                $"A split reading without its columns must fail clearly: {reported[0]}");
            reported.Clear();

            // A Back-history multi-pop from the game's root to the first Home page closes the column and pops Home too.
            // The presenter accepts it as one native gesture: the state the window shows.
            var more = router.PushHomePageAsync();
            var homeMore = await StagedAsync(shell, closed.Revision);
            Report(loop, shell, homeMore, ["home", "home-more"], [], "primary");
            await more.WaitAsync(TimeSpan.FromSeconds(5));
            var reselect = router.SelectGameAsync("game-a", "", default);
            var gameAgain = await StagedAsync(shell, homeMore.Revision);
            Report(loop, shell, gameAgain, ["home", "home-more"], ["game-a"], "secondary");
            await reselect.WaitAsync(TimeSpan.FromSeconds(5));
            Report(loop, shell, gameAgain, ["home"], [], "primary");
            await WaitUntilAsync(() => router.Status.StartsWith("split[home]@primary history=7", StringComparison.Ordinal),
                () => $"The multi-pop did not reconcile: {router.Status}");
            await WaitUntilAsync(() => mounts["home-more"].IsDisposed && mounts["game-a"].IsDisposed,
                () => "The multi-pop left popped screens attached");

            const string reason = "Native Back displaced the staged selection.";
            var abandoned = router.SelectGameAsync("game-a", "", default);
            var pending = await StagedAsync(shell, gameAgain.Revision);
            using (loop.NativeCall())
                _ = ((INavigationShellViewModel)shell).ReportPresentationFailure(new(pending.Revision, reason));
            var rollback = await StagedAsync(shell, pending.Revision).WaitAsync(TimeSpan.FromSeconds(2));
            Check(rollback.Transition.Operation == "rollback" && rollback.Split.SecondaryEntries.Count == 0,
                "The shell did not forward the failure and restore the committed split");
            Report(loop, shell, rollback, ["home"], [], "primary");
            try
            {
                await abandoned.WaitAsync(TimeSpan.FromSeconds(5));
                throw new Exception("An abandoned selection unexpectedly committed");
            }
            catch (InvalidOperationException error) when (error.Message.Contains(reason, StringComparison.Ordinal)) { }
            await WaitUntilAsync(() => mounts["game-a"].IsDisposed, () => "Rollback left the staged game mounted");
            Check(router.HistoryCount == 7, "Rollback changed navigation history");
            Check(reported.Count == 0, $"Unexpected failures: {string.Join("; ", reported)}");
        }
        finally
        {
            shell.Detach();
            await shell.DisposeAsync();
        }
        Console.WriteLine("PASS a split's secondary column is mounted, replaced, observed and released after a native close");
    }

    internal static async Task CheckManualAttachmentAsync(OahuTestLoop loop, Func<Action, Task> dispatch)
    {
        var leases = new RouteEntryLeaseRegistry(new LeaseHost(dispatch));
        using var presenter = new OahuNavigationPresenter(TimeSpan.FromSeconds(10));
        await using var router = new ProbeRouter(presenter, leases, split: true);
        List<Exception> failures = [];
        NavigationShellViewModel? manual = null;
        long epoch = 0;
        int detachCalls = 0;
        await using var shell = manual = new NavigationShellViewModel(leases,
            (_, _) => loop.Mount<INavigationShellViewModel>(manual!), dispatch,
            reading => presenter.ObserveAsync(epoch, reading.Revision, reading.Branch, reading.Entries,
                reading.ModalId, reading.ModalEntries, reading.SecondaryEntries,
                reading.CompactColumn == "primary" ? SplitColumn.Primary : SplitColumn.Secondary),
            failures.Add,
            failure => presenter.ReportPresentationFailure(epoch, failure.Revision, failure.Reason),
            () =>
            {
                detachCalls++;
                presenter.Detach(epoch);
            }) { PresentsSplits = true };
        presenter.Attach(shell, waitUntilReady: null, assignedEpoch => epoch = assignedEpoch);

        var start = router.StartAsync();
        var home = await StagedAsync(shell, 0);
        Report(loop, shell, home, ["home"], [], "primary");
        await start.WaitAsync(TimeSpan.FromSeconds(5));
        var history = router.HistoryCount;

        const string reason = "The manually hosted renderer abandoned its selection.";
        var selection = router.SelectGameAsync("game-a", "", default);
        var pending = await StagedAsync(shell, home.Revision);
        await shell.ReportPresentationFailure(new(pending.Revision, reason));
        var rollback = await StagedAsync(shell, pending.Revision).WaitAsync(TimeSpan.FromSeconds(2));
        Check(rollback.Transition.Operation == "rollback", "Manual attachment did not forward the renderer failure");
        Report(loop, shell, rollback, ["home"], [], "primary");
        try
        {
            await selection.WaitAsync(TimeSpan.FromSeconds(5));
            throw new InvalidOperationException("The abandoned manual selection unexpectedly committed.");
        }
        catch (InvalidOperationException error) when (error.Message.Contains(reason, StringComparison.Ordinal)) { }
        Check(router.HistoryCount == history && failures.Count == 0, "Manual rollback changed history or reported a callback error");

        NavigationShellViewModel? replacement = null;
        await using var next = replacement = NavigationShellViewModel.Attach(presenter, leases,
            (_, _) => loop.Mount<INavigationShellViewModel>(replacement!), dispatch, failures.Add, presentsSplits: true);
        await shell.DisposeAsync();
        shell.Detach();
        Check(detachCalls == 1, "Manual disposal must detach exactly once");

        var retry = router.SelectGameAsync("game-a", "", default);
        var retried = await StagedAsync(next, rollback.Revision);
        Report(loop, next, retried, ["home"], ["game-a"], "secondary");
        await retry.WaitAsync(TimeSpan.FromSeconds(5));
        Check(router.HistoryCount == history + 1 && failures.Count == 0, "Manual disposal affected the replacement host");
        Console.WriteLine("PASS a manually attached shell forwards abandonment and detaches only its own epoch");
    }

    private static void Report(OahuTestLoop loop, NavigationShellViewModel shell, ShellTarget target, OahuList<string> primary,
        OahuList<string> secondary, string compact)
    {
        using (loop.NativeCall())
            _ = shell.Report(new(target.Revision, target.SelectedBranch, primary, "", [], secondary, compact));
    }

    private static async Task<ShellTarget> StagedAsync(NavigationShellViewModel shell, long after)
    {
        await WaitUntilAsync(() => shell.Target.Current.Revision > after, () => $"No revision after {after}");
        return shell.Target.Current;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, Func<string> failure)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new Exception(failure());
            await Task.Delay(10);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}
