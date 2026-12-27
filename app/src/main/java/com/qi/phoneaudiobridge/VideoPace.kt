package com.qi.phoneaudiobridge

/**
 * How much picture the way to the PC can take. The parts of a picture leave faster than a slow way
 * carries them, so the time between the first and the last one at the other end shows its speed. The
 * PC reports that, together with how far it has come and how many pictures it had to give up
 * (VIDEO_CTRL "got"). Pictures are then made so large that they fill little more than half of the way:
 * one that waits in a queue on some router is old when it arrives, and the sound waits behind it until
 * the connection breaks.
 *
 * Pure Kotlin: tools/TestPace.kt runs this very code over simulated networks.
 */
class VideoPace(private val most: Int = 90_000) {
    private class Flight(val picture: Int, val bytes: Int, val sentMs: Long, val leftMs: Long, val pausedMs: Long)

    private val flights = ArrayDeque<Flight>()
    private var answers = false
    private var shortest = -1.0 // ms until the PC has answered, without anything in the way
    private var share = -1.0 // of the time a picture may take, needed by one byte
    private var lost = 0
    private var cutMs = -CUT_PAUSE_MS
    private var firstMs = -1L

    /** Bytes one picture may take. */
    @Volatile var budget = most
        private set
    /** About the newest picture, for the log. */
    @Volatile var timing = ""
        private set
    /** The PC has got a picture. */
    @Volatile var arrived = false
        private set
    /** Pictures have been leaving for a while and the PC says that none has arrived. */
    @Synchronized fun stuck(nowMs: Long): Boolean = answers && !arrived && firstMs >= 0 && nowMs - firstMs > STUCK_MS

    /** [pcAnswers]: false for a PC up to 3.2.0, which never says what has arrived. */
    @Synchronized fun reset(pcAnswers: Boolean) {
        flights.clear(); answers = pcAnswers; shortest = -1.0; share = -1.0; lost = 0
        cutMs = -CUT_PAUSE_MS; firstMs = -1; arrived = false; timing = ""
        budget = if (pcAnswers) most / 2 else most
    }

    /** May another picture leave? Not while the PC owes an answer for longer than usual. */
    @Synchronized fun ready(nowMs: Long): Boolean {
        if (!answers) return true
        while (flights.isNotEmpty() && nowMs - flights.first().sentMs > GONE_MS) { flights.removeFirst(); cut(nowMs) }
        return flights.isEmpty() || nowMs - flights.first().sentMs < 80 + maxOf(shortest, 0.0)
    }

    /** The last part of a picture is about to leave. The first one did at [startMs], and on purpose the
     * phone has slept [pausedMs] in between. */
    @Synchronized fun sent(picture: Int, bytes: Int, startMs: Long, pausedMs: Long, nowMs: Long) {
        if (firstMs < 0) firstMs = startMs
        if (answers) flights.addLast(Flight(picture, bytes, startMs, nowMs - startMs, pausedMs))
    }

    /** The PC is done with everything up to [picture], has given up [lostSoFar] pictures, and the
     * newest one took [tookMs] from its first to its last part. */
    @Synchronized fun got(picture: Int, lostSoFar: Int, tookMs: Long, nowMs: Long) {
        if (!answers) return
        var it: Flight? = null
        while (flights.isNotEmpty() && flights.first().picture <= picture) it = flights.removeFirst()
        val more = lostSoFar > lost
        lost = lostSoFar
        if (more) { cut(nowMs); return }
        arrived = true
        val one = it?.takeIf { f -> f.picture == picture } ?: return
        val trip = (nowMs - one.sentMs).toDouble()
        timing = "${one.bytes} B left in ${one.leftMs} ms (${one.pausedMs} asleep), arrived in $tookMs, answered after ${trip.toInt()}"
        shortest = if (shortest < 0) trip else minOf(shortest + 0.05, trip) // creeps up, in case the way got longer
        // It took no longer to arrive than to leave: the way keeps up, and the phone is the slow one. Nothing
        // waits on the way then, so nearly all the time is there to be used, and its pauses do not count.
        val each = if (tookMs > one.leftMs + 3) tookMs / FILL_MS else (tookMs - one.pausedMs).coerceAtLeast(1) / PHONE_MS
        share = if (share < 0) each / one.bytes else share * 0.8 + each / one.bytes * 0.2
        val fits = (1 / share).coerceIn(LEAST.toDouble(), most.toDouble()).toInt()
        budget = if (fits < budget) fits else minOf(fits, budget + budget / 25 + 200)
    }

    private fun cut(nowMs: Long) {
        if (nowMs - cutMs < CUT_PAUSE_MS) return // the ones under way still show the same trouble
        cutMs = nowMs
        budget = maxOf(LEAST, budget * 7 / 10)
    }

    companion object {
        /** Of the 33 ms between two pictures: on the way, and leaving the phone. */
        const val FILL_MS = 19.0
        const val PHONE_MS = 29.0
        /** Below this a picture is no longer worth looking at; there are fewer of them instead. */
        const val LEAST = 10_000
        const val GONE_MS = 1000L
        const val CUT_PAUSE_MS = 250L
        const val STUCK_MS = 5000L
    }
}
