using AdamE.AppNav.Leases;
using AdamE.AppNav.Oahu;
using AdamE.AppNav.Oahu.Hosting;
using AppNav.SwiftUI.Prototype;
using Oahu.Testing;

internal static class AcceptanceChecks
{
    internal static async Task RunAsync(OahuTestLoop loop, Func<Action, Task> dispatch)
    {
        CheckAcknowledgementTimeoutRange();
        await RetirementAfterPublicationAsync(loop, dispatch);
        await SyncTeardownRetriesOwnerCleanupAsync(loop, dispatch);
        await UncertifiedCloseAsync(loop, dispatch, startSynchronously: false);
        await UncertifiedCloseAsync(loop, dispatch, startSynchronously: true);
    }

    private static void CheckAcknowledgementTimeoutRange()
    {
        var maxWholeMilliseconds = TimeSpan.FromMilliseconds(4_294_967_294);
        using var presenter = new OahuNavigationPresenter(maxWholeMilliseconds + TimeSpan.FromTicks(1));

        var tooLong = maxWholeMilliseconds + TimeSpan.FromMilliseconds(1);
        try
        {
            using var invalid = new OahuNavigationPresenter(tooLong);
        }
        catch (ArgumentOutOfRangeException error) when (error.ParamName == "acknowledgementTimeout")
        {
            return;
        }

        throw new InvalidOperationException("The presenter accepted a timeout above the timer limit.");
    }

    private static async Task RetirementAfterPublicationAsync(OahuTestLoop loop, Func<Action, Task> dispatch)
    {
        var leases = new RouteEntryLeaseRegistry(new LeaseHost(dispatch));
        var acknowledgementTimeout = TimeSpan.FromSeconds(1);
        using var presenter = new OahuNavigationPresenter(acknowledgementTimeout);
        await using var router = new ProbeRouter(presenter, leases);
        RouteEntryLease? detail = null;
        RouteEntryLease? game = null;
        bool retireAfterPublication = false;
        var popSettleEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePopSettle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        NavigationShellViewModel? shell = null;
        shell = new NavigationShellViewModel(leases, (entry, lease) =>
        {
            if (entry.Id == "home-detail") detail = lease;
            if (entry.Id == "game") game = lease;
            return loop.Mount<INavigationShellViewModel>(shell!);
        }, dispatch, _ => Task.CompletedTask, error => throw error);
        using (shell)
        {
            long epoch = 0;
            var surface = new PublishingWitness(shell, target => Report(presenter, epoch, target), () =>
            {
                if (!retireAfterPublication) return;
                retireAfterPublication = false;
                detail!.Retire();
            }, target =>
            {
                if (target.Transition.Operation != "pop")
                    return Task.CompletedTask;
                popSettleEntered.TrySetResult();
                return releasePopSettle.Task;
            });
            epoch = presenter.Attach(surface);
            await router.StartAsync();
            await router.OpenGameAsync();
            await surface.InitialAndPushSettled.WaitAsync(TimeSpan.FromSeconds(5));
            await router.Navigator.BackAsync();
            try
            {
                await popSettleEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await Task.Delay(acknowledgementTimeout + TimeSpan.FromMilliseconds(250));
                if (game!.Released.IsCompleted)
                    throw new InvalidOperationException("The delayed settlement fixture released Game early.");
            }
            finally
            {
                releasePopSettle.TrySetResult();
            }
            await game!.Released.WaitAsync(TimeSpan.FromSeconds(5));
            if (router.HistoryCount != 3 || !router.CurrentEntryIds.SequenceEqual(["home", "home-detail"]))
                throw new InvalidOperationException("Back did not release the popped Game while Home remained idle.");
            retireAfterPublication = true;
            await router.Navigator.RefreshPresentationAsync();
            if (retireAfterPublication || router.HistoryCount != 3 || !detail!.IsRetired)
                throw new InvalidOperationException("Retirement after publication invalidated the accepted revision.");
            await router.Navigator.RefreshPresentationAsync();
            if (shell.Target.Current.Branches.Single(b => b.Branch == "home").Entries.Last().Mount != 0)
                throw new InvalidOperationException("Refresh did not replace the retired screen with its placeholder.");
            presenter.Detach(epoch);
            await shell.DisposeAsync();
        }
    }

    private static async Task SyncTeardownRetriesOwnerCleanupAsync(OahuTestLoop loop, Func<Action, Task> dispatch)
    {
        var leases = new RouteEntryLeaseRegistry(new LeaseHost(dispatch));
        using var presenter = new OahuNavigationPresenter();
        var router = new ProbeRouter(presenter, leases);
        var reported = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ownerFailure = new ApplicationException("Owner cleanup failed on its first attempt.");
        RouteEntryLease? rootLease = null;
        var ownerCleanupAttempts = 0;
        NavigationShellViewModel? shell = null;
        shell = new NavigationShellViewModel(leases, (entry, lease, _) =>
        {
            var mount = loop.Mount<INavigationShellViewModel>(shell!);
            if (entry.Id != "home")
                return new(mount);

            rootLease = lease;
            return new(mount, () =>
            {
                if (++ownerCleanupAttempts == 1)
                    throw ownerFailure;
            });
        }, dispatch, _ => Task.CompletedTask, error => reported.TrySetResult(error));
        long epoch = 0;
        var surface = new Witness(shell, target => Report(presenter, epoch, target));
        epoch = presenter.Attach(surface);
        await router.StartAsync();
        await surface.WaitForSettlementAsync("initial");

        presenter.Detach(epoch);
        shell.Dispose();
        var failure = await reported.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (failure is not AggregateException aggregate || !aggregate.InnerExceptions.SequenceEqual([ownerFailure]))
            throw new InvalidOperationException("Synchronous disposal must report the first owner cleanup failure.");

        await router.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        if (ownerCleanupAttempts != 2 || rootLease is null || !rootLease.Released.IsCompletedSuccessfully)
            throw new InvalidOperationException("Synchronous disposal must retry failed owner cleanup and release the lease.");
    }

    private static async Task UncertifiedCloseAsync(OahuTestLoop loop, Func<Action, Task> dispatch, bool startSynchronously)
    {
        var leases = new RouteEntryLeaseRegistry(new LeaseHost(dispatch));
        using var presenter = new OahuNavigationPresenter();
        var router = new ProbeRouter(presenter, leases);
        var reports = new List<Exception>();
        var disposalReport = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        var healthyLeases = new List<RouteEntryLease>();
        var ownerFailure = new ApplicationException("Healthy mount owner cleanup failed on its first attempt.");
        var ownerCleanupAttempts = 0;
        bool deferNativeClose = false;
        RouteEntryLease? detail = null;
        long detailMountId = 0;
        bool cleaned = false;
        NavigationShellViewModel? shell = null;
        shell = new NavigationShellViewModel(leases, (entry, lease, _) =>
        {
            var mount = loop.Mount<INavigationShellViewModel>(shell!);
            if (entry.Id != "home-detail")
            {
                healthyLeases.Add(lease);
                if (startSynchronously && entry.Id == "home")
                    return new(mount, () =>
                    {
                        if (++ownerCleanupAttempts == 1)
                            throw ownerFailure;
                    });
                return new(mount);
            }
            detail = lease;
            detailMountId = mount.Id;
            return new(mount, () => cleaned = true);
        }, action => dispatch(() =>
        {
            // Fault injection: posting into an OAHU native callback defers Dispose's completion.
            using var nativeCall = deferNativeClose ? loop.NativeCall() : null;
            action();
        }), _ => Task.CompletedTask, error =>
        {
            // Synchronous Dispose reports asynchronously. Capture its new failure separately.
            if (error is AggregateException aggregate && aggregate.InnerExceptions.Contains(ownerFailure))
                disposalReport.TrySetResult(error);
            else
                reports.Add(error);
        });
        long epoch = 0;
        var surface = new Witness(shell, target => Report(presenter, epoch, target));
        epoch = presenter.Attach(surface);
        await router.StartAsync();
        await surface.WaitForSettlementAsync("initial");
        deferNativeClose = true;
        await router.Navigator.BackAsync();
        await surface.WaitForSettlementAsync("pop");
        await router.Navigator.RefreshPresentationAsync();
        deferNativeClose = false;
        await router.Navigator.RefreshPresentationAsync();
        presenter.Detach(epoch);
        if (startSynchronously)
            shell.Dispose();
        var teardown = shell.DisposeAsync().AsTask();
        var concurrentTeardown = shell.DisposeAsync().AsTask();
        await AssertRetainedMountAsync(teardown);
        await AssertRetainedMountAsync(concurrentTeardown);
        await AssertRetainedMountAsync(shell.DisposeAsync().AsTask());
        if (startSynchronously)
        {
            var reported = (AggregateException)await disposalReport.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (!reported.InnerExceptions.SequenceEqual([ownerFailure]) || ownerCleanupAttempts != 2)
                throw new InvalidOperationException("Disposal must report new failures and retry certified mount cleanup.");
        }
        var shutdown = router.DisposeAsync().AsTask();
        // Shutdown deliberately stays pending for the uncertified mount. Drain the other
        // leases so their host callbacks finish before the next check uses this loop.
        var healthyReleases = Task.WhenAll(healthyLeases.Select(lease => lease.Released));
        var firstCompletion = await Task.WhenAny(healthyReleases, shutdown).WaitAsync(TimeSpan.FromSeconds(5));
        if (firstCompletion == shutdown || shutdown.IsCompleted)
        {
            await shutdown;
            throw new InvalidOperationException("Router shutdown completed while an uncertified mount was attached.");
        }
        await healthyReleases;
        if (reports.Count != 1 || !detail!.IsRetired || cleaned || detail.Released.IsCompleted)
            throw new InvalidOperationException("An uncertified close must report once and keep its lease attached.");

        async Task AssertRetainedMountAsync(Task disposal)
        {
            try
            {
                await disposal.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (AggregateException error) when (
                error.InnerExceptions.Any(failure =>
                    failure.Message.Contains($"route entry 'home-detail' (mount {detailMountId})", StringComparison.Ordinal)))
            {
                return;
            }
            throw new InvalidOperationException("Shell disposal succeeded with an uncertified native close.");
        }
    }

    private static Task Report(OahuNavigationPresenter presenter, long epoch, ShellTarget target) =>
        presenter.ObserveAsync(epoch, target.Revision, target.SelectedBranch,
            target.Branches.Single(b => b.Branch == target.SelectedBranch).Entries.Select(e => e.EntryId).ToArray());

    private sealed class PublishingWitness(NavigationShellViewModel shell, Func<ShellTarget, Task> report,
        Action afterPublication, Func<OahuNavigationTarget, Task> beforeSettle) : IOahuNavigationSurface
    {
        private readonly TaskCompletionSource initialAndPushSettled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int earlySettlements;

        public Task InitialAndPushSettled => initialAndPushSettled.Task;

        public async Task ShowAsync(OahuNavigationTarget target, CancellationToken token)
        {
            await shell.ShowAsync(target, token);
            await report(shell.Target.Current);
        }

        public Task AcceptAsync(OahuNavigationTarget target,
            Func<Action, bool> applyIfCurrent, CancellationToken token) =>
            shell.AcceptAsync(target, publish => applyIfCurrent(() =>
            {
                publish();
                afterPublication();
            }), token);

        public async Task SettleAsync(OahuNavigationTarget target, CancellationToken token)
        {
            await beforeSettle(target);
            await shell.SettleAsync(target, token);
            if (target.Transition.Operation is "initial" or "push" && Interlocked.Increment(ref earlySettlements) == 2)
                initialAndPushSettled.TrySetResult();
        }
    }
}
