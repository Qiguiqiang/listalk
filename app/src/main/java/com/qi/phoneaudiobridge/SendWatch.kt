package com.qi.phoneaudiobridge

import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.SocketException
import java.util.concurrent.ConcurrentHashMap

/**
 * Sending without being held up for good. While the network takes nothing, the system lets send()
 * wait, and there are Wi-Fi drivers that do not get going again. One of the waiting threads would be
 * the one that notices a PC that has gone, and the phone would go on showing a connection that ended
 * long ago. A thread that sends nothing itself looks after them here, see AudioEngine.watchSends.
 *
 * Pure Kotlin: tools/TestSendWatch.kt runs this very code.
 */
class SendWatch(private val nowMs: () -> Long) {
    private class Sending(val from: DatagramSocket, val sinceMs: Long)
    private val sending = ConcurrentHashMap<Thread, Sending>()

    fun send(from: DatagramSocket, packet: DatagramPacket) {
        val now = nowMs()
        // No queue behind somebody who is waiting already: sound and pictures would be old by then.
        if (sending.values.any { it.from === from && now - it.sinceMs >= BUSY_MS }) throw SocketException("busy")
        val me = Thread.currentThread()
        sending[me] = Sending(from, now)
        try { from.send(packet) } finally { sending.remove(me) }
    }

    /** Closes the sockets that have kept a thread waiting for too long. That lets the thread go, and
     * the socket has to be opened again. */
    fun closeStuck(): Set<DatagramSocket> {
        val now = nowMs()
        val stuck = sending.values.filter { now - it.sinceMs >= STUCK_MS }.map { it.from }.toSet()
        for (s in stuck) s.close()
        return stuck
    }

    companion object {
        const val BUSY_MS = 200L
        /** Well within the five seconds of silence after which either end gives the connection up. */
        const val STUCK_MS = 2000L
    }
}
