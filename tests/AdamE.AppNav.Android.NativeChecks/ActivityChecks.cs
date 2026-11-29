using AdamE.AppNav.Plans;
using AdamE.AppNav.State;
using AndroidX.Activity;
using static AdamE.AppNav.Android.NativeChecks.Checks;

namespace AdamE.AppNav.Android.NativeChecks;

/// <summary>The presenter outlives activities: a new one gets new pages for the same entries, and an operation waits
/// for an attached activity.</summary>
internal static class ActivityChecks
{
    public static IEnumerable<(string Name, Func<ComponentActivity, CancellationToken, Task> Check)> All =>
    [
        ("activity-recreation", RecreationAsync),
        ("activity-recreate", RecreatedAsync),
        ("operation-in-a-stopped-activity", StoppedActivityAsync),
        ("canceled-operation-in-a-stopped-activity", CanceledWhileStoppedAsync),
        ("rollback-in-a-stopped-activity", RollbackWhileStoppedAsync),
        ("stopped-during-build", StoppedDuringBuildAsync),
        ("operation-waits-for-next-activity", WaitsForNextActivityAsync),
        ("finishing-activity", FinishingActivityAsync),
        ("disposal-drains-operation", DisposalDrainsAsync)
    ];

    // Another activity attaching retires the first one's pages out of its window; a refresh builds the same entries'
    // pages in the new activity, and again in the first once it is back.
    private static async Task RecreationAsync(ComponentActivity activity, CancellationToken token)
    {
        var built = new List<(string Entry, ComponentActivity Activity, Java.Lang.Object Native)>();
        AndroidNavigationPresenter presenter = Presenter(request =>
        {
            AndroidPage page = request.Placement is AndroidPagePlacement.Modal
                ? ModalPage(new ProbeDialog(request.Activity))
                : Page(new ProbeView(request.Activity));
            built.Add((request.Entry.Id, request.Activity, (Java.Lang.Object?)page.View ?? page.Dialog
                ?? throw new InvalidOperationException("No native page.")));
            return page;
        });
        Mount(presenter, activity);
        NavigationState shown = Shows("root", "sheet-entry");
        ProbeActivity? second = null;
        try
        {
            await ApplyAsync(presenter, shown, NavigationState.Empty, token);
            var firstRoot = (ProbeView)built[0].Native;
            var firstSheet = (ProbeDialog)built[1].Native;

            ProbeActivity.Creating = probe => Mount(presenter, probe);
            try
            {
                second = await ProbeActivity.StartAsync(activity, token);
            }
            finally
            {
                ProbeActivity.Creating = null;
            }

            second.Destroying = presenter.Detach;
            Require(
                firstRoot is { Disposed: true, DetachedAtDisposal: true }
                && firstSheet is { Retired: true, GoneAtRetirement: true },
                "A new activity attaching did not retire the old one's pages out of its window.");
            await ApplyAsync(presenter, shown, shown, token, NavigationPlanKind.Refresh);
            Require(
                built.Count == 4
                && built.Skip(2).All(page => ReferenceEquals(page.Activity, second))
                && built.Skip(2).Select(static page => page.Entry).SequenceEqual(["root", "sheet-entry"])
                && presenter.ShownDialog is { IsShowing: true },
                "The refresh did not build the same entries' pages in the new activity.");

            second.Finish();
            await second.Destroyed.Task.WaitAsync(Soon, token);
            Require(
                ((ProbeView)built[2].Native).Disposed && ((ProbeDialog)built[3].Native).Retired,
                "The destroyed activity's pages were not retired.");
            Mount(presenter, activity);
            await ApplyAsync(presenter, shown, shown, token, NavigationPlanKind.Refresh);
            Require(
                built.Count == 6 && ReferenceEquals(built[4].Activity, activity) && Visible(activity) is ProbeView,
                "Coming back to the first activity did not build its pages again.");
        }
        finally
        {
            await presenter.DisposeAsync();
        }
    }

    // A real recreation during a root animation and with a dialog showing. OnDestroy detaches the old instance,
    // OnCreate attaches the new one, and a refresh shows the same entries in the new instance.
    private static async Task RecreatedAsync(ComponentActivity activity, CancellationToken token)
    {
        var views = new List<ProbeView>();
        var dialogs = new List<ProbeDialog>();
        AndroidNavigationPresenter presenter = Presenter(request =>
        {
            if (request.Placement is not AndroidPagePlacement.Modal)
            {
                views.Add(new ProbeView(request.Activity));
                return Page(views[^1]);
            }

            dialogs.Add(new ProbeDialog(request.Activity));
            return ModalPage(dialogs[^1]);
        });
        ProbeActivity.Creating = probe =>
        {
            Mount(presenter, probe);
            probe.Destroying = presenter.Detach;
        };
        ProbeActivity? current = null;
        NavigationState shown = Shows("root", "sheet-entry");
        try
        {
            current = await ProbeActivity.StartAsync(activity, token);
            NavigationState root = Shows("root");
            await ApplyAsync(presenter, root, NavigationState.Empty, token);
            await StartLegacyAnimationAsync(views[0], token);
            await ApplyAsync(presenter, shown, root, token);
            Require(
                views[0].Animation is { HasStarted: true, HasEnded: false },
                "The root animation was no longer active before recreation.");
            ProbeActivity first = current;
            Task<ProbeActivity> next = ProbeActivity.NextCreated();
            first.Recreate();
            current = await next.WaitAsync(Soon, token);
            await first.Destroyed.Task.WaitAsync(Soon, token);
            Require(
                !ReferenceEquals(current, first)
                && views[0] is { Disposed: true, DetachedAtDisposal: true }
                && dialogs[0] is { Retired: true, GoneAtRetirement: true },
                "The recreated activity's old pages were not retired out of its window.");
            await ApplyAsync(presenter, shown, shown, token, NavigationPlanKind.Refresh);
            Require(
                views.Count == 2
                && dialogs.Count == 2
                && ReferenceEquals(views[1].Context, current)
                && presenter.ShownDialog == dialogs[1]
                && ReferenceEquals(Visible(current), views[1]),
                "A refresh did not show the same entries in the recreated activity.");
        }
        finally
        {
            ProbeActivity.Creating = null;
            if (current is not null)
            {
                current.Finish();
                await current.Destroyed.Task.WaitAsync(Soon, token);
            }

            await presenter.DisposeAsync();
        }
    }

    // An operation on an activity another one covers (stopped) changes nothing until that activity is started again,
    // then shows what it presented.
    private static async Task StoppedActivityAsync(ComponentActivity activity, CancellationToken token)
    {
        var views = new Dictionary<string, ProbeView>(StringComparer.Ordinal);
        AndroidNavigationPresenter presenter = Presenter(request =>
            Page(views[request.Entry.Id] = new ProbeView(request.Activity)));
        Mount(presenter, activity);
        ProbeActivity? cover = null;
        try
        {
            await ApplyAsync(presenter, Shows("root"), NavigationState.Empty, token);
            cover = await ProbeActivity.StartAsync(activity, token);
            await UntilAsync(
                () => !activity.Lifecycle.CurrentState.IsAtLeast(AndroidX.Lifecycle.Lifecycle.State.Started ?? throw new InvalidOperationException("No STARTED state.")),
                "The covered activity was never stopped.",
                token);
            Task push = ApplyAsync(presenter, Pushed("root", "pushed"), Shows("root"), token);
            await Task.WhenAny(push, Task.Delay(TimeSpan.FromSeconds(1), token));
            Require(
                !push.IsCompleted && ReferenceEquals(Visible(activity), views["root"]) && !views.ContainsKey("pushed"),
                "An operation built or changed native in a stopped activity.");
            cover.Finish();
            await cover.Destroyed.Task.WaitAsync(Soon, token);
            cover = null;
            await push.WaitAsync(Soon, token);
            Require(
                ReferenceEquals(Visible(activity), views["pushed"]) && views["pushed"].IsAttachedToWindow,
                "An operation on a stopped activity did not show its page once the activity was back.");
        }
        finally
        {
            cover?.Finish();
            await presenter.DisposeAsync();
        }
    }

    // An operation canceled while it waits for a stopped activity ends at once with nothing touched, and the next
    // operation runs once the activity is back.
    private static async Task CanceledWhileStoppedAsync(ComponentActivity activity, CancellationToken token)
    {
        var dialogs = new Dictionary<string, ProbeDialog>(StringComparer.Ordinal);
        AndroidNavigationPresenter presenter = Presenter(request => request.Placement is AndroidPagePlacement.Modal
            ? ModalPage(dialogs[request.Entry.Id] = new ProbeDialog(request.Activity))
            : Page(new ProbeView(request.Activity)));
        Mount(presenter, activity);
        ProbeActivity? cover = null;
        NavigationState shown = Shows("root", "sheet-entry");
        try
        {
            await ApplyAsync(presenter, shown, NavigationState.Empty, token);
            ProbeDialog original = dialogs["sheet-entry"];
            cover = await ProbeActivity.StartAsync(activity, token);
            await UntilAsync(
                () => !activity.Lifecycle.CurrentState.IsAtLeast(
                    AndroidX.Lifecycle.Lifecycle.State.Started ?? throw new InvalidOperationException("No STARTED.")),
                "The covered activity was never stopped.",
                token);
            // Twice: neither changes anything while the activity is stopped.
            for (int attempt = 1; attempt <= 2; attempt++)
            {
                using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
                Task closing = ApplyAsync(presenter, Shows("root"), shown, cancel.Token);
                bool closedModal = !original.IsShowing;
                await TurnsAsync(token);
                Require(!closedModal && original.IsShowing, "An operation changed native in a stopped activity.");
                cancel.Cancel();
                Exception failure = await FailsAsync(
                    () => closing.WaitAsync(Soon, token),
                    "A canceled operation in a stopped activity completed.");
                if (failure is TimeoutException)
                {
                    throw new TimeoutException(
                        $"Cancel {attempt} in a stopped activity did not end within {Soon.TotalSeconds}s: operation "
                        + $"{closing.Status}, presenter settled {presenter.IsSettled}, modal closed before the cancel "
                        + $"{closedModal}, modal showing {original.IsShowing}, activity "
                        + $"{activity.Lifecycle.CurrentState}.");
                }
                Require(
                    failure is OperationCanceledException
                    && original is { IsShowing: true, Retired: false }
                    && presenter.ShownDialog == original,
                    $"Cancel {attempt} in a stopped activity did not end promptly with the modal untouched "
                    + $"({failure.GetType().Name}: {failure.Message}).");
            }
            Task next = ApplyAsync(presenter, shown, shown, token, NavigationPlanKind.Refresh);
            cover.Finish();
            await Labelled(cover.Destroyed.Task, "The covering activity was not destroyed.");
            cover = null;
            try
            {
                await Labelled(next, "The refresh after the activity came back did not finish.");
            }
            catch (TimeoutException late)
            {
                throw new TimeoutException(
                    $"{late.Message} Modal showing {original.IsShowing}, its window attached "
                    + $"{original.Window?.DecorView.IsAttachedToWindow}, shown {original.Window?.DecorView.IsShown}, "
                    + $"laid out {original.Window?.DecorView.IsLaidOut}; activity {activity.Lifecycle.CurrentState}, "
                    + $"presenter settled {presenter.IsSettled}.");
            }
            Require(
                presenter.ShownDialog == original && dialogs["sheet-entry"] == original,
                "The operation after a canceled one in a stopped activity did not keep the original modal.");
        }
        finally
        {
            cover?.Finish();
            await presenter.DisposeAsync();
        }
    }

    // An activity that stops while an operation builds its page (here a page whose build waits on a gate) gets
    // nothing changed: the operation checks again right before it changes native, and waits for the activity to start.
    private static async Task StoppedDuringBuildAsync(ComponentActivity activity, CancellationToken token)
    {
        var building = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var views = new Dictionary<string, ProbeView>(StringComparer.Ordinal);
        AndroidNavigationPresenter presenter = Presenter(async (request, cancellation) =>
        {
            var view = new ProbeView(request.Activity);
            if (request.Entry.Id == "pushed")
            {
                building.TrySetResult();
                await gate.Task.WaitAsync(cancellation);
            }

            return Page(views[request.Entry.Id] = view);
        });
        Mount(presenter, activity);
        ProbeActivity? cover = null;
        try
        {
            await ApplyAsync(presenter, Shows("root"), NavigationState.Empty, token);
            Task push = ApplyAsync(presenter, Pushed("root", "pushed"), Shows("root"), token);
            await building.Task.WaitAsync(Soon, token);
            cover = await ProbeActivity.StartAsync(activity, token);
            await UntilAsync(
                () => !activity.Lifecycle.CurrentState.IsAtLeast(
                    AndroidX.Lifecycle.Lifecycle.State.Started ?? throw new InvalidOperationException("No STARTED.")),
                "The covered activity was never stopped.",
                token);
            gate.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(1), token);
            Require(
                !push.IsCompleted
                && ReferenceEquals(Visible(activity), views["root"])
                && views["pushed"] is { Parent: null, IsAttachedToWindow: false },
                "A page built while its activity was stopped was put in the window before the activity started.");
            cover.Finish();
            await Labelled(cover.Destroyed.Task, "The covering activity was not destroyed.");
            cover = null;
            await Labelled(push, "The operation did not finish once the activity started.");
            Require(
                ReferenceEquals(Visible(activity), views["pushed"]) && views["pushed"].IsAttachedToWindow,
                "The page built while stopped was not shown once the activity started.");
        }
        finally
        {
            gate.TrySetResult();
            cover?.Finish();
            await presenter.DisposeAsync();
        }
    }

    // An operation that changed native and then waits for a frame (here a dialog that never gets one) is canceled once
    // its activity has stopped: its rollback shows nothing into the stopped activity, and once the activity starts
    // again the presenter asks the router to present, which shows the original dialog.
    private static async Task RollbackWhileStoppedAsync(ComponentActivity activity, CancellationToken token)
    {
        var dialogs = new Dictionary<string, ProbeDialog>(StringComparer.Ordinal);
        var host = new RecordingHost();
        AndroidNavigationPresenter presenter = Presenter(
            request =>
            {
                if (request.Placement is not AndroidPagePlacement.Modal)
                    return Page(new ProbeView(request.Activity));
                var dialog = new ProbeDialog(request.Activity);
                if (request.Entry.Id == "never-drawn")
                    dialog.Window?.SetLayout(0, 0);
                return ModalPage(dialogs[request.Entry.Id] = dialog);
            },
            host);
        Mount(presenter, activity);
        ProbeActivity? cover = null;
        NavigationState shown = Shows("root", "sheet-entry");
        try
        {
            await ApplyAsync(presenter, shown, NavigationState.Empty, token);
            ProbeDialog original = dialogs["sheet-entry"];
            host.OnRefresh = cancellation => ApplyAsync(presenter, shown, shown, cancellation, NavigationPlanKind.Refresh);
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
            Task replacing = ApplyAsync(presenter, Shows("root", "never-drawn"), shown, cancel.Token);
            Require(
                !replacing.IsCompleted && !original.IsShowing && dialogs["never-drawn"].IsShowing,
                "The operation had not replaced the modal yet.");
            cover = await ProbeActivity.StartAsync(activity, token);
            await UntilAsync(
                () => !activity.Lifecycle.CurrentState.IsAtLeast(
                    AndroidX.Lifecycle.Lifecycle.State.Started ?? throw new InvalidOperationException("No STARTED.")),
                "The covered activity was never stopped.",
                token);
            cancel.Cancel();
            Exception failure = await FailsAsync(
                () => replacing.WaitAsync(Soon, token),
                "A canceled operation completed.");
            await TurnsAsync(token);
            Require(
                failure is OperationCanceledException
                && !original.IsShowing
                && !dialogs["never-drawn"].IsShowing
                && host.Refreshes == 0,
                "A rollback in a stopped activity showed a dialog, or asked for a refresh before the activity started "
                + $"({failure.GetType().Name}, original showing {original.IsShowing}, refreshes {host.Refreshes}).");
            cover.Finish();
            await Labelled(cover.Destroyed.Task, "The covering activity was not destroyed.");
            cover = null;
            await UntilAsync(
                () => host.Refreshes == 1 && presenter.ShownDialog == original,
                "Once the activity started, the router was not asked to present the original modal again.",
                token);
            await UntilAsync(
                () => original.Window?.DecorView is { IsAttachedToWindow: true, IsLaidOut: true },
                "The original modal was not drawn once the activity started.",
                token);
            Require(!original.Retired && dialogs["never-drawn"].Retired, "The rollback kept or released the wrong modal.");
            await TurnsAsync(token);
            Require(host.Refreshes == 1, $"The router was asked to present {host.Refreshes} times after the activity started.");
        }
        finally
        {
            cover?.Finish();
            await presenter.DisposeAsync();
        }
    }

    // A wait that names itself, and the presenter's and the activity's state, when it times out.
    private static async Task Labelled(Task task, string what)
    {
        try
        {
            await task.WaitAsync(Soon);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"{what} (within {Soon.TotalSeconds}s)");
        }
    }

    // An activity that detaches while an operation builds its page cancels that build; the operation waits, and builds
    // the page again in the next attached activity.
    private static async Task WaitsForNextActivityAsync(ComponentActivity activity, CancellationToken token)
    {
        var building = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool firstCanceled = false;
        int builds = 0;
        AndroidNavigationPresenter presenter = Presenter(async (request, cancellation) =>
        {
            if (++builds == 1)
            {
                building.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, cancellation);
                }
                catch (OperationCanceledException)
                {
                    firstCanceled = true;
                    throw;
                }
            }

            return Page(new ProbeView(request.Activity));
        });
        Mount(presenter, activity);
        try
        {
            Task apply = ApplyAsync(presenter, Shows("root"), NavigationState.Empty, token);
            await building.Task.WaitAsync(Soon, token);
            presenter.Detach(activity);
            await TurnsAsync(token);
            Require(firstCanceled && !apply.IsCompleted, "Detaching did not cancel the build, or ended the operation.");
            Mount(presenter, activity);
            await apply.WaitAsync(Soon, token);
            Require(builds == 2 && Visible(activity) is ProbeView, "The operation did not finish in the next activity.");
        }
        finally
        {
            await presenter.DisposeAsync();
        }
    }

    // An activity already finishing when an operation reaches it (as a launcher relaunch that clears the task can
    // leave one) is detached; the operation waits for the next one.
    private static async Task FinishingActivityAsync(ComponentActivity activity, CancellationToken token)
    {
        var activities = new List<ComponentActivity>();
        AndroidNavigationPresenter presenter = Presenter(request =>
        {
            activities.Add(request.Activity);
            return Page(new ProbeView(request.Activity));
        });
        ProbeActivity? finishing = null;
        try
        {
            ProbeActivity.Creating = probe =>
            {
                Mount(presenter, probe);
                probe.Destroying = presenter.Detach;
                probe.Finish();
            };
            try
            {
                finishing = await ProbeActivity.StartAsync(activity, token);
            }
            finally
            {
                ProbeActivity.Creating = null;
            }

            Task apply = ApplyAsync(presenter, Shows("root"), NavigationState.Empty, token);
            await TurnsAsync(token);
            Require(!apply.IsCompleted && activities.Count == 0, "An operation built in, or ended on, a finishing activity.");
            await finishing.Destroyed.Task.WaitAsync(Soon, token);
            Mount(presenter, activity);
            await apply.WaitAsync(Soon, token);
            Require(
                activities.Count == 1 && ReferenceEquals(activities[0], activity) && Visible(activity) is ProbeView,
                "The operation did not finish in the next activity.");
        }
        finally
        {
            await presenter.DisposeAsync();
        }
    }

    // Disposal cancels the operation in flight, waits for it, then detaches the activity and retires every page.
    private static async Task DisposalDrainsAsync(ComponentActivity activity, CancellationToken token)
    {
        var building = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var root = new ProbeView(activity);
        bool canceled = false;
        AndroidNavigationPresenter presenter = Presenter(async (request, cancellation) =>
        {
            if (request.Entry.Id == "root")
                return Page(root);
            building.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, cancellation);
            }
            catch (OperationCanceledException)
            {
                canceled = true;
                throw;
            }

            return Page(new ProbeView(request.Activity));
        });
        Mount(presenter, activity);
        await ApplyAsync(presenter, Shows("root"), NavigationState.Empty, token);
        Task apply = ApplyAsync(presenter, Shows("slow"), Shows("root"), token);
        await building.Task.WaitAsync(Soon, token);
        await presenter.DisposeAsync().AsTask().WaitAsync(Soon, token);
        Exception failure = await FailsAsync(() => apply, "Disposal did not end the operation in flight.");
        Require(
            failure is OperationCanceledException
            && canceled
            && root is { Disposed: true, DetachedAtDisposal: true }
            && Visible(activity) is null,
            "Disposal did not cancel the operation, then retire the shown page out of the window.");
    }
}
