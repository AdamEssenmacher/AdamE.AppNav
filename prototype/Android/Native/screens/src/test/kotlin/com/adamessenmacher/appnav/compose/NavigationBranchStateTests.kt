package com.adamessenmacher.appnav.compose

import androidx.activity.ComponentActivity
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
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.performClick
import org.junit.Assert.assertEquals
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

    private fun assertMaintenanceReshape(operation: String) {
        val scene = DetailScene()
        scene.editDetail()
        scene.show("inbox", operation = operation, insertUnderDetail = true)
        scene.assertDetail("edited")
        scene.assertReportedStack("inbox-entry", "extra", "detail-5")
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
            compose.waitForIdle()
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
}
