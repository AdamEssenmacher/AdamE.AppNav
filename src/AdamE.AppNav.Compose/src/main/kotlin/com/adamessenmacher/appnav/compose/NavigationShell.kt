package com.adamessenmacher.appnav.compose

import android.util.Log
import androidx.activity.OnBackPressedCallback
import androidx.activity.compose.LocalOnBackPressedDispatcherOwner
import androidx.compose.animation.EnterExitState
import androidx.compose.animation.SharedTransitionLayout
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.wrapContentSize
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.PrimaryScrollableTabRow
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Surface
import androidx.compose.material3.Tab
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.derivedStateOf
import androidx.compose.runtime.SideEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.key
import androidx.compose.runtime.movableContentOf
import androidx.compose.runtime.mutableLongStateOf
import androidx.compose.runtime.mutableStateMapOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.runtime.saveable.listSaver
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.saveable.rememberSaveableStateHolder
import androidx.compose.runtime.setValue
import androidx.compose.runtime.snapshotFlow
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalWindowInfo
import androidx.compose.ui.unit.dp
import androidx.compose.ui.window.Dialog
import androidx.compose.ui.window.DialogProperties
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.compose.LocalLifecycleOwner
import androidx.navigation3.runtime.NavEntry
import androidx.navigation3.runtime.NavEntryDecorator
import androidx.navigation3.runtime.rememberDecoratedNavEntries
import androidx.navigation3.scene.SceneInfo
import androidx.navigation3.scene.SinglePaneSceneStrategy
import androidx.navigation3.scene.rememberNavigationEventState
import androidx.navigation3.scene.rememberSceneState
import androidx.navigation3.ui.LocalNavAnimatedContentScope
import androidx.navigation3.ui.NavDisplay
import androidx.navigation3.ui.defaultPopTransitionSpec
import androidx.navigation3.ui.defaultPredictivePopTransitionSpec
import androidx.navigation3.ui.defaultTransitionSpec
import androidx.navigationevent.NavigationEventTransitionState
import androidx.navigationevent.compose.NavigationBackHandler
import androidx.navigationevent.compose.LocalNavigationEventDispatcherOwner
import androidx.navigationevent.compose.NavigationEventState
import com.adamessenmacher.oahu.compose.OahuMount
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.delay
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.isActive
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.launch

private val DefaultAnimations = NavigationAnimations()
private const val ModalContentWarningDelayMillis = 2_000L
private val BranchKeysSaver = listSaver<MutableSet<String>, String>(
    save = { it.toList() },
    restore = { it.toMutableSet() },
)

/** Whether a managed Back request consumed the event or declined it. */
public enum class ManagedBackResult {
    /** The router completed or vetoed Back, or its bridge rejected an overlapping request. */
    Handled,

    /** The router had no Back operation to perform. */
    Unhandled,
}

/** Renders the shell using the original positional controls argument. */
@Composable
public fun AppNavNavigationShell(
    target: NavigationProjection,
    report: (NavigationObservation) -> Unit,
    requestBack: (suspend () -> ManagedBackResult)?,
    branchLabel: @Composable (NavigationBranch) -> Unit,
    unavailableContent: @Composable (MountedEntry) -> Unit,
    content: @Composable () -> Unit,
) {
    AppNavNavigationShell(target, report, requestBack, branchLabel, unavailableContent, controls = content)
}

/** Renders the shell and logs managed Back failures to Android. */
@Composable
public fun AppNavNavigationShell(
    target: NavigationProjection,
    report: (NavigationObservation) -> Unit,
    requestBack: (suspend () -> ManagedBackResult)? = null,
    branchLabel: @Composable (NavigationBranch) -> Unit = { Text(it.title) },
    unavailableContent: @Composable (MountedEntry) -> Unit = { UnavailableContent() },
    animations: NavigationAnimations = DefaultAnimations,
    controls: @Composable () -> Unit = {},
) {
    AppNavNavigationShell(
        target, report, requestBack, branchLabel, unavailableContent, animations,
        onBackFailure = { Log.e("AppNav", "Managed Back failed", it) },
        controls = controls,
    )
}

/**
 * Render the managed projection as a selected native stack, optionally overlaid by a modal stack.
 * A new revision supersedes any local edits. On Activity recreation the shell starts with the
 * current managed projection, so Nav3's saved state cannot replay obsolete stack keys.
 *
 * Set [requestBack] when AppNav must evaluate application Back policy before changing the UI.
 * In that mode the callback requests a managed navigation operation and its next projection
 * drives the stack change. Suspend until the managed request finishes, even when the policy
 * refuses Back. Return [ManagedBackResult.Handled] for a completion or refusal.
 * [ManagedBackResult.Unhandled] lets system Back in the main surface continue through Android's
 * dispatcher. A modal stays visible until AppNav publishes its dismissal.
 * The shell holds the Back gate closed while the callback is running.
 * If the callback fails, [onBackFailure] receives the error and the gate reopens.
 * This gate belongs to the current composition. If managed work can outlive its caller, the app
 * must reject overlapping Back requests for that window in its retained session until the original
 * operation finishes, including after Activity recreation or a local timeout.
 * Calls across a one-way bridge should bound the wait for completion and report timeout as a failure.
 */
@OptIn(ExperimentalMaterial3Api::class)
@Composable
public fun AppNavNavigationShell(
    target: NavigationProjection,
    report: (NavigationObservation) -> Unit,
    requestBack: (suspend () -> ManagedBackResult)? = null,
    branchLabel: @Composable (NavigationBranch) -> Unit = { Text(it.title) },
    unavailableContent: @Composable (MountedEntry) -> Unit = { UnavailableContent() },
    animations: NavigationAnimations = DefaultAnimations,
    onBackFailure: (Throwable) -> Unit,
    controls: @Composable () -> Unit = {},
) {
    AppNavNavigationShell(
        target, report, modalHost = { presentation, content -> DefaultModalHost(presentation, content) },
        requestBack, branchLabel, unavailableContent, animations, onBackFailure, controls,
    )
}

/**
 * State and actions for the active modal occurrence's native presentation.
 *
 * The shell owns the modal's lifetime: the occurrence is presented for exactly as long as the shell
 * composes the host for it. [onDismissRequest] only asks; AppNav can ignore it while a transition
 * is pending or refuse it through managed Back policy. A host must therefore never hide itself.
 * Keep the window shown until the shell stops composing it. A Material sheet calls its own dismiss
 * callback only after hiding, so in `confirmValueChange` call [onDismissRequest] and return false
 * for `SheetValue.Hidden`.
 */
public class NavigationModalPresentation internal constructor(
    public val id: String,
    public val entryCount: Int,
    /** False while AppNav ignores dismissal requests. True does not promise Back policy will allow it. */
    public val canDismiss: Boolean,
    public val onDismissRequest: () -> Unit,
)

/**
 * Renders the shell with a caller-provided modal window. The [modalHost] must compose its mounted
 * content whenever the shell invokes it, even while [NavigationModalPresentation.canDismiss] is
 * false. The shell needs that content to settle before it can acknowledge the projection. Use
 * `canDismiss` only for dismissal controls and route dismissal requests through
 * [NavigationModalPresentation.onDismissRequest].
 * That callback preserves AppNav's transition gate and managed Back policy. A host that draws in
 * the Activity window instead of its own still gets system Back: the shell routes it to the modal.
 *
 * A projection with a [NavigationProjection.split] shows both columns when the window is at least 840 dp
 * wide and 480 dp tall: the primary column's top in a 360 dp list pane, a divider, and the secondary
 * column's top or [LocalNavigationSplitPlaceholder] when nothing is selected. Otherwise it shows one stack: the primary
 * column, with the secondary column on top while [NavigationSplit.compactColumn] is secondary. The
 * placeholder is not a navigation entry; it may be composed twice while a pane animates.
 */
@OptIn(ExperimentalMaterial3Api::class)
@Composable
public fun AppNavNavigationShell(
    target: NavigationProjection,
    report: (NavigationObservation) -> Unit,
    modalHost: @Composable (NavigationModalPresentation, @Composable () -> Unit) -> Unit,
    requestBack: (suspend () -> ManagedBackResult)? = null,
    branchLabel: @Composable (NavigationBranch) -> Unit = { Text(it.title) },
    unavailableContent: @Composable (MountedEntry) -> Unit = { UnavailableContent() },
    animations: NavigationAnimations = DefaultAnimations,
    onBackFailure: (Throwable) -> Unit = { Log.e("AppNav", "Managed Back failed", it) },
    controls: @Composable () -> Unit = {},
) {
    val primaryBackState = remember { StackBackState() }
    val modalBackState = remember { StackBackState() }
    val presentation = remember { PresentedProjection(target) }
    val previousTarget = presentation.target
    // A refresh of the exact same mounts can acknowledge the committed stack while its Back
    // preview is still on screen. Keep the scene until a cancellation settles or the presenter
    // accepts the pop, so Nav3 can finish the same transition using its original animation origins.
    val previousSurface = presentation.surface
    val retainingRefresh = target.isRefreshOf(previousTarget) && previousSurface != null &&
        if (previousSurface.awaitingAcceptance) presentation.refresh?.surface === previousSurface
        else requestBack == null && previousSurface.canNavigate &&
            (primaryBackState.previewUnsettled || modalBackState.previewUnsettled)
    val presentedTarget = if (retainingRefresh) previousTarget else target
    val surface = remember(presentedTarget.revision) { DisplayedSurface(presentedTarget) }
    // A layout change waits for a Back gesture under way, in Nav3 or through managed Back, so the callback
    // that started it keeps its enabled state and the Back it completes. The new layout applies once the
    // gesture ends. Only a split reads window size and observes the dispatcher for layout changes.
    val twoPanes = if (presentedTarget.split != null) {
        val dispatcher = LocalNavigationEventDispatcherOwner.current?.navigationEventDispatcher
        val gesture = remember(dispatcher) { dispatcher?.transitionState ?: MutableStateFlow(NavigationEventTransitionState.Idle) }
            .collectAsState()
        val inBackGesture = remember(gesture) {
            derivedStateOf { gesture.value is NavigationEventTransitionState.InProgress }
        }
        val window = LocalWindowInfo.current
        val windowShowsBothColumns = remember(window) { derivedStateOf { showsBothColumns(window.containerDpSize) } }
        val layoutLatch = remember { LayoutLatch(windowShowsBothColumns.value) }
        val twoPanes = if (inBackGesture.value) layoutLatch.twoPanes else windowShowsBothColumns.value
        SideEffect { if (!inBackGesture.value) layoutLatch.twoPanes = twoPanes }
        twoPanes
    } else false
    val origins = remember { NavigationOrigins() }
    val backScope = rememberCoroutineScope()
    var managedBackInFlight by remember { mutableStateOf(false) }
    val branchStates = rememberSaveableStateHolder()
    val retainedBranches = rememberSaveable(saver = BranchKeysSaver) { mutableSetOf<String>() }
    val branchEntryStates = rememberSaveableStateHolder()
    // Write through a saveable object without triggering a recomposition for the same target.
    val entryHistory = rememberSaveable(saver = BranchEntryState.Saver) { BranchEntryState() }
    val stagedEntryState = remember(presentedTarget) { entryHistory.stage(presentedTarget) }
    // An exiting scene can still render an entry removed by a local Back or staged target.
    // Keep one movable provider per retained occurrence, including ones eligible for rollback.
    val retainedEntryContent = stagedEntryState.retainedKeys.associateWith { stateKey ->
        key(stateKey) {
            remember(branchEntryStates) {
                movableContentOf<@Composable () -> Unit> { body ->
                    branchEntryStates.SaveableStateProvider(stateKey, body)
                }
            }
        }
    }
    SideEffect {
        presentation.target = presentedTarget
        presentation.surface = surface
        entryHistory.apply(stagedEntryState, branchEntryStates::removeState)
        // A zoom belongs to a one-pane selection. Side by side the selection shows beside its source, so drop
        // every origin there; a later fold must not replay a zoom.
        if (twoPanes && presentedTarget.split != null) origins.dropSplit(presentedTarget)
        origins.stage(presentedTarget)
        val currentBranches = presentedTarget.branches.mapTo(mutableSetOf(), NavigationBranch::branch)
        (retainedBranches - currentBranches).forEach(branchStates::removeState)
        retainedBranches.retainAll(currentBranches)
        retainedBranches.addAll(currentBranches)
    }
    val branch = surface.branch
    val primary = surface.branches[branch].orEmpty()
    val secondary = surface.secondary
    val compact = surface.compactColumn
    val modal = surface.modal
    val modalId = presentedTarget.modalId.takeIf { modal.isNotEmpty() }.orEmpty()
    // A split hands Nav3 one flattened stack: the primary column, then the secondary column.
    val branchEntryContent = if (presentedTarget.isBranchHost && compact == null) {
        primary.associate { entry ->
            val stateKey = stagedEntryState.current.getValue(BranchEntry(branch, entry.entryId))
            entry.entryId to retainedEntryContent.getValue(stateKey)
        }
    } else null
    val expectedPrimary = StackRender(presentedTarget.revision, branch, primary + secondary, primary.size, compact, branchEntryContent)
        .takeIf { primary.isNotEmpty() }
    val expectedModal = StackRender(presentedTarget.revision, modalId, modal).takeIf { modal.isNotEmpty() }
    var renderedPrimary by remember { mutableStateOf<StackRender?>(null) }
    var renderedModal by remember { mutableStateOf<StackRender?>(null) }
    val latestReport by rememberUpdatedState(report)
    val latestBackFailure by rememberUpdatedState(onBackFailure)
    val latestSurface by rememberUpdatedState(surface)
    val observation = NavigationObservation(
        target.revision,
        branch,
        primary.map(MountedEntry::entryId),
        modalId,
        modal.map(MountedEntry::entryId),
        secondary.map(MountedEntry::entryId),
        compact,
    )

    fun acknowledgeRefresh() {
        val acknowledged = presentation.refresh?.takeIf { it.surface === surface }?.observation
        if (acknowledged?.revision != target.revision) {
            val committed = (acknowledged ?: observation).copy(revision = target.revision)
            latestReport(committed)
            presentation.refresh = AcknowledgedRefresh(surface, committed)
        }
    }
    LaunchedEffect(observation, renderedPrimary, renderedModal) {
        if (retainingRefresh) acknowledgeRefresh()
        if (renderedPrimary == expectedPrimary && renderedModal == expectedModal) {
            if (observation != presentation.refresh?.observation || (!retainingRefresh && surface.hasReported)) {
                latestReport(observation)
            }
            if (!retainingRefresh) surface.hasReported = true
        }
    }
    LaunchedEffect(presentedTarget, observation, renderedPrimary, renderedModal) {
        if (presentedTarget.selectedBranch == branch &&
            presentedTarget.branches.firstOrNull { it.branch == branch }?.entries.orEmpty() == primary &&
            presentedTarget.split?.secondaryEntries.orEmpty() == secondary && presentedTarget.split?.compactColumn == compact &&
            presentedTarget.modalEntries == modal && renderedPrimary == expectedPrimary && renderedModal == expectedModal
        ) {
            origins.prune(presentedTarget)
            surface.awaitingAcceptance = false
        }
    }
    fun canNavigate() = !retainingRefresh && surface.canNavigate && !managedBackInFlight
    // Branch selection and custom Back plans can apply even when a regular stack has no local pop.
    // Splits retain their layout-specific exit behavior.
    val managedRootBack = requestBack != null && presentedTarget.split == null && expectedPrimary != null
    fun back(modalBack: Boolean, redispatch: (() -> Unit)? = null) {
        if (!canNavigate()) return
        val canPop = surface.hasBack(modalBack, twoPanes)
        if (!canPop && !(managedRootBack && !modalBack && redispatch != null)) return
        if (requestBack == null) {
            if (modalBack) surface.popModal() else surface.popPrimary(twoPanes)
        } else {
            managedBackInFlight = true
            backScope.launch {
                try {
                    val result = requestBack()
                    if (result == ManagedBackResult.Unhandled && !modalBack && latestSurface === surface) {
                        currentCoroutineContext().ensureActive()
                        redispatch?.invoke()
                    }
                } catch (failure: Throwable) {
                    if (failure is CancellationException && !currentCoroutineContext().isActive) throw failure
                    latestBackFailure(failure)
                } finally {
                    managedBackInFlight = false
                }
            }
        }
    }

    fun completeSceneBack(modal: Boolean) {
        if (retainingRefresh && surface.canNavigate) {
            // Publish the unchanged stack first, then let Nav3 finish toward the scene it previewed.
            acknowledgeRefresh()
            if (modal) surface.popModal() else surface.popPrimary(twoPanes)
        } else {
            back(modalBack = modal)
        }
    }

    val modalShown = modal.isNotEmpty()
    val primaryHasBack = surface.hasBack(modalBack = false, twoPanes)
    val allowNativePreview = surface.canNavigate && !managedBackInFlight && requestBack == null
    val allowPrimaryPreview = !modalShown && primaryHasBack && allowNativePreview
    val allowModalPreview = modalShown && allowNativePreview && modal.size > 1
    // Consume Back within the shell while a managed request or a presentation is pending. A modal
    // host need not have its own window, so while a modal is shown the shell takes Back for it.
    ShellBackHandler(
        enabled = if (modalShown) !allowModalPreview
            else !allowPrimaryPreview && (primaryHasBack || managedRootBack || !canNavigate()),
    ) { redispatch ->
        back(modalBack = modalShown, redispatch = redispatch)
    }

    Scaffold(
        topBar = controls,
        bottomBar = {
            val selected = presentedTarget.branches.indexOfFirst { it.branch == branch }
            if (presentedTarget.isBranchHost && selected >= 0) {
                PrimaryScrollableTabRow(selectedTabIndex = selected, edgePadding = 0.dp) {
                    presentedTarget.branches.forEach { tab ->
                        Tab(
                            selected = tab.branch == branch,
                            enabled = canNavigate() && modal.isEmpty(),
                            onClick = { if (canNavigate()) surface.selectBranch(tab.branch) },
                            text = { branchLabel(tab) },
                        )
                    }
                }
            }
        },
    ) { padding ->
        Box(Modifier.fillMaxSize().padding(padding)) {
            if (expectedPrimary == null) {
                SideEffect { renderedPrimary = null }
            } else {
                branchStates.SaveableStateProvider(branch) {
                    MountedStack(
                        expectedPrimary, presentedTarget.transition, animations, origins, allowPrimaryPreview,
                        primaryBackState, { completeSceneBack(modal = false) }, unavailableContent, twoPanes, rootsHaveNoUp = true,
                    ) {
                        renderedPrimary = it
                    }
                }
            }
        }
    }
    if (expectedModal == null) {
        SideEffect { renderedModal = null }
    } else {
        key(modalId) {
            val dismiss by rememberUpdatedState({ back(modalBack = true) })
            var mounted by remember { mutableStateOf(false) }
            DisposableEffect(Unit) {
                mounted = true
                onDispose { mounted = false }
            }
            // A modal ID names the declared modal, so a revision can replace its occurrence in place.
            // The root entry ID identifies the occurrence, which keeps a retired callback inert.
            val occurrence = modal.first().entryId
            val currentOccurrence by rememberUpdatedState(occurrence)
            var contentComposed by remember(presentedTarget.revision, occurrence) { mutableStateOf(false) }
            if (!contentComposed) {
                LaunchedEffect(presentedTarget.revision, occurrence) {
                    delay(ModalContentWarningDelayMillis)
                    if (!contentComposed) {
                        Log.w("AppNav", "modalHost has not composed content() for modal '$modalId' " +
                            "at revision ${presentedTarget.revision}. Compose content() even when canDismiss is false.")
                    }
                }
            }
            modalHost(NavigationModalPresentation(modalId, modal.size, canNavigate()) {
                if (mounted && currentOccurrence == occurrence) dismiss()
            }) {
                SideEffect { contentComposed = true }
                MountedStack(expectedModal, presentedTarget.transition, animations, origins, allowModalPreview,
                    modalBackState, { completeSceneBack(modal = true) }, unavailableContent) {
                    renderedModal = it
                }
            }
        }
    }
}

@Composable
private fun ShellBackHandler(enabled: Boolean, onBack: (redispatch: () -> Unit) -> Unit) {
    val dispatcher = LocalOnBackPressedDispatcherOwner.current?.onBackPressedDispatcher
        ?: error("No OnBackPressedDispatcherOwner was provided")
    val lifecycleOwner = LocalLifecycleOwner.current
    val latestOnBack by rememberUpdatedState(onBack)
    val callback = remember(dispatcher, lifecycleOwner) {
        object : OnBackPressedCallback(enabled) {
            override fun handleOnBackPressed() {
                latestOnBack {
                    if (isEnabled && lifecycleOwner.lifecycle.currentState.isAtLeast(Lifecycle.State.STARTED)) {
                        // Continue the same press with the next dispatcher callback in precedence order.
                        isEnabled = false
                        try {
                            dispatcher.onBackPressed()
                        } finally {
                            isEnabled = true
                        }
                    }
                }
            }
        }
    }
    SideEffect { callback.isEnabled = enabled }
    DisposableEffect(dispatcher, lifecycleOwner, callback) {
        dispatcher.addCallback(lifecycleOwner, callback)
        onDispose {
            callback.isEnabled = false
            callback.remove()
        }
    }
}

@Composable
private fun DefaultModalHost(
    presentation: NavigationModalPresentation,
    content: @Composable () -> Unit,
) {
    Dialog(
        onDismissRequest = presentation.onDismissRequest,
        properties = DialogProperties(dismissOnClickOutside = false),
    ) {
        Surface(shape = MaterialTheme.shapes.large) {
            Column(Modifier.fillMaxWidth()) {
                TextButton(
                    onClick = presentation.onDismissRequest,
                    enabled = presentation.canDismiss,
                ) {
                    Text(if (presentation.entryCount > 1) "Back" else "Dismiss")
                }
                Box(Modifier.fillMaxWidth().fillMaxHeight(0.8f)) {
                    content()
                }
            }
        }
    }
}

@Composable
private fun UnavailableContent() {
    Box(Modifier.fillMaxSize(), contentAlignment = Alignment.Center) {
        Text("Screen unavailable")
    }
}

private class DisplayedSurface(target: NavigationProjection) {
    var branch by mutableStateOf(target.selectedBranch)
        private set
    var branches by mutableStateOf(target.branches.associate { it.branch to it.entries })
        private set
    var modal by mutableStateOf(target.modalEntries)
        private set
    var secondary by mutableStateOf(target.split?.secondaryEntries.orEmpty())
        private set
    /** The split's column on top in one pane, or null without a split. */
    var compactColumn by mutableStateOf(target.split?.compactColumn)
        private set
    var hasReported by mutableStateOf(false)
    var awaitingAcceptance by mutableStateOf(false)
    val canNavigate: Boolean get() = hasReported && !awaitingAcceptance

    private fun splitBack(twoPanes: Boolean): SplitBack? = compactColumn?.let {
        splitBack(branches[branch].orEmpty().size, secondary.size, it, twoPanes)
    }

    fun hasBack(modalBack: Boolean, twoPanes: Boolean): Boolean = when {
        modalBack -> modal.isNotEmpty()
        modal.isNotEmpty() -> false
        else -> splitBack(twoPanes)?.let { it != SplitBack.None } ?: (branches[branch].orEmpty().size > 1)
    }

    // The presenter validates each native gesture against the last accepted surface. A tab switch
    // followed immediately by Back must report two changes, even if Compose can coalesce frames.
    fun selectBranch(selected: String) {
        if (canNavigate && modal.isEmpty() && selected != branch) {
            awaitingAcceptance = true
            branch = selected
        }
    }

    fun popPrimary(twoPanes: Boolean) {
        val entries = branches[branch].orEmpty()
        if (!canNavigate || modal.isNotEmpty()) return
        when (splitBack(twoPanes)) {
            null -> if (entries.size > 1) {
                awaitingAcceptance = true
                branches = branches + (branch to entries.dropLast(1))
            }
            SplitBack.None -> Unit
            SplitBack.PopSecondary -> {
                awaitingAcceptance = true
                secondary = secondary.dropLast(1)
            }
            SplitBack.CloseSecondary -> {
                awaitingAcceptance = true
                secondary = emptyList()
                compactColumn = NavigationSplitColumn.Primary
            }
            SplitBack.PopPrimary -> {
                awaitingAcceptance = true
                branches = branches + (branch to entries.dropLast(1))
                secondary = emptyList()
                compactColumn = NavigationSplitColumn.Primary
            }
        }
    }

    fun popModal() {
        if (canNavigate && modal.isNotEmpty()) {
            awaitingAcceptance = true
            modal = modal.dropLast(1)
        }
    }
}

/** A rendered stack. For a split, [entries] is the flattened stack and [primaryCount] its primary column's size. */
private data class StackRender(
    val revision: Long,
    val stackId: String,
    val entries: List<MountedEntry>,
    val primaryCount: Int = entries.size,
    val compactColumn: NavigationSplitColumn? = null,
    val branchEntryContent: Map<String, EntryContent>? = null,
) {
    val isSplit: Boolean get() = compactColumn != null
    val primary: List<MountedEntry> get() = entries.take(primaryCount)
    val secondary: List<MountedEntry> get() = entries.drop(primaryCount)

    /** The stack a single pane presents: the primary column, then the secondary column while it is on top. */
    val presented: List<MountedEntry>
        get() = if (compactColumn == NavigationSplitColumn.Secondary) entries else primary

    /** The entries on screen once settled. Two panes show both columns' tops; one pane shows its top. */
    fun visible(twoPanes: Boolean): List<MountedEntry> = when {
        !isSplit -> listOfNotNull(entries.lastOrNull())
        twoPanes -> listOfNotNull(primary.lastOrNull(), secondary.lastOrNull())
        else -> listOfNotNull(presented.lastOrNull())
    }

    /** Whether the entry's pane has no Up backed by the shell's Back action. */
    fun isNavigationRoot(index: Int, twoPanes: Boolean): Boolean {
        if (index == 0) return true
        val compact = compactColumn ?: return false
        return when (splitBack(primaryCount, entries.size - primaryCount, compact, twoPanes)) {
            SplitBack.None -> true
            SplitBack.PopPrimary -> index >= primaryCount
            SplitBack.PopSecondary, SplitBack.CloseSecondary -> index < primaryCount
        }
    }

    fun columnOf(index: Int): NavigationSplitColumn? = when {
        !isSplit -> null
        index < primaryCount -> NavigationSplitColumn.Primary
        else -> NavigationSplitColumn.Secondary
    }
}

private class LayoutLatch(var twoPanes: Boolean)

private class PresentedProjection(var target: NavigationProjection) {
    var surface: DisplayedSurface? = null
    var refresh: AcknowledgedRefresh? = null
}

private data class AcknowledgedRefresh(val surface: DisplayedSurface, val observation: NavigationObservation)

private fun NavigationProjection.isRefreshOf(previous: NavigationProjection): Boolean =
    revision != previous.revision && transition.operation == "refresh" &&
        copy(revision = previous.revision, transition = previous.transition) == previous

private class StackBackState {
    var navigation by mutableStateOf<NavigationEventState<SceneInfo<MountedEntry>>?>(null)
    var cancelSettling by mutableStateOf(false)
    val previewUnsettled by derivedStateOf {
        cancelSettling || navigation?.transitionState is NavigationEventTransitionState.InProgress
    }
}

private typealias EntryContent = @Composable (@Composable () -> Unit) -> Unit

private class SceneRenderHistory {
    var shownRevision: Long? = null
    var settledStack: StackRender? = null
    var isStillSettled: () -> Boolean = { false }
}

@Composable
private fun MountedStack(
    stack: StackRender,
    presentation: NavigationPresentationTransition,
    animations: NavigationAnimations,
    origins: NavigationOrigins,
    allowBackPreview: Boolean,
    backState: StackBackState,
    onBack: () -> Unit,
    unavailableContent: @Composable (MountedEntry) -> Unit,
    twoPanes: Boolean = false,
    rootsHaveNoUp: Boolean = false,
    onSettled: (StackRender) -> Unit,
) {
    val branchEntryContent = stack.branchEntryContent
    val entryStates = if (branchEntryContent == null) rememberSaveableStateHolder() else null
    val history = remember { SceneRenderHistory() }
    var lastReset by remember { mutableLongStateOf(0) }
    val newRevision = history.shownRevision?.let { it != stack.revision } == true
    val resetScene = newRevision && presentation.resetsOrigins &&
        (history.settledStack?.copy(revision = stack.revision) != stack || !history.isStillSettled())
    val epoch = if (resetScene) stack.revision else lastReset

    val retainedContents = remember { mutableMapOf<String, EntryContent>() }
    val entryContents = if (entryStates != null) remember(stack.entries) {
        stack.entries.associate { entry ->
            val entryId = entry.entryId
            val content = retainedContents[entryId] ?: movableContentOf<@Composable () -> Unit> { body ->
                entryStates.SaveableStateProvider(entryId, body)
            }
            entryId to content
        }
    } else checkNotNull(branchEntryContent)
    val currentEntryIds by rememberUpdatedState(entryContents.keys)
    val removeEntryState = if (entryStates != null) remember(entryStates) {
        NavEntryDecorator<MountedEntry>(onPop = { key ->
            // An outgoing scene can report a pop after a replacement scene has reclaimed the entry.
            if (key is String && key !in currentEntryIds) {
                retainedContents.remove(key)
                entryStates.removeState(key)
            }
        }) { it.Content() }
    } else null
    SideEffect {
        if (entryStates != null) {
            // A popped entry can still be composing its provider while its exit animation runs.
            // Keep the same movable content available until Nav3 reports that the entry has left.
            retainedContents.putAll(entryContents)
            if (resetScene) {
                // Replacing the entire scene also retires entries that Nav3 never sees as popped.
                for (entryId in retainedContents.keys - entryContents.keys) {
                    retainedContents.remove(entryId)
                    entryStates.removeState(entryId)
                }
            }
        }
        history.shownRevision = stack.revision
        lastReset = epoch
    }
    key(epoch) {
        StackScene(stack, presentation, animations, origins, allowBackPreview, backState, onBack, unavailableContent,
            twoPanes, rootsHaveNoUp, entryContents, removeEntryState) { seen, isStillSettled ->
            history.settledStack = seen
            history.isStillSettled = isStillSettled
            onSettled(seen)
        }
    }
}

@Composable
private fun StackScene(
    stack: StackRender,
    presentation: NavigationPresentationTransition,
    animations: NavigationAnimations,
    origins: NavigationOrigins,
    allowBackPreview: Boolean,
    backState: StackBackState,
    onBack: () -> Unit,
    unavailableContent: @Composable (MountedEntry) -> Unit,
    twoPanes: Boolean,
    rootsHaveNoUp: Boolean,
    entryContents: Map<String, EntryContent>,
    removeEntryState: NavEntryDecorator<MountedEntry>?,
    onSettled: (StackRender, () -> Boolean) -> Unit,
) {
    val currentStack by rememberUpdatedState(stack)
    val currentTwoPanes by rememberUpdatedState(twoPanes)
    val currentRootsHaveNoUp by rememberUpdatedState(rootsHaveNoUp)
    val currentPresentation by rememberUpdatedState(presentation)
    val currentUnavailable by rememberUpdatedState(unavailableContent)
    val settled by rememberUpdatedState(onSettled)
    SharedTransitionLayout {
        val sharedScope = this
        val composed = remember { mutableStateMapOf<MountedEntry, Int>() }
        var backCancellations by remember { mutableLongStateOf(0L) }
        val navigationState = remember { mutableStateOf<NavigationEventState<SceneInfo<MountedEntry>>?>(null) }
        val undecorated = remember(stack.entries, stack.primaryCount, stack.compactColumn, entryContents, presentation, animations) {
            stack.entries.mapIndexed { index, entry ->
                val column = stack.columnOf(index)
                val metadata = animations.metadataFor(entry, presentation) + (AppNavMountedEntry to entry) +
                    listOfNotNull(column?.let { AppNavSplitColumn to it })
                NavEntry(entry, contentKey = entry.entryId, metadata = layoutGuarded(metadata)) {
                    val animationScope = LocalNavAnimatedContentScope.current
                    val transition = animationScope.transition
                    val expected = currentStack
                    val context = currentPresentation
                    DisposableEffect(entry) {
                        composed[entry] = composed.getOrDefault(entry, 0) + 1
                        onDispose {
                            val remaining = composed.getValue(entry) - 1
                            if (remaining == 0) composed.remove(entry) else composed[entry] = remaining
                        }
                    }
                    val expanded = expected.isSplit && currentTwoPanes
                    // A selection shown beside its source does not zoom, and an unfold drops a zoom already shown.
                    val origin = if (expanded) null else origins.pushFor(entry, expected.revision, context, expected.presented)
                    val scope = NavigationEntryScope(
                        entry, expected.revision, context, origin,
                        sharedScope, animationScope,
                        backProgress = {
                            (navigationState.value?.transitionState as? NavigationEventTransitionState.InProgress)
                                ?.latestEvent?.progress
                        },
                        backCancellations = { backCancellations },
                        splitColumn = column,
                        // Keep the entry's stack context while it animates out.
                        isSplitExpanded = stack.isSplit && currentTwoPanes,
                        isNavigationRoot = currentRootsHaveNoUp && stack.isNavigationRoot(index, currentTwoPanes),
                    )
                    // Keep settlement effects in the scene. Only move the mounted UI and its registry.
                    entryContents.getValue(entry.entryId).invoke {
                        CompositionLocalProvider(LocalNavigationEntryScope provides scope) {
                            if (entry.mount == 0L) currentUnavailable(entry) else OahuMount(entry.mount)
                        }
                    }
                    // The visible top settles the stack; in two panes that is the detail pane's entry.
                    if (entry == expected.visible(currentTwoPanes).lastOrNull()) {
                        LaunchedEffect(expected, transition, currentTwoPanes, backCancellations) {
                            // Wait for the old scene and shared content before releasing mounts.
                            val isIdle = {
                                val visible = currentStack.visible(currentTwoPanes)
                                visible.lastOrNull() == entry && composed.size == visible.size && visible.all(composed::containsKey) &&
                                    transition.currentState == EnterExitState.Visible &&
                                    transition.targetState == EnterExitState.Visible &&
                                    !transition.isRunning && !sharedScope.isTransitionActive &&
                                    navigationState.value?.transitionState == NavigationEventTransitionState.Idle
                            }
                            snapshotFlow { isIdle() }.first { it }
                            if (currentStack == expected) {
                                backState.cancelSettling = false
                                settled(expected, isIdle)
                            }
                        }
                    }
                }
            }
        }
        val entries = rememberDecoratedNavEntries(
            entries = undecorated,
            entryDecorators = listOfNotNull(removeEntryState),
        )
        val compactColumn = stack.compactColumn
        val strategies = remember(compactColumn, twoPanes) {
            listOfNotNull(
                compactColumn?.let { SplitSceneStrategy(twoPanes, it) },
                SinglePaneSceneStrategy(),
            )
        }
        // Nav3 moves an entry shown by both scenes as a shared element. A split's entries change panes on a fold,
        // which must not animate, so a split renders each shared entry in the newer scene only.
        val scenes = rememberSceneState(entries, strategies,
            sharedTransitionScope = sharedScope.takeIf { compactColumn == null }, onBack = onBack)
        val navigation = rememberNavigationEventState(scenes)
        SideEffect { navigationState.value = navigation }
        DisposableEffect(backState, navigation) {
            backState.navigation = navigation
            onDispose {
                backState.navigation = null
                backState.cancelSettling = false
            }
        }
        NavigationBackHandler(
            state = navigation,
            isBackEnabled = allowBackPreview && scenes.currentScene.previousEntries.isNotEmpty(),
            onBackCancelled = {
                if (backState.navigation === navigation) backState.cancelSettling = true
                backCancellations++
            },
            onBackCompleted = onBack,
        )
        NavDisplay(
            sceneState = scenes,
            navigationEventState = navigation,
            modifier = Modifier.fillMaxSize().let {
                if (animations.sizeTransform == null) it else it.wrapContentSize(Alignment.TopStart)
            },
            sizeTransform = animations.sizeTransform,
            // A fold or unfold is not navigation, and two-pane changes animate inside their panes.
            transitionSpec = {
                splitTransform() ?: run {
                    val transition = animations.transition?.invoke(this, presentationFor(currentPresentation, "replace", origins))
                        ?: defaultTransitionSpec<MountedEntry>()(this)
                    animations.withDisplaySizeHold(this, transition)
                }
            },
            popTransitionSpec = {
                splitTransform() ?: run {
                    val transition = animations.pop?.invoke(this, presentationFor(currentPresentation, "pop", origins))
                        ?: defaultPopTransitionSpec<MountedEntry>()(this)
                    animations.withDisplaySizeHold(this, transition)
                }
            },
            predictivePopTransitionSpec = { edge ->
                splitTransform() ?: run {
                    val transition = animations.predictivePop?.invoke(this, presentationFor(currentPresentation, "pop", origins), edge)
                        ?: defaultPredictivePopTransitionSpec<MountedEntry>()(this, edge)
                    animations.withDisplaySizeHold(this, transition)
                }
            },
        )
    }
}
