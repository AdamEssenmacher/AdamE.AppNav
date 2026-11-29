package com.adamessenmacher.appnav.probe

import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.statusBarsPadding
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.runtime.snapshotFlow
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.unit.dp
import com.adamessenmacher.appnav.compose.LocalNavigationEntryScope
import com.adamessenmacher.appnav.compose.NavigationEntryScope
import com.adamessenmacher.appnav.compose.NavigationSplitColumn

@Composable
public fun PageScreen(model: PageModel) {
    val title by model.title.collectAsState()
    var localCount by rememberSaveable { mutableIntStateOf(0) }
    val sceneHeight = when (title) {
        "home-detail" -> 0.70f
        "game" -> 0.95f
        else -> 1f
    }
    val entry = LocalNavigationEntryScope.current
    if (entry?.splitColumn != null) {
        SplitPage(title, entry)
        return
    }
    Box(Modifier.fillMaxWidth().fillMaxHeight(sceneHeight), contentAlignment = Alignment.Center) {
        Column(horizontalAlignment = Alignment.CenterHorizontally) {
            Text("Page: $title", style = MaterialTheme.typography.headlineMedium)
            when (title) {
                "home-detail" -> GameControls()
                "game" -> {
                    GameCover(expanded = true)
                    GamePreviewControls()
                }
            }
            TextButton(onClick = { localCount++ }) { Text("Local count $localCount") }
        }
    }
}

// The split probe: Home rows select a game; a game's pages push in its own column.
@Composable
private fun SplitPage(title: String, entry: NavigationEntryScope) {
    val actions = LocalGameActions.current
    var localCount by rememberSaveable { mutableIntStateOf(0) }
    Column(Modifier.fillMaxSize().statusBarsPadding().padding(12.dp)) {
        Text("Page: $title", style = MaterialTheme.typography.headlineSmall)
        val gameRoot = title == "game-a" || title == "game-b"
        if (!entry.isNavigationRoot) {
            TextButton(onClick = { actions?.command?.invoke("up") }) { Text("Up") }
        }
        if (entry.splitColumn == NavigationSplitColumn.Primary) {
            listOf("game-a" to "Game A", "game-b" to "Game B").forEach { (game, label) ->
                TextButton(onClick = { actions?.command?.invoke("select-$game") }) {
                    SplitCover(game, entry)
                    Text(label, Modifier.padding(start = 12.dp))
                }
            }
            TextButton(onClick = { actions?.command?.invoke("select-default-a") }) { Text("Default A") }
            TextButton(onClick = { actions?.command?.invoke("push-home-page") }) { Text("More Home") }
        } else {
            if (gameRoot) SplitCover(title, entry, expanded = true)
            TextButton(onClick = { actions?.command?.invoke("push-game-page") }) { Text("Game page") }
        }
        TextButton(onClick = { localCount++ }) { Text("Local count $localCount") }
    }
}

// A Home row's cover zooms into the game it selects when one pane stacks the game over Home. Side by side the
// shell gives the game no origin, so the row keeps its cover.
@Composable
private fun SplitCover(game: String, entry: NavigationEntryScope, expanded: Boolean = false) {
    val key = "split-cover-$game"
    val shared = !expanded || entry.origin?.sourceKey == key
    val size = Modifier.size(if (expanded) 160.dp else 40.dp)
    val actions = LocalGameActions.current
    val modifier = if (!shared) size else with(entry.sharedTransitionScope) {
        val cover = rememberSharedContentState(key)
        if (expanded && actions != null) {
            // The UI checks count zooms: one for a one-pane selection, none for a fold or unfold.
            LaunchedEffect(cover) {
                snapshotFlow { isTransitionActive && cover.isMatchFound }.collect { zooming ->
                    if (zooming) actions.trace("split zoom active game=$game revision=${entry.revision}")
                }
            }
        }
        Modifier.sharedElement(cover, entry.animatedVisibilityScope).then(size)
    }
    Box(modifier.clip(RoundedCornerShape(12.dp)).background(Color(0xFF2C7BFF)))
}
