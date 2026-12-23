package com.qi.phoneaudiobridge

/** One user gesture, one permission sheet, one continuation. Access only on the UI thread. */
class BridgeStartGate {
    enum class Step { NONE, REQUEST, START, DENIED, TIMED_OUT }
    private var action: (() -> Unit)? = null
    private var waitingPermission = false
    private var deadline: Long? = null
    fun begin(running: Boolean, needsPermissionSheet: Boolean, ready: () -> Unit): Step {
        if (action != null) return Step.NONE
        if (running) { ready(); return Step.NONE }
        action = ready
        waitingPermission = needsPermissionSheet
        return if (waitingPermission) Step.REQUEST else Step.START
    }
    fun permissions(micGranted: Boolean): Step {
        if (!waitingPermission || action == null) return Step.NONE
        waitingPermission = false
        if (!micGranted) { clear(); return Step.DENIED }
        return Step.START
    }
    fun starting(nowMs: Long) { deadline = nowMs + 5_000L }
    fun tick(running: Boolean, nowMs: Long): Step {
        val limit = deadline ?: return Step.NONE
        if (running) {
            val next = action
            clear()
            next?.invoke()
        } else if (nowMs >= limit) { clear(); return Step.TIMED_OUT }
        return Step.NONE
    }
    fun clear() { action = null; deadline = null; waitingPermission = false }
}
