package com.adamessenmacher.appnav.compose

import androidx.activity.ComponentActivity
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.test.junit4.StateRestorationTester
import androidx.compose.ui.test.junit4.v2.createAndroidComposeRule
import androidx.compose.ui.test.onAllNodesWithText
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.performClick
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [36])
class NavigationSceneResetTests {
    @get:Rule val compose = createAndroidComposeRule<ComponentActivity>()

    private val home = MountedEntry("home", 0)
    private val detail = MountedEntry("detail", 0)
    private val target = mutableStateOf(projection(1, "initial", home))
    private val observed = mutableListOf<Long>()

    @Test
    fun rollbackRestoresStateFromAnUnsettledPush() {
        val restoration = showShell()
        edit("home")
        compose.mainClock.autoAdvance = false
        present(2, "push", home, detail)
        assertTrue("The incoming detail composed during the push", advanceFramesUntil {
            compose.onAllNodesWithText("detail fresh").fetchSemanticsNodes().isNotEmpty()
        })
        compose.runOnIdle { assertEquals(listOf(1L), observed) }

        present(3, "rollback", home)
        // Rollback should settle directly instead of completing the original transition.
        assertTrue("Rollback settled without waiting for the push animation", advanceFramesUntil {
            compose.runOnIdle { 3L in observed }
        })
        compose.onNodeWithText("home edited").assertExists()
        compose.onNodeWithText("detail fresh").assertDoesNotExist()
        compose.runOnIdle { assertEquals(listOf(1L, 3L), observed) }

        compose.mainClock.autoAdvance = true
        restoration.emulateSavedInstanceStateRestore()
        compose.onNodeWithText("home edited").assertExists()
    }

    @Test
    fun changedRefreshKeepsSurvivorStateAndDiscardsRemovedState() {
        showShell()
        edit("home")
        present(2, "push", home, detail)
        edit("detail")

        compose.mainClock.autoAdvance = false
        present(3, "refresh", home)
        assertTrue("Refresh replaced the scene", advanceFramesUntil {
            val homeVisible = compose.onAllNodesWithText("home edited").fetchSemanticsNodes().isNotEmpty()
            val detailVisible = compose.onAllNodesWithText("detail edited").fetchSemanticsNodes().isNotEmpty()
            assertTrue("Every frame displays an entry", homeVisible || detailVisible)
            homeVisible
        })
        compose.mainClock.autoAdvance = true
        compose.onNodeWithText("home edited").assertExists()
        compose.runOnIdle { assertEquals(listOf(1L, 2L, 3L), observed) }

        // Reintroducing the old key exercises cleanup even if the projection reuses an occurrence ID.
        present(4, "push", home, detail)
        compose.onNodeWithText("detail fresh").assertExists()
    }

    @Test
    fun refreshWithTheSameVisibleEntryKeepsItsLiveState() {
        showShell()
        present(2, "push", home, detail)
        edit("detail")

        compose.mainClock.autoAdvance = false
        present(3, "refresh", detail)
        assertTrue("Refresh settled", advanceFramesUntil {
            compose.onNodeWithText("detail edited").assertExists()
            compose.runOnIdle { 3L in observed }
        })
    }

    @Test
    fun rollbackRestoresAnEntryThatIsStillAnimatingOut() {
        returnDuringPop("rollback")
    }

    @Test
    fun pushReusesAnEntryThatIsStillAnimatingOut() {
        returnDuringPop("push")
    }

    @Test
    fun settledPopDiscardsTheRemovedEntryState() {
        showShell()
        present(2, "push", home, detail)
        edit("detail")
        present(3, "pop", home)
        compose.onNodeWithText("detail edited").assertDoesNotExist()
        compose.runOnIdle { assertEquals(listOf(1L, 2L, 3L), observed) }

        present(4, "push", home, detail)
        compose.onNodeWithText("detail fresh").assertExists()
    }

    private fun returnDuringPop(operation: String) {
        showShell()
        present(2, "push", home, detail)
        edit("detail")

        compose.mainClock.autoAdvance = false
        present(3, "pop", home)
        assertTrue("The incoming home and outgoing detail are both composed", advanceFramesUntil {
            compose.onAllNodesWithText("home fresh").fetchSemanticsNodes().isNotEmpty() &&
                compose.onAllNodesWithText("detail edited").fetchSemanticsNodes().isNotEmpty()
        })
        compose.runOnIdle { assertEquals(listOf(1L, 2L), observed) }

        present(4, operation, home, detail)
        compose.mainClock.autoAdvance = true
        compose.onNodeWithText("detail edited").assertExists()
        compose.runOnIdle { assertEquals(listOf(1L, 2L, 4L), observed) }
    }

    private fun advanceFramesUntil(condition: () -> Boolean): Boolean {
        repeat(15) {
            compose.mainClock.advanceTimeByFrame()
            if (condition()) return true
        }
        return false
    }

    private fun showShell(): StateRestorationTester = StateRestorationTester(compose).also { restoration ->
        restoration.setContent {
            AppNavNavigationShell(target.value, report = { observed += it.revision }, unavailableContent = { entry ->
                var edited by rememberSaveable { mutableStateOf(false) }
                TextButton(onClick = { edited = true }) {
                    Text("${entry.entryId} ${if (edited) "edited" else "fresh"}")
                }
            })
        }
    }

    private fun edit(entryId: String) {
        compose.onNodeWithText("$entryId fresh").performClick()
        compose.onNodeWithText("$entryId edited").assertExists()
    }

    private fun present(revision: Long, operation: String, vararg entries: MountedEntry) {
        compose.runOnIdle { target.value = projection(revision, operation, *entries) }
    }

    private fun projection(revision: Long, operation: String, vararg entries: MountedEntry) =
        NavigationProjection(
            revision, "main", false, listOf(NavigationBranch("main", "Main", entries.toList())),
            "", emptyList(), NavigationPresentationTransition(operation),
        )
}
