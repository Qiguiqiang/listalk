import com.qi.phoneaudiobridge.*
import com.qi.phoneaudiobridge.BridgeStartGate.Step
import com.qi.phoneaudiobridge.FocusPolicy.RequestResult

fun main() {
    val gate = BridgeStartGate()
    var resumed = 0
    check(gate.begin(false, true) { resumed++ } == Step.REQUEST)
    check(gate.begin(false, true) { error("duplicate callback must not replace the user's intent") } == Step.NONE)
    // The Android adapter deliberately checks only mic, not optional notifications.
    check(gate.permissions(true) == Step.START)
    check(gate.permissions(true) == Step.NONE)
    gate.starting(100)
    check(gate.tick(false, 200) == Step.NONE && resumed == 0)
    gate.tick(true, 300); gate.tick(true, 400)
    check(resumed == 1)
    check(gate.begin(false, true) { error("mic denial must not start capture") } == Step.REQUEST)
    check(gate.permissions(false) == Step.DENIED)
    check(gate.begin(false, false) { error("failed start must not pair") } == Step.START)
    gate.starting(0); check(gate.tick(false, 5000) == Step.TIMED_OUT)
    check(gate.begin(false, true) { error("destroyed activity continued") } == Step.REQUEST)
    gate.clear(); check(gate.permissions(true) == Step.NONE)
    check(gate.begin(true, false) { resumed++ } == Step.NONE && resumed == 2)
    val focus = FocusPolicy()
    fun result(r: RequestResult, retry: Boolean, t: Long) {
        focus.requestEvent(r, retry, t)?.let { focus.onFocusEvent(it, t) }
    }
    result(RequestResult.FAILED, false, 0)
    check(focus.downlinkPaused && !focus.uplinkPaused && focus.shouldReRequestFocus(2000))
    result(RequestResult.FAILED, true, 2000)
    check(!focus.shouldReRequestFocus(6999) && focus.shouldReRequestFocus(7000))
    result(RequestResult.GRANTED, true, 7000)
    check(!focus.downlinkPaused && !focus.shouldReRequestFocus(99000))
    focus.setInCall(true)
    result(RequestResult.DELAYED, false, 8000)
    check(focus.downlinkPaused && !focus.shouldReRequestFocus(99999))
    result(RequestResult.GRANTED, true, 8001)
    check(!focus.downlinkPaused && focus.uplinkPaused) // never touch the separate call gate

    val q = AudioPlayoutQueue()
    fun feed(seq: Int) = q.offer(seq, byteArrayOf((seq % 100).toByte()))
    fun sample(): Int? = q.pop(2)?.first()?.toInt()
    feed(10); check(sample() == null)
    feed(11); check(sample() == 10 && sample() == 11)
    repeat(80) { check(sample() == null) } // 800 ms of sender mute
    feed(11); feed(12); check(sample() == null) // prior sample is not replayed
    feed(13); check(sample() == 12 && sample() == 13)
    q.reset(); feed(20); feed(22); check(sample() == 20 && sample() == null && sample() == 22)
    q.reset(); feed(909); feed(910); check(sample() == 9); feed(0); feed(1); check(sample() == 0 && sample() == 1)
    q.reset(); repeat(40) { feed(it) }; check(sample() == 20)
    q.reset(); feed(10); feed(11); check(sample() == 10 && sample() == 11)
    repeat(80) { check(sample() == null) }
    var audible = 0
    repeat(500) { feed(12 + it); if (sample() != null) audible++ }
    check(audible == 499 && sample() != null) // one frame buffered; all 500 delivered
    println("Mute/resume: $audible of 500 played live, last frame buffered and drained")
    println("PASS: permissions + asynchronous launch, audio focus, and mute/unmute playout")
}
