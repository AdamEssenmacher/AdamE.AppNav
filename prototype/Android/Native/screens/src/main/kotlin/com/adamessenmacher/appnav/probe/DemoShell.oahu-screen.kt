package com.adamessenmacher.appnav.probe

import android.util.Log
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.statusBarsPadding
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.unit.dp
import com.adamessenmacher.appnav.compose.AppNavNavigationShell
import com.adamessenmacher.appnav.compose.ManagedBackResult
import com.adamessenmacher.appnav.compose.MountedEntry
import com.adamessenmacher.appnav.compose.LocalNavigationSplitPlaceholder
import com.adamessenmacher.appnav.compose.NavigationBranch
import com.adamessenmacher.appnav.compose.NavigationSplit
import com.adamessenmacher.appnav.compose.NavigationSplitColumn
import com.adamessenmacher.appnav.compose.NavigationPresentationTransition
import com.adamessenmacher.appnav.compose.NavigationProjection
import java.util.concurrent.atomic.AtomicLong
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.TimeoutCancellationException
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.launch
import kotlinx.coroutines.isActive
import kotlinx.coroutines.flow.combine
import kotlinx.coroutines.flow.filterNotNull
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.withTimeout

private val backRequestIds = AtomicLong()

private fun reportBackFailure(failure: Throwable) {
    val reason = if (failure is TimeoutCancellationException) "timeout" else failure.message
    Log.i("AppNavProbe", "policy back failed: $reason")
}

@Composable
public fun DemoShellScreen(model: DemoShellModel) {
    val target by model.target.collectAsState()
    val status by model.status.collectAsState()
    val projection = remember(target) { target.toProjection() }
    val actions = remember(model) { GameActions(model::runCommand, model::recordTrace) }
    val animations = remember(actions) { gameAnimations(actions) }
    var managedBack by rememberSaveable { mutableStateOf(false) }
    var shortBackTimeout by remember { mutableStateOf(false) }
    val scope = rememberCoroutineScope()
    val requestManagedBack: suspend () -> ManagedBackResult = {
        val completionTimeoutMs = if (shortBackTimeout) 2_000L else 30_000L
        shortBackTimeout = false
        val request = backRequestIds.incrementAndGet()
        model.requestBack(request)
        try {
            withTimeout(completionTimeoutMs) {
                combine(model.completedBack, model.rejectedBack) { completed, rejected ->
                    when {
                        rejected == request -> {
                            model.recordTrace("policy back rejection observed id=$request")
                            ManagedBackResult.Handled
                        }
                        completed.requestId == request -> when (completed.disposition) {
                            BackDisposition.Handled -> ManagedBackResult.Handled
                            BackDisposition.Unhandled -> ManagedBackResult.Unhandled
                            BackDisposition.Failed -> error("Managed Back request $request failed")
                        }
                        else -> null
                    }
                }.filterNotNull().first()
            }
        } catch (canceled: CancellationException) {
            if (!currentCoroutineContext().isActive) {
                Log.i("AppNavProbe", "policy back waiter canceled id=$request")
            }
            throw canceled
        }
    }
    MaterialTheme {
        CompositionLocalProvider(
            LocalGameActions provides actions,
            LocalNavigationSplitPlaceholder provides {
                Box(Modifier.fillMaxSize(), contentAlignment = Alignment.Center) { Text("Pick a game") }
            },
        ) {
            AppNavNavigationShell(
                projection,
                report = { observed ->
                    model.report(NativeObservation(
                        observed.revision, observed.branch, observed.entries, observed.modalId, observed.modalEntries,
                        observed.secondaryEntries, observed.compactColumn?.wireName.orEmpty(),
                    ))
                },
                requestBack = if (managedBack) requestManagedBack else null,
                animations = animations,
                onBackFailure = ::reportBackFailure,
            ) {
                Column(Modifier.fillMaxWidth().statusBarsPadding().padding(horizontal = 12.dp)) {
                    Text("AppNav Compose probe", style = MaterialTheme.typography.titleLarge)
                    Row(horizontalArrangement = Arrangement.spacedBy(4.dp)) {
                        TextButton(onClick = { model.runCommand("deep-link") }) { Text("Deep link") }
                        TextButton(onClick = { model.runCommand("recreate-link") }) { Text("Recreate + link") }
                        TextButton(onClick = { model.runCommand("open-modal") }) { Text("Modal") }
                    }
                    Row {
                        TextButton(onClick = {
                            managedBack = !managedBack
                            if (managedBack) model.runCommand("deny-next-back")
                        }) {
                            Text(if (managedBack) "Managed Back: on" else "Managed Back: off")
                        }
                        if (managedBack) {
                            TextButton(onClick = { model.runCommand("step-policy-back") }) {
                                Text("Step Back test")
                            }
                        }
                    }
                    if (managedBack) {
                        Row {
                            TextButton(onClick = { model.runCommand("throw-next-back") }) { Text("Throw on next Back") }
                            TextButton(onClick = {
                                shortBackTimeout = true
                                model.runCommand("drop-next-back-completion")
                            }) { Text("Drop Back completion") }
                        }
                        Row {
                            TextButton(onClick = { shortBackTimeout = true }) { Text("Time out next Back") }
                            TextButton(onClick = { model.runCommand("recreate-activity") }) {
                                Text("Recreate Activity")
                            }
                        }
                        // Exercise the bridge even before the replacement has a navigable projection.
                        TextButton(onClick = {
                            scope.launch {
                                try {
                                    requestManagedBack()
                                } catch (failure: Throwable) {
                                    if (failure is CancellationException && !isActive) throw failure
                                    reportBackFailure(failure)
                                }
                            }
                        }) {
                            Text("Request managed Back")
                        }
                    }
                    Text(status, style = MaterialTheme.typography.labelSmall)
                }
            }
        }
    }
}

private fun ShellTarget.toProjection() = NavigationProjection(
    revision,
    selectedBranch,
    isBranchHost,
    branches.map { branch -> NavigationBranch(branch.branch, branch.title, branch.entries.map(ScreenEntry::toMountedEntry)) },
    modalId,
    modalEntries.map(ScreenEntry::toMountedEntry),
    NavigationPresentationTransition(
        transition.operation,
        transition.sourceEntryId,
        transition.destinationEntryId,
        transition.sourceKey,
        transition.sourceScreen,
        transition.destinationScreen,
    ),
    NavigationSplitColumn.fromWireName(split.compactColumn)?.let { compact ->
        NavigationSplit(split.splitId, split.secondaryId, split.secondaryEntries.map(ScreenEntry::toMountedEntry), compact)
    },
)

private fun ScreenEntry.toMountedEntry() = MountedEntry(entryId, mount)
