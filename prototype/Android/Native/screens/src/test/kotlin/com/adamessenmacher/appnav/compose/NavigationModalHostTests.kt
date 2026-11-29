package com.adamessenmacher.appnav.compose

import android.util.Log
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.ModalBottomSheet
import androidx.compose.material3.SheetValue
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.material3.rememberModalBottomSheetState
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.ui.test.assertIsEnabled
import androidx.activity.ComponentActivity
import androidx.compose.ui.test.junit4.v2.createAndroidComposeRule
import androidx.compose.ui.semantics.SemanticsActions
import androidx.compose.ui.test.onNodeWithContentDescription
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.performSemanticsAction
import androidx.compose.ui.test.performClick
import androidx.compose.ui.window.Dialog
import org.junit.Assert.assertEquals
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config
import org.robolectric.shadows.ShadowDialog
import org.robolectric.shadows.ShadowLog

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [36])
class NavigationModalHostTests {
    @get:Rule val compose = createAndroidComposeRule<ComponentActivity>()

    @Test
    fun missingContentWarnsOnceAndCanStillReportWhenComposed() {
        val observations = mutableListOf<NavigationObservation>()
        val showContent = mutableStateOf(false)
        compose.setContent {
            AppNavNavigationShell(
                target(), observations::add,
                modalHost = { _, content -> if (showContent.value) content() },
                unavailableContent = { Text(it.entryId) },
            )
        }

        compose.runOnIdle { assertEquals(emptyList<String>(), modalContentWarnings()) }
        compose.mainClock.advanceTimeBy(4_100)
        compose.runOnIdle {
            assertEquals(emptyList<NavigationObservation>(), observations)
            assertEquals(listOf(
                "modalHost has not composed content() for modal 'first' at revision 1. " +
                    "Compose content() even when canDismiss is false.",
            ), modalContentWarnings())
            showContent.value = true
        }
        compose.onNodeWithText("first-entry").assertExists()
        compose.runOnIdle { assertEquals(listOf("first-entry"), observations.single().modalEntries) }
    }

    @Test
    fun replacingAnUncomposedModalCancelsItsWarning() {
        val current = mutableStateOf(target())
        compose.setContent {
            AppNavNavigationShell(
                current.value, report = {},
                modalHost = { presentation, content ->
                    if (presentation.id == "second") {
                        Dialog(onDismissRequest = presentation.onDismissRequest) { content() }
                    }
                },
                unavailableContent = { Text(it.entryId) },
            )
        }

        compose.mainClock.advanceTimeBy(1_000)
        compose.runOnIdle { current.value = target("second", revision = 2) }
        compose.onNodeWithText("second-entry").assertExists()
        compose.mainClock.advanceTimeBy(2_100)
        compose.runOnIdle { assertEquals(emptyList<String>(), modalContentWarnings()) }
    }

    @Test
    fun defaultHostRendersContentAndDismissesNatively() {
        val observations = mutableListOf<NavigationObservation>()
        compose.setContent {
            AppNavNavigationShell(target(), observations::add, unavailableContent = { Text(it.entryId) })
        }

        compose.onNodeWithText("first-entry").assertExists()
        compose.onNodeWithText("Dismiss").assertIsEnabled().performClick()
        compose.onNodeWithText("first-entry").assertDoesNotExist()
        compose.runOnIdle { assertEquals("", observations.last().modalId) }
    }

    @Test
    fun customHostRendersMountedContentAndUsesManagedBackPolicy() {
        val observations = mutableListOf<NavigationObservation>()
        var requested = 0
        compose.setContent {
            AppNavNavigationShell(
                target(),
                observations::add,
                modalHost = { presentation, content ->
                    Dialog(onDismissRequest = presentation.onDismissRequest) {
                        TextButton(onClick = presentation.onDismissRequest, enabled = presentation.canDismiss) {
                            Text("Close ${presentation.id} (${presentation.entryCount})")
                        }
                        content()
                    }
                },
                requestBack = {
                    requested++
                    ManagedBackResult.Handled
                },
                unavailableContent = { Text(it.entryId) },
            )
        }

        compose.onNodeWithText("Dismiss").assertDoesNotExist()
        compose.onNodeWithText("first-entry").assertExists()
        compose.onNodeWithText("Close first (1)").assertIsEnabled()
        compose.runOnIdle {
            @Suppress("DEPRECATION")
            ShadowDialog.getLatestDialog().onBackPressed()
        }
        compose.runOnIdle {
            assertEquals(1, requested)
            assertEquals(listOf("first-entry"), observations.last().modalEntries)
        }
        compose.onNodeWithText("first-entry").assertExists()
    }

    @OptIn(ExperimentalMaterial3Api::class)
    @Test
    fun sheetHostThatVetoesHidingRequestsManagedBack() {
        val observations = mutableListOf<NavigationObservation>()
        var requested = 0
        compose.setContent {
            AppNavNavigationShell(
                target(),
                observations::add,
                modalHost = { presentation, content ->
                    val current by rememberUpdatedState(presentation)
                    val sheet = rememberModalBottomSheetState(confirmValueChange = { value ->
                        if (value == SheetValue.Hidden) current.onDismissRequest()
                        value != SheetValue.Hidden
                    })
                    ModalBottomSheet(onDismissRequest = presentation.onDismissRequest, sheetState = sheet) { content() }
                },
                requestBack = {
                    requested++
                    ManagedBackResult.Handled
                },
                unavailableContent = { Text(it.entryId) },
            )
        }

        compose.onNodeWithText("first-entry").assertExists()
        compose.runOnIdle {
            @Suppress("DEPRECATION")
            ShadowDialog.getLatestDialog().onBackPressed()
        }
        compose.runOnIdle { assertEquals(1, requested) }
        // A vetoed scrim tap never reaches the sheet's own onDismissRequest, so only the veto can ask.
        compose.onNodeWithContentDescription("Close sheet").performSemanticsAction(SemanticsActions.OnClick)
        compose.runOnIdle {
            assertEquals(2, requested)
            assertEquals(listOf("first-entry"), observations.last().modalEntries)
        }
        compose.onNodeWithText("first-entry").assertExists()
    }

    @Test
    fun retiredOccurrenceCannotDismissItsReplacement() {
        val current = mutableStateOf(target())
        var oldDismiss: (() -> Unit)? = null
        var requested = 0
        compose.setContent {
            AppNavNavigationShell(
                current.value,
                report = {},
                modalHost = { presentation, content ->
                    if (presentation.id == "first") oldDismiss = presentation.onDismissRequest
                    content()
                },
                requestBack = {
                    requested++
                    ManagedBackResult.Handled
                },
                unavailableContent = { Text(it.entryId) },
            )
        }

        compose.onNodeWithText("first-entry").assertExists()
        compose.runOnIdle { current.value = target("second", revision = 2) }
        compose.onNodeWithText("second-entry").assertExists()
        compose.runOnIdle { checkNotNull(oldDismiss).invoke() }
        compose.runOnIdle { assertEquals(0, requested) }
    }

    @Test
    fun retiredOccurrenceCannotDismissSameModalReplacement() {
        val current = mutableStateOf(target())
        var oldDismiss: (() -> Unit)? = null
        var requested = 0
        compose.setContent {
            AppNavNavigationShell(
                current.value,
                report = {},
                modalHost = { presentation, content ->
                    if (oldDismiss == null) oldDismiss = presentation.onDismissRequest
                    content()
                },
                requestBack = {
                    requested++
                    ManagedBackResult.Handled
                },
                unavailableContent = { Text(it.entryId) },
            )
        }

        compose.onNodeWithText("first-entry").assertExists()
        compose.runOnIdle { current.value = target(revision = 2, modalRoot = "first-replacement") }
        compose.onNodeWithText("first-replacement").assertExists()
        compose.runOnIdle { checkNotNull(oldDismiss).invoke() }
        compose.runOnIdle { assertEquals(0, requested) }
    }

    @Test
    fun inlineHostRoutesSystemBackThroughManagedPolicy() {
        val observations = mutableListOf<NavigationObservation>()
        var requested = 0
        compose.setContent {
            AppNavNavigationShell(
                target(),
                observations::add,
                modalHost = { _, content -> content() },
                requestBack = {
                    requested++
                    ManagedBackResult.Handled
                },
                unavailableContent = { Text(it.entryId) },
            )
        }

        compose.onNodeWithText("first-entry").assertExists()
        compose.runOnIdle { compose.activity.onBackPressedDispatcher.onBackPressed() }
        compose.runOnIdle {
            assertEquals(1, requested)
            assertEquals(listOf("first-entry"), observations.last().modalEntries)
        }
        compose.onNodeWithText("first-entry").assertExists()
        assertEquals(false, compose.activity.isFinishing)
    }

    @Test
    fun inlineHostBackDismissesModalWithoutPoppingPrimary() {
        val observations = mutableListOf<NavigationObservation>()
        compose.setContent {
            AppNavNavigationShell(
                target(primary = listOf("home-entry", "detail-entry")),
                observations::add,
                modalHost = { _, content -> content() },
                unavailableContent = { Text(it.entryId) },
            )
        }

        compose.onNodeWithText("first-entry").assertExists()
        compose.runOnIdle { compose.activity.onBackPressedDispatcher.onBackPressed() }
        compose.onNodeWithText("first-entry").assertDoesNotExist()
        compose.runOnIdle {
            assertEquals("", observations.last().modalId)
            assertEquals(listOf("home-entry", "detail-entry"), observations.last().entries)
        }
    }

    private fun modalContentWarnings() = ShadowLog.getLogsForTag("AppNav")
        .filter { it.type == Log.WARN && it.msg.startsWith("modalHost has not composed content()") }
        .map { it.msg }

    private fun target(
        modalId: String = "first",
        revision: Long = 1L,
        primary: List<String> = listOf("home-entry"),
        modalRoot: String = "$modalId-entry",
    ) = NavigationProjection(
        revision,
        "home",
        false,
        listOf(NavigationBranch("home", "Home", primary.mapIndexed { i, id -> MountedEntry(id, i.toLong()) })),
        modalId,
        listOf(MountedEntry(modalRoot, 0)),
    )
}
