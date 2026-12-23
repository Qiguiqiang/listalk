package com.qi.phoneaudiobridge

import java.time.Instant

/** Local diagnostic breadcrumbs only. Call sites supply fixed event names and
 * network metadata, never packet contents, credentials, audio, names or IDs. */
class ConnectionTrace(private val capacity: Int = 120) {
    private val entries = java.util.ArrayDeque<String>()
    @Synchronized fun record(nowMs: Long, event: String) {
        append("${Instant.ofEpochMilli(nowMs)} ${event.lineSequence().first().take(220)}")
    }
    @Synchronized fun restore(previous: String) {
        if (entries.isNotEmpty()) return
        previous.lineSequence().filter { it.isNotBlank() }.forEach { append(it.take(250)) }
    }
    private fun append(line: String) {
        if (entries.size >= capacity) entries.removeFirst()
        entries.addLast(line)
    }
    @Synchronized fun snapshot(): String = entries.joinToString("\n")
}
