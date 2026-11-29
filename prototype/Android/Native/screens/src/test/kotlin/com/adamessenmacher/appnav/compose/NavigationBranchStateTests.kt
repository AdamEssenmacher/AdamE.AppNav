package com.adamessenmacher.appnav.compose

import androidx.activity.ComponentActivity
import androidx.activity.OnBackPressedCallback
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.test.junit4.StateRestorationTester
import androidx.compose.ui.test.junit4.v2.createAndroidComposeRule
import androidx.compose.ui.test.onAllNodesWithText
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.performClick
import kotlinx.coroutines.CompletableDeferred
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [36])
class NavigationBranchStateTests {
    @get:Rule val compose = createAndroidComposeRule<ComponentActivity>()

    @Test
    fun reopeningAnEntryRemovedFromTheSelectedTabStartsFresh() {
        val scene = DetailScene()
        scene.editDetail()
        scene.show("inbox", withDetail = false)
        scene.show("inbox")
        scene.assertDetail("fresh")
    }

    @Test
    fun reopeningAnEntryRemovedFromAHiddenTabStartsFresh() {
        val scene = DetailScene()
        scene.editDetail()
        scene.show("home")
        scene.show("home", withDetail = false)
        scene.show("home")
        scene.show("inbox")
        scene.assertDetail("fresh")
    }

    @Test
    fun selectingAndResettingATabInOneRevisionDiscardsTheRemovedEntryState() {
        val scene = DetailScene()
        scene.editDetail()
        scene.show("home")
        scene.show("inbox", withDetail = false)
        scene.show("inbox")
        scene.assertDetail("fresh")
    }

    @Test
    fun aStagedRemovalCanRollBackToTheSameEntryState() {
        val scene = DetailScene()
        scene.editDetail()
        scene.show("home")
        scene.show("inbox", withDetail = false)
        scene.show("inbox", operation = "rollback")
        scene.assertDetail("edited")
    }

    @Test
    fun recreationKeepsStateForASurvivingEntry() {
        val scene = DetailScene()
        scene.editDetail()
        scene.show("home")
        scene.restore()
        scene.show("inbox", operation = "reattach")
        scene.assertDetail("edited")
    }

    @Test
    fun recreationBetweenRemovalAndReuseDoesNotBringBackOldEntryState() {
        val scene = DetailScene()
        scene.editDetail()
        scene.show("home")
        scene.show("home", withDetail = false)
        scene.restore()
        scene.show("inbox")
        scene.assertDetail("fresh")
    }

    @Test
    fun initialReshapesTheSelectedStackAndKeepsItsTopEntryState() = assertMaintenanceReshape("initial")

    @Test
    fun refreshReshapesTheSelectedStackAndKeepsItsTopEntryState() = assertMaintenanceReshape("refresh")

    @Test
    fun rollbackReshapesTheSelectedStackAndKeepsItsTopEntryState() = assertMaintenanceReshape("rollback")

    @Test
    fun reattachReshapesTheSelectedStackAndKeepsItsTopEntryState() = assertMaintenanceReshape("reattach")

    @Test
    fun aNewRevisionCanRestoreAnEntryDuringALocalPopAnimation() {
        val scene = DetailScene()
        scene.editDetail()
        compose.mainClock.autoAdvance = false
        try {
            pressBack()
            scene.assertPopInProgress()
            scene.show("inbox")
        } finally {
            compose.mainClock.autoAdvance = true
        }
        scene.assertDetail("edited")
        scene.assertReportedStack("inbox-entry", "detail-5")
    }

    @Test
    fun rollbackCanRestoreAnEntryDuringAStagedPopAnimation() {
        val scene = DetailScene()
        scene.editDetail()
        compose.mainClock.autoAdvance = false
        try {
            scene.show("inbox", withDetail = false, operation = "pop")
            scene.assertPopInProgress()
            scene.show("inbox", operation = "rollback")
        } finally {
            compose.mainClock.autoAdvance = true
        }
        scene.assertDetail("edited")
        scene.assertReportedStack("inbox-entry", "detail-5")
    }

    private fun assertMaintenanceReshape(operation: String) {
        val scene = DetailScene()
        scene.editDetail()
        compose.mainClock.autoAdvance = false
        try {
            scene.show("inbox", operation = operation, insertUnderDetail = true)
            for (frame in 1..10) {
                compose.mainClock.advanceTimeByFrame()
                scene.assertDetail("edited")
                if (scene.hasReportedCurrentRevision()) break
            }
            scene.assertReportedStack("inbox-entry", "extra", "detail-5")
        } finally {
            compose.mainClock.autoAdvance = true
        }
    }

    private inner class DetailScene {
        private val home = NavigationBranch("home", "Home", listOf(MountedEntry("home-entry", 0)))
        private val inbox = NavigationBranch("inbox", "Inbox", listOf(MountedEntry("inbox-entry", 0)))
        private val inboxWithDetail = inbox.copy(entries = inbox.entries + MountedEntry("detail-5", 0))
        private val target = mutableStateOf(NavigationProjection(1, "inbox", true, listOf(home, inboxWithDetail), "", emptyList()))
        private val restoration = StateRestorationTester(compose)
        private val observations = mutableListOf<NavigationObservation>()

        init {
            restoration.setContent {
                AppNavNavigationShell(target.value, report = { observations.add(it) }, unavailableContent = { EditableEntry(it) })
            }
        }

        fun editDetail() {
            compose.onNodeWithText("detail-5 fresh").performClick()
            assertDetail("edited")
        }

        fun show(
            branch: String,
            withDetail: Boolean = true,
            operation: String = "",
            insertUnderDetail: Boolean = false,
        ) {
            compose.runOnIdle {
                val nextInbox = when {
                    insertUnderDetail -> inboxWithDetail.copy(
                        entries = inbox.entries + MountedEntry("extra", 0) + inboxWithDetail.entries.last(),
                    )
                    withDetail -> inboxWithDetail
                    else -> inbox
                }
                target.value = target.value.copy(
                    revision = target.value.revision + 1,
                    selectedBranch = branch,
                    branches = listOf(home, nextInbox),
                    transition = NavigationPresentationTransition(operation = operation),
                )
            }
            if (compose.mainClock.autoAdvance) compose.waitForIdle()
        }

        fun assertPopInProgress() {
            repeat(15) {
                compose.mainClock.advanceTimeByFrame()
                if (compose.onAllNodesWithText("inbox-entry fresh").fetchSemanticsNodes().isNotEmpty() &&
                    compose.onAllNodesWithText("detail-5 edited").fetchSemanticsNodes().isNotEmpty()
                ) {
                    compose.runOnIdle { assertEquals(listOf(1L), observations.map { it.revision }) }
                    return
                }
            }
            error("Expected the incoming root and outgoing detail to be visible together")
        }

        fun hasReportedCurrentRevision() = compose.runOnIdle {
            observations.lastOrNull()?.revision == target.value.revision
        }

        fun assertReportedStack(vararg entries: String) {
            compose.runOnIdle {
                val last = observations.last()
                assertEquals(target.value.revision, last.revision)
                assertEquals(entries.toList(), last.entries)
            }
        }

        fun restore() = restoration.emulateSavedInstanceStateRestore()

        fun assertDetail(state: String) {
            compose.onNodeWithText("detail-5 $state").assertExists()
        }
    }

    @Test
    fun managedBackAtSecondaryRootCanReturnToDefaultBranch() {
        val target = mutableStateOf(branchRoots("inbox"))
        var requests = 0
        compose.setContent {
            AppNavNavigationShell(target.value, report = {}, unavailableContent = { Text(it.entryId) },
                requestBack = {
                    requests++
                    // Model the projection published by AppNav when it selects the default branch.
                    target.value = target.value.copy(revision = 2, selectedBranch = "home")
                    ManagedBackResult.Handled
                })
        }
        compose.onNodeWithText("inbox-entry").assertExists()
        pressBack()
        compose.onNodeWithText("home-entry").assertExists()
        compose.runOnIdle {
            assertEquals(1, requests)
            assertFalse(compose.activity.isFinishing)
        }
    }

    @Test
    fun managedBackAtSecondaryRootCanBeVetoed() {
        var requests = 0
        compose.setContent {
            AppNavNavigationShell(branchRoots("inbox"), report = {}, unavailableContent = { Text(it.entryId) },
                requestBack = {
                    requests++
                    ManagedBackResult.Handled
                })
        }
        compose.onNodeWithText("inbox-entry").assertExists()
        pressBack()
        compose.onNodeWithText("inbox-entry").assertExists()
        compose.runOnIdle {
            assertEquals(1, requests)
            assertFalse(compose.activity.isFinishing)
        }
    }

    @Test
    fun unhandledManagedBackRedispatchesOnceAndTheShellHandlesTheNextPress() {
        val result = CompletableDeferred<ManagedBackResult>()
        var requests = 0
        var fallbacks = 0
        compose.runOnIdle {
            compose.activity.onBackPressedDispatcher.addCallback(compose.activity, object : OnBackPressedCallback(true) {
                override fun handleOnBackPressed() {
                    fallbacks++
                }
            })
        }
        compose.setContent {
            AppNavNavigationShell(branchRoots("home"), report = {}, unavailableContent = { Text(it.entryId) },
                requestBack = {
                    requests++
                    if (requests == 1) result.await() else ManagedBackResult.Handled
                })
        }
        compose.onNodeWithText("home-entry").assertExists()
        pressBack()
        pressBack()
        compose.runOnIdle {
            assertEquals(1, requests)
            assertEquals(0, fallbacks)
            result.complete(ManagedBackResult.Unhandled)
        }
        compose.runOnIdle {
            assertEquals(1, requests)
            assertEquals(1, fallbacks)
        }
        pressBack()
        compose.runOnIdle {
            assertEquals(2, requests)
            assertEquals(1, fallbacks)
        }
    }

    @Test
    fun unhandledManagedBackAtDefaultRootReachesTheActivityFallback() {
        compose.setContent {
            AppNavNavigationShell(branchRoots("home"), report = {}, unavailableContent = { Text(it.entryId) },
                requestBack = { ManagedBackResult.Unhandled })
        }
        compose.onNodeWithText("home-entry").assertExists()
        pressBack()
        compose.runOnIdle { assertTrue(compose.activity.isFinishing) }
    }

    @Test
    fun unhandledManagedBackDoesNotLeaveAfterTheProjectionChanges() {
        val target = mutableStateOf(branchRoots("home"))
        val result = CompletableDeferred<ManagedBackResult>()
        compose.setContent {
            AppNavNavigationShell(target.value, report = {}, unavailableContent = { Text(it.entryId) },
                requestBack = { result.await() })
        }
        compose.onNodeWithText("home-entry").assertExists()
        pressBack()
        compose.runOnIdle { target.value = target.value.copy(revision = 2, selectedBranch = "inbox") }
        compose.onNodeWithText("inbox-entry").assertExists()
        compose.runOnIdle { result.complete(ManagedBackResult.Unhandled) }
        compose.runOnIdle { assertFalse(compose.activity.isFinishing) }
    }

    @Test
    fun restoreKeepsSurvivingBranchStateAndDiscardsRemovedBranchState() {
        val home = NavigationBranch("home", "Home", listOf(MountedEntry("home-entry", 0)))
        val inbox = NavigationBranch("inbox", "Inbox", listOf(MountedEntry("inbox-entry", 0)))
        val both = listOf(home, inbox)
        val original = mutableStateOf(NavigationProjection(1, "inbox", true, both, "", emptyList()))
        val restored = mutableStateOf(NavigationProjection(3, "home", true, listOf(home), "", emptyList()))
        var initialTarget = original
        val restoration = StateRestorationTester(compose)
        restoration.setContent {
            val target by remember { initialTarget }
            AppNavNavigationShell(target, report = {}, unavailableContent = { EditableEntry(it) })
        }

        compose.onNodeWithText("inbox-entry fresh").performClick()
        compose.onNodeWithText("inbox-entry edited").assertExists()
        compose.runOnIdle { original.value = original.value.copy(revision = 2, selectedBranch = "home") }
        compose.onNodeWithText("home-entry fresh").performClick()
        compose.onNodeWithText("home-entry edited").assertExists()

        // Only the recreated shell sees the projection without Inbox.
        compose.runOnIdle { initialTarget = restored }
        restoration.emulateSavedInstanceStateRestore()
        compose.onNodeWithText("home-entry edited").assertExists()
        compose.runOnIdle {
            restored.value = restored.value.copy(revision = 4, selectedBranch = "inbox", branches = both)
        }
        compose.onNodeWithText("inbox-entry fresh").assertExists()
    }

    @Composable
    private fun EditableEntry(entry: MountedEntry) {
        var edited by rememberSaveable { mutableStateOf(false) }
        TextButton(onClick = { edited = true }) {
            Text("${entry.entryId} ${if (edited) "edited" else "fresh"}")
        }
    }

    private fun pressBack() = compose.runOnIdle { compose.activity.onBackPressedDispatcher.onBackPressed() }

    private fun branchRoots(selected: String) = NavigationProjection(
        revision = 1,
        selectedBranch = selected,
        isBranchHost = true,
        branches = listOf(
            NavigationBranch("home", "Home", listOf(MountedEntry("home-entry", 0))),
            NavigationBranch("inbox", "Inbox", listOf(MountedEntry("inbox-entry", 0))),
        ),
        modalId = "",
        modalEntries = emptyList(),
    )
}
