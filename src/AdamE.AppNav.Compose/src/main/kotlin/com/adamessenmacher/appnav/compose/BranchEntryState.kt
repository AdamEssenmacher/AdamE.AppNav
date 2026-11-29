package com.adamessenmacher.appnav.compose

import androidx.compose.runtime.saveable.listSaver

internal data class BranchEntry(val branch: String, val entryId: String)

/** Assigns saveable keys to entry occurrences across all tabs, including uncomposed tabs. */
internal class BranchEntryState(private var snapshot: Snapshot = Snapshot()) {
    class Snapshot(
        val revision: Long = Long.MIN_VALUE,
        val nextKey: Long = 0,
        val current: Map<BranchEntry, Long> = emptyMap(),
        val pendingRemoval: Map<BranchEntry, Long> = emptyMap(),
    )

    fun stage(target: NavigationProjection): Snapshot {
        val entries = if (target.isBranchHost) {
            target.branches.flatMap { branch -> branch.entries.map { BranchEntry(branch.branch, it.entryId) } }.toSet()
        } else emptySet()
        val current = snapshot.current
        if (snapshot.revision == target.revision && entries == current.keys) return snapshot

        // A staged removal can still roll back to the previous occurrence. Keep its state for
        // that rollback. A subsequent ordinary target that reuses the ID gets a new key.
        val rollback = target.transition.operation == "rollback"
        val previous = if (rollback) current + snapshot.pendingRemoval else current
        var key = snapshot.nextKey
        val staged = entries.associateWith { previous[it] ?: key++ }
        val removed = if (rollback) emptyMap() else current.filterKeys { it !in entries }
        return Snapshot(target.revision, key, staged, removed)
    }

    fun apply(next: Snapshot, removeState: (Long) -> Unit) {
        if (next === snapshot) return
        val previousKeys = snapshot.current.values + snapshot.pendingRemoval.values
        val retainedKeys = (next.current.values + next.pendingRemoval.values).toHashSet()
        previousKeys.filterNot(retainedKeys::contains).forEach(removeState)
        snapshot = next
    }

    companion object {
        val Saver = listSaver<BranchEntryState, Any>(
            save = { state ->
                val saved = state.snapshot
                buildList {
                    add(saved.revision)
                    add(saved.nextKey)
                    add(saved.current.size)
                    for ((entry, key) in saved.current.entries + saved.pendingRemoval.entries) {
                        add(entry.branch)
                        add(entry.entryId)
                        add(key)
                    }
                }
            },
            restore = { values ->
                val entries = values.drop(3).chunked(3).map { (branch, entry, key) ->
                    BranchEntry(branch as String, entry as String) to key as Long
                }
                val currentCount = values[2] as Int
                BranchEntryState(Snapshot(
                    values[0] as Long, values[1] as Long,
                    entries.take(currentCount).toMap(), entries.drop(currentCount).toMap(),
                ))
            },
        )
    }
}
