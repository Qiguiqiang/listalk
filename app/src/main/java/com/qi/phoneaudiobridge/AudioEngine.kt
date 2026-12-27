package com.qi.phoneaudiobridge

import android.content.Context
import android.content.SharedPreferences
import android.media.AudioAttributes
import android.net.ConnectivityManager
import android.net.LinkProperties
import android.net.Network
import android.net.NetworkCapabilities
import android.net.NetworkRequest
import android.media.AudioFormat
import android.media.AudioRecord
import android.media.AudioTrack
import android.media.MediaRecorder
import android.media.audiofx.AcousticEchoCanceler
import android.media.audiofx.AutomaticGainControl
import android.media.audiofx.NoiseSuppressor
import android.os.Build
import android.system.ErrnoException
import android.system.Os
import android.system.OsConstants
import android.system.StructPollfd
import android.util.Log
import org.json.JSONArray
import org.json.JSONObject
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.security.MessageDigest
import java.util.UUID
import java.util.concurrent.ConcurrentHashMap
import kotlin.concurrent.thread
import kotlin.math.abs

/**
 * The engine: one session per PC, any number of PCs.
 *
 * - One session per PC; phone mic fans out to every connected PC.
 * - Speaker audio from all PCs is mixed (sum + clamp) with per-PC
 *   mute/volume before hitting the phone speaker.
 * - Paired-device registry persisted in SharedPreferences: deviceId, name,
 *   OS, last IP, this pair's key, auto-connect / mic-send / speaker-receive
 *   toggles, per-device volume.
 * - Presence: PCs broadcast a BEACON every 1 s. A paired PC with
 *   auto-connect ON is connected the moment its beacon appears, no tap
 *   needed. Unpaired PCs show as new devices and are remembered once paired.
 */
object AudioEngine {

    /** Localized user-visible string via the app context (set by
     *  [attachContext] / [start]); empty before a context exists. */
    private fun str(resId: Int, vararg args: Any): String {
        val ctx = appContext ?: return ""
        return if (args.isEmpty()) ctx.getString(resId) else ctx.getString(resId, *args)
    }

    /** Give the engine a context for localized strings BEFORE it starts
     *  (called from MainActivity.onCreate / BridgeService.onCreate) so
     *  status / device-name strings resolve in the selected language
     *  (AppLocale wrap of the app context) from the very first frame.
     *  Does not start the engine. */
    fun attachContext(context: Context) {
        // Board item #2: keep the engine's string context wrapped for the
        // persisted language (pre-33; a pass-through on 33+, where the
        // framework per-app locale governs). Re-wrapping on every attach
        // lets a fresh activity/service pick up a language change.
        val ctx = AppLocale.wrap(context.applicationContext)
        appContext = ctx
        val language = ctx.resources.configuration.locales[0].toLanguageTag()
        val switched = attachedLanguage.isNotEmpty() && attachedLanguage != language
        attachedLanguage = language
        ownerDeviceName(ctx)?.let { phoneName = it }
        if (switched) refreshServiceForeground() // the ongoing notification follows the switch
        if (statusText.isEmpty()) statusText = str(R.string.engine_status_not_started)
        if (playoutDiagText.isEmpty()) playoutDiagText = str(R.string.playout_diag_not_started)
    }
    @Volatile private var attachedLanguage = ""

    /** The name this phone's owner gave it. The model is often only a code such as 2211133C. */
    private fun ownerDeviceName(ctx: Context): String? = try {
        android.provider.Settings.Global.getString(ctx.contentResolver, android.provider.Settings.Global.DEVICE_NAME)
            ?.trim()?.takeIf { it.isNotEmpty() }
    } catch (_: Exception) { null }

    fun pcsConnected(n: Int): String = appContext?.resources?.getQuantityString(R.plurals.pcs_connected, n, n) ?: ""
    private const val TAG = "LisTalkCam"

    // ---------------- persistent registry ----------------

    data class PairedDevice(
        val deviceId: String,
        var name: String,
        var os: String,
        var lastIp: String,
        var token: String,
        var autoConnect: Boolean = true,
        var micSend: Boolean = true,
        var speakerRecv: Boolean = true,
        var speakerVolume: Float = 0.7f,
        var muted: Boolean = false,
        var alias: String = "",
        var lastSeenMs: Long = 0L,
        /** Compact-group pin (wave 3, plan A.2.5): pinned devices sort
         *  first among the not-connected chips; expanded cards ignore it. */
        var pinned: Boolean = false,
        /** Every address the PC says it has: at home, in the VPN, in the mesh. */
        var ips: List<String> = emptyList()
    ) {
        val displayName: String get() = alias.ifEmpty { name }
    }

    // ---------------- runtime session (one per PC) ----------------

    class Session(val ip: String) {
        @Volatile var addr: InetAddress? = null
        @Volatile var name: String = ip
        @Volatile var os: String = ""
        @Volatile var deviceId: String? = null
        @Volatile var connected = false
        @Volatile var wantConnect = false
        @Volatile var lastRxMs = 0L
        @Volatile var manualUntilMs = 0L
        @Volatile var lastHelloMs = 0L
        @Volatile var lastBeaconMs = 0L
        @Volatile var pendingPairCode: String? = null
        // unified versioning: PC version learned from HELLO_ACK / BEACON / DISCOVER_RESP
        @Volatile var pcAppVersion: String = ""
        @Volatile var pcProtoVersion: Int = -1
        @Volatile var versionMismatch: Boolean = false
        /** The secret from a scanned QR code: proves this phone to the PC, and the PC to this phone. */
        @Volatile var qrToken: String? = null
        @Volatile var channel: SecureChannel? = null
        /** The six digits to compare with the PC's screen; null when there is nothing to compare. */
        @Volatile var pendingVerifyCode: String? = null
        /** The channel whose digits this phone's user has confirmed. A new channel has new ones. */
        @Volatile var agreed: SecureChannel? = null
        @Volatile var autoConnectWhenPaired = true
        /** A PC up to 3.2.0 lets the phone in before the digits are compared: the key waits here. */
        @Volatile var pendingPairToken: String? = null
        /** When this PC was paired, for the screen to say once. */
        @Volatile var pairedMs = 0L
        /** Why the PC takes no sound from this phone, or sends none (with its PING); "" when it does. */
        @Volatile var pcMic = ""
        @Volatile var pcSpeaker = ""
        // auto-connect bookkeeping (§5: failure fuse, "just auto-connected" mark)
        @Volatile var autoInitiated = false
        @Volatile var autoFailEpisodes = 0
        @Volatile var autoPaused = false
        @Volatile var episodeStartMs = 0L
        @Volatile var lastConnectedMs = 0L
        @Volatile var connectedSinceMs = 0L
        @Volatile var justAutoConnectedMs = 0L
        // leave / re-entry tracking (v2.1 settings system): presence edges
        @Volatile var wasPresent = false
        @Volatile var absentSinceMs = 0L
        @Volatile var returnAskRaised = false
        // user tapped 忽略 on the return ask: periodic probing must not
        // re-raise it (the presence-edge path honours it too) until the
        // user accepts once or the engine restarts.
        @Volatile var returnAskDismissed = false
        // mesh-recovery tracking (v2.2 defect A, policy in SessionRecovery.kt)
        @Volatile var helloAttempts = 0
        @Volatile var firstHelloAttemptMs = 0L
        @Volatile var reResolving = false
        @Volatile var resolvingSinceMs = 0L
        /** When the PC last said that it is asking its user about this phone; it answers so to every HELLO. */
        @Volatile var askedMs = 0L
        /** The question is on the PC's screen right now. */
        val asking: Boolean get() = wantConnect && !connected && System.currentTimeMillis() - askedMs < 20_000
        /** Confirmed here, so it is the PC's turn. */
        val agreedHere: Boolean get() = agreed != null && agreed === channel
        /** Ended on purpose, here or on the PC: a short dropout must not bring it back by itself. */
        @Volatile var heldOff = false
        /** How an attempt ended, for the screen to say once: a string resource, 0 when there is nothing. */
        @Volatile var notice = 0
        // camera relay (wave 4): caps this PC advertised in HELLO_ACK,
        // whether it asked for the camera stream (VIDEO_CTRL start), and
        // the >=500 ms keyframe-request rate limit for this peer.
        @Volatile var pcCaps: Set<String> = emptySet()
        @Volatile var videoWanted = false
        @Volatile var cameraRequestId = ""
        @Volatile var cameraRequestMs = 0L
        /** What other apps on that PC list this phone's picture as. */
        @Volatile var cameraNameThere = CAMERA_ON_PC
        @Volatile var cameraEndedId = ""
        @Volatile var cameraEndedReason: String? = null
        @Volatile var lastKeyframeReqMs = 0L
        var txSeq = 0
        var pingSeq = 0
        var rxPackets = 0L
        // stats
        var lastRxSeq = -1
        var prevTransitUs = Long.MIN_VALUE
        var jitterUs = 0.0
        @Volatile var rttMs = -1.0
        @Volatile var lossPct = 0.0
        @Volatile var jitterMs = 0.0
        var winRx = 0L
        var winLost = 0L
        var winStartMs = 0L
        // jitter buffer
        val playout = AudioPlayoutQueue()
        val jitterBufferMs: Int get() = (jitterMs * 2.5).toInt().coerceIn(20, 60)

        fun resetJitterBuffer() = playout.reset()
    }

    /** Merged view for the UI device-card list. */
    data class DeviceView(
        val deviceId: String?,
        val ip: String,
        val name: String,
        val os: String,
        val paired: Boolean,
        val online: Boolean,
        val connected: Boolean,
        val rttMs: Double,
        val lossPct: Double,
        val autoConnect: Boolean,
        val micSend: Boolean,
        val speakerRecv: Boolean,
        val speakerVolume: Float,
        val muted: Boolean,
        val lastSeenMs: Long,
        val autoPaused: Boolean,
        val justAutoConnected: Boolean,
        val connectedSinceMs: Long = 0L,
        val pcAppVersion: String = "",
        val versionMismatch: Boolean = false,
        /** FB-12 density (wave 3, plan A.2.4): a connect attempt is in
         *  flight (HELLO sent, not yet confirmed) — renders expanded. */
        val connecting: Boolean = false,
        /** The PC is asking its user, so someone has to go there. */
        val asking: Boolean = false,
        /** Compact-group pin (plan A.2.5); paired devices only. */
        val pinned: Boolean = false,
        /** See Session: why this PC takes or sends no sound. */
        val pcMic: String = "",
        val pcSpeaker: String = ""
    )

    // ---------------- UI-visible aggregate state ----------------

    @Volatile var running = false
    @Volatile var statusText = ""
    @Volatile var micEnabled = true
    @Volatile var speakerEnabled = true
    @Volatile var currentRateCode = Protocol.RATE_48K
    @Volatile var reconnectCount = 0
    @Volatile var micLevel = 0f
    @Volatile var speakerLevel = 0f

    // ---- the microphone path: echo and noise removal, level ----
    /** The switch for the echo removal. */
    @Volatile var echoSuppressionEnabled = true
    /** The phone's own echo canceller runs in front of ours. */
    @Volatile var fxAecActive = false
    /** Pure Kotlin: tools/TestEcho.kt measures the very code that runs here. */
    @Volatile private var micChain = EchoProcessor()
    private val micLevelling = MicLevel()
    /** What the echo removal is doing right now, for the screen. */
    val echoStatus: EchoProcessor.Status get() = micChain.status
    private var lastSilencePollMs = 0L
    private var savedAudioMode = -1
    private var savedSpeakerphone = false

    // ---- per-direction pause policy (board item #3) ----
    /**
     * Pause decisions live in [FocusPolicy] (pure, JVM-tested). The
     * pre-#3 design had ONE focusPaused flag written by this listener
     * gating BOTH directions: any media app taking focus latched it
     * (a permanent AUDIOFOCUS_LOSS is never followed by GAIN), which
     * silently killed the mic uplink until a bridge restart. Now the
     * listener feeds ONLY the downlink side of the policy (pause /
     * duck / bounded re-request after a permanent loss), and the
     * uplink is gated ONLY by a real telephony call, detected by
     * polling AudioManager.mode for MODE_IN_CALL / MODE_RINGTONE in
     * [pollCallAndFocus] — modes the telephony stack sets and this
     * app never requests (we request MODE_IN_COMMUNICATION), so no
     * READ_PHONE_STATE permission is needed. §3.6 intent preserved:
     * while a call is up, capture keeps running locally but nothing
     * is sent — call audio must never leak to the PCs. Neither pause
     * ever overrides a user/session pause, which live in separate
     * state (per-session autoPaused, channel toggles).
     */
    val focusPolicy = FocusPolicy()
    /** Capture-side rebuild decisions (silence / read-error watchdog). */
    val captureWatchdog = CaptureWatchdog()
    /** True while the platform reports our recorder silenced (API 29+). */
    @Volatile var captureSilenced = false
        private set
    /** Times the capture watchdog rebuilt the recorder (diagnostics). */
    @Volatile var captureRebuilds = 0
    @Volatile var captureFaultText: String? = null
    @Volatile var captureFaultUntilMs = 0L
    /** True while a capture fault note should be visible in the UI. */
    val captureFaultActive: Boolean get() = System.currentTimeMillis() < captureFaultUntilMs
    private fun noteCaptureFault(text: String) {
        captureFaultText = text
        captureFaultUntilMs = System.currentTimeMillis() + 8000
    }
    /** Policy state reads for the UI / notification. */
    val uplinkCallPaused: Boolean get() = focusPolicy.uplinkPaused
    val downlinkFocusPaused: Boolean get() = focusPolicy.downlinkPaused
    val downlinkDucked: Boolean get() = focusPolicy.downlinkDucked

    private val focusChangeListener = android.media.AudioManager.OnAudioFocusChangeListener { change ->
        val event = when (change) {
            android.media.AudioManager.AUDIOFOCUS_GAIN -> FocusPolicy.FocusEvent.GAIN
            android.media.AudioManager.AUDIOFOCUS_LOSS -> FocusPolicy.FocusEvent.LOSS
            android.media.AudioManager.AUDIOFOCUS_LOSS_TRANSIENT -> FocusPolicy.FocusEvent.LOSS_TRANSIENT
            android.media.AudioManager.AUDIOFOCUS_LOSS_TRANSIENT_CAN_DUCK -> FocusPolicy.FocusEvent.LOSS_TRANSIENT_CAN_DUCK
            else -> null
        } ?: return@OnAudioFocusChangeListener
        if (running) handleFocusEvent(event)
    }

    /** Called on the main Looper for both platform callbacks and immediate grants. */
    private fun handleFocusEvent(event: FocusPolicy.FocusEvent) {
        val wasPaused = focusPolicy.downlinkPaused
        val wasDucked = focusPolicy.downlinkDucked
        focusPolicy.onFocusEvent(event, System.currentTimeMillis())
        val changed = focusPolicy.downlinkPaused != wasPaused || focusPolicy.downlinkDucked != wasDucked
        if (changed) {
            Log.i(TAG, "audio focus change $event: downlink paused=${focusPolicy.downlinkPaused} ducked=${focusPolicy.downlinkDucked} (uplink unaffected)")
            refreshServiceForeground()
        }
        if (event == FocusPolicy.FocusEvent.GAIN && (wasPaused || wasDucked)) {
            // Whoever held focus ran its own mode/route meanwhile;
            // re-assert our session configuration once (a controlled
            // exception to the set-once-at-start rule, design §3.6) —
            // but never stomp the telephony stack: while a call owns
            // the audio mode it restores ours when it ends.
            try {
                val am = appContext?.getSystemService(Context.AUDIO_SERVICE) as? android.media.AudioManager
                if (am != null && running &&
                    am.mode != android.media.AudioManager.MODE_IN_CALL &&
                    am.mode != android.media.AudioManager.MODE_RINGTONE) {
                    am.mode = android.media.AudioManager.MODE_IN_COMMUNICATION
                    applyOutputRoute()
                }
            } catch (_: Exception) {}
            Log.i(TAG, "audio focus regained: downlink resumed")
        }
    }

    // ---- call-state poll + focus re-request drive (board item #3) ----
    /**
     * Runs ~1/s from adaptLoop.
     *  - Call gate: MODE_IN_CALL / MODE_RINGTONE are set by the
     *    telephony stack only, so they are a no-permission real-call
     *    signal; transitions feed the policy, which gates the uplink
     *    (and only the uplink). Known limit: VoIP calls running in
     *    MODE_IN_COMMUNICATION are indistinguishable from our own
     *    session mode and are not detected.
     *  - Focus recovery: after a permanent focus LOSS the policy
     *    schedules bounded re-requests; perform them here. The
     *    request was built with acceptsDelayedFocusGain, so a request
     *    the system cannot grant yet is queued and GAIN arrives when
     *    the other app lets go.
     */
    private fun pollCallAndFocus(nowMs: Long) {
        val am = appContext?.getSystemService(Context.AUDIO_SERVICE) as? android.media.AudioManager ?: return
        try {
            val mode = am.mode
            val inCall = mode == android.media.AudioManager.MODE_IN_CALL ||
                mode == android.media.AudioManager.MODE_RINGTONE
            if (inCall != focusPolicy.inCall) {
                focusPolicy.setInCall(inCall)
                Log.i(TAG, "call state changed: inCall=$inCall (audio mode=$mode); uplink ${if (inCall) "paused" else "resumed"}")
                refreshServiceForeground()
            }
        } catch (_: Exception) {}
        if (focusPolicy.shouldReRequestFocus(nowMs)) {
            // The listener runs on main; serialize request results with GAIN/LOSS
            // and discard a queued retry after stop/restart or another callback.
            val req = audioFocusRequest ?: return
            traceHandler.post {
                val now = System.currentTimeMillis()
                if (running && req === audioFocusRequest && focusPolicy.shouldReRequestFocus(now)) {
                    val res = try { am.requestAudioFocus(req) } catch (_: Exception) { android.media.AudioManager.AUDIOFOCUS_REQUEST_FAILED }
                    applyFocusRequestResult(res, retry = true, nowMs = now)
                }
            }
        }
    }

    private fun applyFocusRequestResult(result: Int, retry: Boolean, nowMs: Long) {
        val outcome = when (result) {
            android.media.AudioManager.AUDIOFOCUS_REQUEST_GRANTED -> FocusPolicy.RequestResult.GRANTED
            android.media.AudioManager.AUDIOFOCUS_REQUEST_DELAYED -> FocusPolicy.RequestResult.DELAYED
            else -> FocusPolicy.RequestResult.FAILED
        }
        focusPolicy.requestEvent(outcome, retry, nowMs)?.let { handleFocusEvent(it) }
    }

    /** API 29+: is the platform muting our recorder for another
     * capture? Matched by audio session id against the active
     * recording configurations. Pre-29 exposes no such signal; the
     * silence watchdog alone covers those devices. */
    private fun refreshCaptureSilenced(rec: android.media.AudioRecord) {
        if (Build.VERSION.SDK_INT < 29) return
        try {
            val am = appContext?.getSystemService(Context.AUDIO_SERVICE) as? android.media.AudioManager ?: return
            val sid = rec.audioSessionId
            val silenced = am.getActiveRecordingConfigurations().any {
                it.clientAudioSessionId == sid && it.isClientSilenced
            }
            if (silenced != captureSilenced) {
                captureSilenced = silenced
                Log.w(TAG, "recorder silenced by another capture: $silenced")
            }
        } catch (_: Exception) {}
    }

    // ---- audio routing & capture policy (v2.1 defects 1/2/3) ----
    /** Mic sensitivity: 0 标准 / 1 高灵敏. */
    @Volatile var micSensitivity = 0
    /** Mic mode setting: 0 语音通话 / 1 高清拾音 / 2 自动 (session-boundary only). */
    @Volatile var micMode = 0
    /** Whether the live recorder was built in HD mode (no platform fx). */
    @Volatile var builtMicHd = false
        private set
    /** AudioSource the live recorder was actually built with. */
    @Volatile var builtMicSource = -1
        private set

    /** Effective HD decision, resolved ONCE when the recorder is built. */
    private fun effectiveMicHd(): Boolean =
        micMode == 1 || (micMode == 2 && headsetOutputActive)
    /** Room noise: 0 lowered (on) / 1 left alone. */
    @Volatile var nsMode = 0
    /** Loop-guard (defect 5c): own-voice return detector on the speaker path. */
    val loopGuard = LoopGuard()
    @Volatile var loopNoteUntilMs = 0L

    // ---- playout health (v2.2 speaker-no-sound fix) ----
    // The v2.1 chain could fail SILENTLY at three points: the route pin
    // was never confirmed, AudioTrack.write()'s result was discarded,
    // and nobody watched the playback head. All three are now observed:
    // the watchdog rebuilds a dead track, route drift is re-pinned once
    // per second, and the live state is exposed for the diagnostics UI.
    val playoutWatchdog = PlayoutWatchdog()
    @Volatile var trackWriteErrors = 0
    @Volatile var trackRebuilds = 0
    @Volatile var playoutFaultText: String? = null
    @Volatile var playoutFaultUntilMs = 0L
    /** True while a playout fault note should be visible in the UI. */
    val playoutFaultActive: Boolean get() = System.currentTimeMillis() < playoutFaultUntilMs
    /** One-line live playout diagnostics (settings screen). */
    @Volatile var playoutDiagText: String = ""
    /** Times the confirmed output route drifted from the pinned target. */
    @Volatile var routeReapplyCount = 0
    /** Sticky flag: setCommunicationDevice last returned false. */
    @Volatile var routePinFailed = false
    /** deviceKey of the output we last pinned (route-drift watchdog). */
    @Volatile private var expectedOutputKey: String? = null

    private fun notePlayoutFault(text: String) {
        playoutFaultText = text
        playoutFaultUntilMs = System.currentTimeMillis() + 8000
    }
    /** True while the loop-guard note should be visible in the UI. */
    val loopGuardNoteActive: Boolean get() = System.currentTimeMillis() < loopNoteUntilMs
    @Volatile private var audioFocusRequest: android.media.AudioFocusRequest? = null
    private var deviceCallback: android.media.AudioDeviceCallback? = null
    private var lastRateApplyMs = 0L
    private var silenceSinceMs = 0L
    @Volatile var txPackets = 0L
    @Volatile var rxPackets = 0L

    // ---------------- settings (v2.1: real, persisted, wired) ----------------
    // Stored in SharedPreferences "airbridge_settings" (owned by AppSettings);
    // loaded in start() and reloaded via reloadSettings() after UI changes.
    const val RECONNECT_ASK = 0   // 每次询问 (default)
    const val RECONNECT_AUTO = 1  // 总是自动
    const val RECONNECT_NEVER = 2 // 从不自动
    @Volatile var reconnectMode = RECONNECT_ASK
    @Volatile var notificationsEnabled = true
    /** User pressed 暂停 (notification / UI): all sessions dropped, auto-connect suppressed until resumed. */
    @Volatile var userPaused = false

    /** A paired PC re-appeared after a long absence and the mode is ASK:
     *  the UI banner / notification asks 连接/忽略 until the user decides. */
    data class ReturnAsk(val deviceId: String, val ip: String, val name: String, val atMs: Long)
    @Volatile var pendingReturnAsk: ReturnAsk? = null
        private set

    /** Short dropouts always auto-resume, whatever the mode. */
    private const val SHORT_DROPOUT_MS = 60_000L
    /** Cross-subnet sweep pacing (v2.2.3 FB-6): probes per 1 s adapt
     *  tick, and the idle pause between two full sweep cycles. */
    private const val SWEEP_BATCH_PER_TICK = 30
    /** The first pass is the one somebody is waiting for. */
    private const val SWEEP_BATCH_FIRST = 80
    private const val SWEEP_CYCLE_PAUSE_MS = 5_000L
    /** Absences at least this long count as "离开后回归" for the ASK prompt. */
    private const val LONG_ABSENCE_MS = 600_000L // 10 min

    fun reloadSettings() {
        val ctx = appContext ?: return
        val sp = ctx.getSharedPreferences(AppSettings.PREFS, Context.MODE_PRIVATE)
        reconnectMode = sp.getInt(AppSettings.KEY_RECONNECT_MODE, RECONNECT_ASK)
        notificationsEnabled = sp.getBoolean(AppSettings.KEY_NOTIFICATIONS, true)
        echoSuppressionEnabled = sp.getBoolean(AppSettings.KEY_ECHO, true)
        outputDeviceSel = sp.getString(AppSettings.KEY_OUTPUT_DEVICE, "auto") ?: "auto"
        inputDeviceSel = sp.getString(AppSettings.KEY_INPUT_DEVICE, "auto") ?: "auto"
        micSensitivity = sp.getInt(AppSettings.KEY_MIC_SENSITIVITY, 0)
        micMode = sp.getInt(AppSettings.KEY_MIC_MODE, 0)
        nsMode = sp.getInt(AppSettings.KEY_NS_MODE, 0)
        extraSubnetsRaw = sp.getString(AppSettings.KEY_EXTRA_SUBNETS, "") ?: ""
        if (running) {
            applyOutputRoute()
            applyInputDevice()
            // NS/AGC policy lives on the record session: re-attach live.
            try { recorder?.let { attachEffects(it.audioSessionId) } } catch (_: Exception) {}
        }
    }

    // ---------------- audio devices (headset inheritance) ----------------
    // The app inherits the phone's REAL audio devices: enumerated live
    // (API 31+ getAvailableCommunicationDevices; legacy fallback via
    // getDevices), shown by product name in Settings, applied with
    // setCommunicationDevice and CONFIRMED via the actual communication
    // device (OEMs silently reset routes — research note §1.2/§5.1).

    data class CommDevice(val type: Int, val name: String, val headset: Boolean)

    @Volatile var outputDeviceSel: String = "auto" // "auto" | "type:<t>|<name>"
    @Volatile var inputDeviceSel: String = "auto"  // "auto" | "builtin" | "type:<t>|<name>"
    /** Set when the selected output vanished and we fell back (UI note). */
    @Volatile var routeFallbackNote: String? = null
    /** A headset appeared mid-session: UI offers one-tap switch. */
    @Volatile var pendingHeadsetName: String? = null
    private var pendingHeadsetKey: String? = null
    private val knownDeviceKeys = mutableSetOf<String>()
    private var commDeviceListener: android.media.AudioManager.OnCommunicationDeviceChangedListener? = null

    private fun deviceKey(type: Int, name: String) = "type:$type|$name"

    private fun friendlyName(d: android.media.AudioDeviceInfo): String {
        val pn = try { d.productName?.toString()?.trim().orEmpty() } catch (_: Exception) { "" }
        return when (d.type) {
            android.media.AudioDeviceInfo.TYPE_BUILTIN_SPEAKER -> str(R.string.device_speaker)
            android.media.AudioDeviceInfo.TYPE_BUILTIN_EARPIECE -> str(R.string.device_earpiece)
            android.media.AudioDeviceInfo.TYPE_BUILTIN_MIC -> {
                // Several built-in mics may exist; the platform address
                // ("bottom"/"back"/"front" on many devices) tells them apart.
                val addr = if (Build.VERSION.SDK_INT >= 28) try { d.address } catch (_: Exception) { "" } else ""
                when {
                    addr.contains("bottom", true) -> str(R.string.device_phone_mic_bottom)
                    addr.contains("back", true) -> str(R.string.device_phone_mic_back)
                    addr.contains("front", true) -> str(R.string.device_phone_mic_front)
                    addr.isNotEmpty() -> str(R.string.device_phone_mic_addr, addr)
                    else -> str(R.string.device_phone_mic)
                }
            }
            else -> pn.ifEmpty {
                when (d.type) {
                    android.media.AudioDeviceInfo.TYPE_WIRED_HEADSET,
                    android.media.AudioDeviceInfo.TYPE_WIRED_HEADPHONES -> str(R.string.device_wired_headset)
                    android.media.AudioDeviceInfo.TYPE_BLUETOOTH_SCO,
                    android.media.AudioDeviceInfo.TYPE_BLUETOOTH_A2DP,
                    android.media.AudioDeviceInfo.TYPE_BLE_HEADSET,
                    android.media.AudioDeviceInfo.TYPE_BLE_SPEAKER -> str(R.string.device_bt_headset)
                    else -> str(R.string.device_audio_generic)
                }
            }
        }
    }

    private fun isHeadsetType(type: Int) = type in intArrayOf(
        android.media.AudioDeviceInfo.TYPE_WIRED_HEADSET,
        android.media.AudioDeviceInfo.TYPE_WIRED_HEADPHONES,
        android.media.AudioDeviceInfo.TYPE_BLUETOOTH_SCO,
        android.media.AudioDeviceInfo.TYPE_BLUETOOTH_A2DP,
        android.media.AudioDeviceInfo.TYPE_BLE_HEADSET,
        android.media.AudioDeviceInfo.TYPE_BLE_SPEAKER,
        android.media.AudioDeviceInfo.TYPE_USB_HEADSET
    )

    /** Live list of communication output devices (deduplicated). */
    fun commDevices(): List<CommDevice> {
        val ctx = appContext ?: return emptyList()
        return try {
            val am = ctx.getSystemService(Context.AUDIO_SERVICE) as android.media.AudioManager
            val raw: List<android.media.AudioDeviceInfo> =
                if (Build.VERSION.SDK_INT >= 31) am.availableCommunicationDevices
                else am.getDevices(android.media.AudioManager.GET_DEVICES_OUTPUTS).filter {
                    it.type == android.media.AudioDeviceInfo.TYPE_BUILTIN_SPEAKER ||
                        it.type == android.media.AudioDeviceInfo.TYPE_BUILTIN_EARPIECE ||
                        isHeadsetType(it.type)
                }
            raw.map { CommDevice(it.type, friendlyName(it), isHeadsetType(it.type)) }
                .distinctBy { deviceKey(it.type, it.name) }
        } catch (_: Exception) { emptyList() }
    }

    /** Live list of selectable headset-mic input devices (phone mic is implicit). */
    fun inputDevices(): List<CommDevice> {
        val ctx = appContext ?: return emptyList()
        return try {
            val am = ctx.getSystemService(Context.AUDIO_SERVICE) as android.media.AudioManager
            am.getDevices(android.media.AudioManager.GET_DEVICES_INPUTS)
                .filter {
                    it.type == android.media.AudioDeviceInfo.TYPE_BLUETOOTH_SCO ||
                        it.type == android.media.AudioDeviceInfo.TYPE_BLE_HEADSET ||
                        it.type == android.media.AudioDeviceInfo.TYPE_WIRED_HEADSET ||
                        it.type == android.media.AudioDeviceInfo.TYPE_USB_HEADSET
                }
                .map { CommDevice(it.type, friendlyName(it), true) }
                .distinctBy { deviceKey(it.type, it.name) }
        } catch (_: Exception) { emptyList() }
    }

    /** The device audio is ACTUALLY going to right now (confirmed, not wished). */
    fun actualOutputDevice(): CommDevice? {
        val ctx = appContext ?: return null
        return try {
            val am = ctx.getSystemService(Context.AUDIO_SERVICE) as android.media.AudioManager
            if (Build.VERSION.SDK_INT >= 31) {
                am.communicationDevice?.let { CommDevice(it.type, friendlyName(it), isHeadsetType(it.type)) }
            } else {
                @Suppress("DEPRECATION")
                when {
                    am.isBluetoothScoOn -> commDevices().firstOrNull { it.type == android.media.AudioDeviceInfo.TYPE_BLUETOOTH_SCO }
                        ?: CommDevice(android.media.AudioDeviceInfo.TYPE_BLUETOOTH_SCO, str(R.string.device_bt_headset), true)
                    am.isWiredHeadsetOn -> commDevices().firstOrNull { isHeadsetType(it.type) }
                    am.isSpeakerphoneOn -> CommDevice(android.media.AudioDeviceInfo.TYPE_BUILTIN_SPEAKER, str(R.string.device_speaker), false)
                    else -> CommDevice(android.media.AudioDeviceInfo.TYPE_BUILTIN_EARPIECE, str(R.string.device_earpiece), false)
                }
            }
        } catch (_: Exception) { null }
    }

    val outputRouteText: String get() = actualOutputDevice()?.name ?: str(R.string.device_speaker)

    /** True when the confirmed output is a headset (echo risk minimal). */
    val headsetOutputActive: Boolean get() = actualOutputDevice()?.headset == true

    /**
     * Apply the output selection (defect 1 + headset inheritance).
     * MODE_IN_COMMUNICATION stays pinned for the whole session; only the
     * communication DEVICE changes. "auto" follows device presence the
     * way the system would (headset if one is connected, else speaker —
     * never silently the earpiece). A selected device that has vanished
     * falls back to the speaker with a UI note, never to silence.
     * Bluetooth headsets take the SCO communication route; the platform
     * resamples at that device boundary — the network/session rate is
     * never renegotiated (defect 2 fixed-config rule).
     */
    /** The output device the current selection WANTS (before pinning). */
    private fun desiredOutput(devices: List<CommDevice>): CommDevice? = when {
        outputDeviceSel == "auto" ->
            devices.firstOrNull { it.headset }
                ?: devices.firstOrNull { it.type == android.media.AudioDeviceInfo.TYPE_BUILTIN_SPEAKER }
        else -> devices.firstOrNull { deviceKey(it.type, it.name) == outputDeviceSel }
            ?: run {
                routeFallbackNote = str(R.string.route_fallback_selected_gone)
                devices.firstOrNull { it.type == android.media.AudioDeviceInfo.TYPE_BUILTIN_SPEAKER }
            }
    }

    fun applyOutputRoute() {
        val ctx = appContext ?: return
        try {
            val am = ctx.getSystemService(Context.AUDIO_SERVICE) as android.media.AudioManager
            val devices = commDevices()
            val target: CommDevice? = desiredOutput(devices)
            expectedOutputKey = target?.let { deviceKey(it.type, it.name) }
            if (Build.VERSION.SDK_INT >= 31) {
                if (target != null) {
                    val dev = am.availableCommunicationDevices.firstOrNull {
                        it.type == target.type && friendlyName(it) == target.name
                    }
                    // v2.1 defect: the return value was DISCARDED — a
                    // rejected pin left audio on the earpiece with no
                    // trace anywhere. Record failures; the drift check
                    // in adaptLoop keeps re-pinning until it sticks.
                    if (dev != null && !am.setCommunicationDevice(dev)) {
                        routePinFailed = true
                        Log.w(TAG, "setCommunicationDevice(${target.name}) returned false")
                    }
                }
            } else {
                @Suppress("DEPRECATION")
                when {
                    target == null -> am.isSpeakerphoneOn = true
                    target.type == android.media.AudioDeviceInfo.TYPE_BUILTIN_SPEAKER -> { am.isSpeakerphoneOn = true; stopLegacySco(am) }
                    target.type == android.media.AudioDeviceInfo.TYPE_BUILTIN_EARPIECE -> { am.isSpeakerphoneOn = false; stopLegacySco(am) }
                    target.type == android.media.AudioDeviceInfo.TYPE_BLUETOOTH_SCO -> {
                        am.isSpeakerphoneOn = false
                        try { am.startBluetoothSco(); am.isBluetoothScoOn = true } catch (_: Exception) {}
                    }
                    else -> { am.isSpeakerphoneOn = false; stopLegacySco(am) } // wired/USB route themselves
                }
            }
            // Volume-stream fix (§3.7): the playback track rides the MEDIA
            // stream now, and a media track's output is chosen per-track —
            // pin the track's preferred device to the SAME target the
            // communication route uses, or the selector and the actual
            // output diverge (earpiece selected, speaker sounding). Runs
            // after every route application, including the re-pin right
            // after buildTrack, so a fresh track adopts the target too.
            try {
                val t = track
                if (t != null && target != null) {
                    val outs = am.getDevices(android.media.AudioManager.GET_DEVICES_OUTPUTS)
                    val match = outs.firstOrNull { it.type == target.type && friendlyName(it) == target.name }
                        ?: outs.firstOrNull { it.type == target.type }
                    if (match != null) t.setPreferredDevice(match)
                }
            } catch (_: Exception) {}
        } catch (e: Exception) {
            Log.w(TAG, "applyOutputRoute failed: ${e.message}")
        }
    }

    @Suppress("DEPRECATION")
    private fun stopLegacySco(am: android.media.AudioManager) {
        try { if (am.isBluetoothScoOn) { am.isBluetoothScoOn = false; am.stopBluetoothSco() } } catch (_: Exception) {}
    }

    /**
     * Route-drift watchdog (v2.2): once per second (from adaptLoop),
     * compare the CONFIRMED communication device against the pinned
     * target and re-pin on drift. OEM audio stacks silently reset the
     * communication device when streams start or devices change
     * (research note §1.2) — v2.1 pinned once and never verified, so a
     * reset left playback on the earpiece indefinitely.
     */
    private fun confirmOutputRoute() {
        if (Build.VERSION.SDK_INT < 31 || !running) return
        val desired = desiredOutput(commDevices()) ?: return
        val actual = actualOutputDevice() ?: return
        if (deviceKey(actual.type, actual.name) != deviceKey(desired.type, desired.name)) {
            routeReapplyCount++
            Log.w(TAG, "output route drift: actual=${actual.name} desired=${desired.name}; re-pinning (#$routeReapplyCount)")
            applyOutputRoute()
        }
    }

    /**
     * The preferred built-in mic: when the platform exposes several
     * TYPE_BUILTIN_MIC endpoints, the main (bottom, user-facing) one wins
     * (address heuristic — there is NO public vendor API that labels a
     * "best" mic; see TEST-REPORT-v2.1 for the honest limits).
     */
    private fun preferredBuiltinMic(am: android.media.AudioManager): android.media.AudioDeviceInfo? {
        val mics = am.getDevices(android.media.AudioManager.GET_DEVICES_INPUTS)
            .filter { it.type == android.media.AudioDeviceInfo.TYPE_BUILTIN_MIC }
        if (mics.isEmpty()) return null
        if (Build.VERSION.SDK_INT >= 28) {
            mics.firstOrNull { try { it.address.contains("bottom", true) } catch (_: Exception) { false } }
                ?.let { return it }
        }
        return mics.first()
    }

    /** Apply the input selection to the live recorder (no rebuild). */
    fun applyInputDevice() {
        val rec = recorder ?: return
        if (Build.VERSION.SDK_INT < 28) return
        val ctx = appContext ?: return
        try {
            val am = ctx.getSystemService(Context.AUDIO_SERVICE) as android.media.AudioManager
            val inputs = am.getDevices(android.media.AudioManager.GET_DEVICES_INPUTS)
            val dev: android.media.AudioDeviceInfo? = when {
                // auto + builtin both land on the phone's MAIN mic by
                // preference; the routed-device readout proves what's live.
                inputDeviceSel == "auto" || inputDeviceSel == "builtin" -> preferredBuiltinMic(am)
                else -> inputs.firstOrNull { deviceKey(it.type, friendlyName(it)) == inputDeviceSel }
            }
            rec.setPreferredDevice(dev)
        } catch (e: Exception) {
            Log.w(TAG, "applyInputDevice failed: ${e.message}")
        }
    }

    /** Actual capture device + mode (confirmed via the routed device). */
    fun actualInputText(): String {
        var name = str(R.string.device_phone_mic)
        val rec = recorder
        if (rec != null && Build.VERSION.SDK_INT >= 23) {
            try {
                rec.routedDevice?.let { name = friendlyName(it) }
            } catch (_: Exception) {}
        }
        if (rec == null) return name
        val mode = when {
            builtMicHd -> str(R.string.input_mode_hd)
            builtMicSource == MediaRecorder.AudioSource.VOICE_COMMUNICATION -> str(R.string.input_mode_comm)
            else -> str(R.string.input_mode_standard)
        }
        return "$name · $mode"
    }

    /** Banner 切换 action: select the newly appeared headset as output. */
    fun acceptHeadsetOffer() {
        val key = pendingHeadsetKey ?: return
        outputDeviceSel = key
        appContext?.let {
            AppSettings.prefs(it).edit().putString(AppSettings.KEY_OUTPUT_DEVICE, key).apply()
        }
        pendingHeadsetName = null
        pendingHeadsetKey = null
        applyOutputRoute()
    }

    fun dismissHeadsetOffer() {
        pendingHeadsetName = null
        pendingHeadsetKey = null
    }

    /** AudioDeviceCallback body: live enumeration + plug/unplug handling. */
    private fun onAudioDevicesChanged(added: Array<out android.media.AudioDeviceInfo>?, removed: Array<out android.media.AudioDeviceInfo>?) {
        val current = commDevices()
        val currentKeys = current.map { deviceKey(it.type, it.name) }.toSet()
        // Headset appeared -> offer switch (banner); in auto mode the
        // re-apply below already follows the system-style behaviour.
        added?.forEach { d ->
            val key = deviceKey(d.type, friendlyName(d))
            if (isHeadsetType(d.type) && key !in knownDeviceKeys && running) {
                pendingHeadsetName = friendlyName(d)
                pendingHeadsetKey = key
            }
        }
        // Selected output vanished -> graceful fallback + note (in applyOutputRoute).
        removed?.forEach { d ->
            if (outputDeviceSel == deviceKey(d.type, friendlyName(d))) {
                routeFallbackNote = str(R.string.route_fallback_headset_gone)
            }
        }
        knownDeviceKeys.clear()
        knownDeviceKeys.addAll(currentKeys)
        applyOutputRoute() // restore OUR pinned selection after any system route event
    }

    fun acceptReturnAsk() {
        val ask = pendingReturnAsk ?: return
        pendingReturnAsk = null
        val s = ensureSession(ask.ip)
        s.returnAskRaised = false
        s.returnAskDismissed = false
        s.autoPaused = false
        s.autoFailEpisodes = 0
        s.episodeStartMs = 0L
        s.autoInitiated = false
        s.wantConnect = true
        beginExplicitHello(s)
    }

    fun dismissReturnAsk() {
        val ask = pendingReturnAsk ?: return
        pendingReturnAsk = null
        sessions[ask.ip]?.let {
            it.returnAskRaised = false
            // hardening §5.1: the periodic probe re-runs every ~15 s; a
            // dismissed ask must stay dismissed, not re-post forever.
            it.returnAskDismissed = true
        }
    }

    /** Notification/UI 暂停: drop every session and suppress auto-connect. */
    fun pauseAll() {
        stopCameraRelay()
        userPaused = true
        for (s in sessions.values) {
            if (s.connected) s.addr?.let { sendTo(Protocol.TYPE_BYE, ByteArray(0), it) }
            s.wantConnect = false
            s.connected = false
            s.resetJitterBuffer()
        }
        statusText = str(R.string.state_paused)
    }

    /** Resume after pauseAll(): re-arm auto-connect for present paired PCs. */
    fun resumeAll() {
        userPaused = false
        val now = System.currentTimeMillis()
        for (d in registry.values) {
            if (!d.autoConnect) continue
            val ip = presenceIp[d.deviceId] ?: continue
            if (now - (presence[d.deviceId] ?: 0L) > 3000) continue
            val s = ensureSession(ip)
            s.autoInitiated = false // explicit user intent: connect directly
            s.wantConnect = true
            s.lastHelloMs = 0L
        }
    }

    val sampleRateHz: Int get() = Protocol.rateHz(currentRateCode)
    val connectedCount: Int get() = sessions.values.count { it.connected }
    val anyConnected: Boolean get() = connectedCount > 0
    /** Worst (max) RTT among connected sessions, for the hero badge. */
    val worstRttMs: Double
        get() = sessions.values.filter { it.connected }.map { it.rttMs }.filter { it >= 0 }.maxOrNull() ?: -1.0
    val worstLossPct: Double
        get() = sessions.values.filter { it.connected }.map { it.lossPct }.maxOrNull() ?: 0.0
    val worstJitterMs: Double
        get() = sessions.values.filter { it.connected }.map { it.jitterMs }.maxOrNull() ?: 0.0
    val displayBufferMs: Int
        get() = sessions.values.filter { it.connected }.map { it.jitterBufferMs }.maxOrNull() ?: 30

    // ---------------- internals ----------------

    private var appContext: Context? = null
    private var prefs: SharedPreferences? = null
    private var socket: DatagramSocket? = null
    @Volatile var phoneDeviceId: String = ""
    @Volatile var phoneName: String = Build.MODEL ?: "Android"

    val registry = ConcurrentHashMap<String, PairedDevice>()
    val sessions = ConcurrentHashMap<String, Session>() // keyed by IP
    private val presence = ConcurrentHashMap<String, Long>() // deviceId -> last beacon ms
    private val presenceIp = ConcurrentHashMap<String, String>() // deviceId -> ip
    /** Freshest known address per deviceId (v2.2 defect A): the ONLY
     *  source a session may be retargeted from after a roam — stored IPs
     *  are never trusted once a fresher sighting disagrees. */
    private val peerDirectory = PeerDirectory()

    // ---------------- cross-subnet sweep (v2.2.3, FB-6) ----------------
    // Broadcast/mDNS cannot cross the routers between Gray's routed
    // subnets (192.168.23/88/99.0/24). The sweep unicasts the SAME
    // DISCOVER packet to every host of the candidate /24s computed by
    // SubnetSweep.kt (local interfaces + paired last IPs + user extras +
    // the networks behind a VPN);
    // a PC answers exactly as it does to broadcast. Pure logic + bounds
    // live in SubnetSweep.kt / SweepPlan (JVM-tested, tools/TestSweep.kt).
    @Volatile var extraSubnetsRaw: String = ""
    private val sweepPlan = SweepPlan()
    @Volatile private var sweepSig = ""
    private var sweepFirst = 0
    private var sweepCycleDoneAtMs = 0L

    private var networkCallbacks = emptyList<ConnectivityManager.NetworkCallback>()
    @Volatile private var boundRoute: RecoveryPolicy.LanRoute? = null
    private var nextBindCheckMs = 0L
    private var sawLanLoss = false
    private val connectionLog = ConnectionTrace()
    private val flushPending = java.util.concurrent.atomic.AtomicBoolean(false)
    private val traceHandler by lazy { android.os.Handler(android.os.Looper.getMainLooper()) }
    private fun trace(event: String) {
        connectionLog.record(System.currentTimeMillis(), event)
        if (flushPending.compareAndSet(false, true)) traceHandler.postDelayed({
            flushPending.set(false)
            // apply persists asynchronously. No audio/receive-thread disk IO.
            appContext?.getSharedPreferences("connection_trace", Context.MODE_PRIVATE)
                ?.edit()?.putString("recent", connectionLog.snapshot())?.apply()
        }, 500L)
    }
    fun connectionReport(): String = "LisTalkCam Android v${UpdateChecker.APP_VERSION} · UDP ${Protocol.PORT} · running=$running\n" +
        "route=${boundRoute?.ipv4} pinned=${pinnedNetworkLabel.ifEmpty { "default" }}\n" +
        "out=$outputRouteText in=${actualInputText()} aec=$fxAecActive " +
        echoStatus.let { "echo active=${it.active} removed=${it.removedDb.toInt()} dB (filter ${it.filterDb.toInt()}) delay=${it.delayMs} ms guard=${it.guardDb.toInt()} dB" } +
        " loop=${loopGuard.detectionCount}/${loopGuard.cappedReleaseCount} pinFailed=$routePinFailed\n$playoutDiagText\n" +
        "$mdnsStatusText · $bleStatusText\n" + discoveryDiagText() + "\n" + connectionLog.snapshot()

    // ---------------- discovery hardening (locks / pinning / diag) ----------------
    // F4: without a MulticastLock most WiFi chipsets drop broadcast/
    // multicast frames before they reach our socket — the classic
    // "sweep works, automatic discovery doesn't" pattern. Both locks are
    // held for exactly the engine's lifetime (start -> stop).
    private var multicastLock: android.net.wifi.WifiManager.MulticastLock? = null
    private var wifiLocks = emptyList<android.net.wifi.WifiManager.WifiLock>()
    /** Per-channel discovery counters + verdict inputs (§5.4). */
    val diag = DiscoveryDiag.Counters()
    @Volatile private var engineStartedMs = 0L
    private var lastPairedProbeMs = 0L
    /** Transport label of the network the socket is pinned to ("WIFI",
     *  "ETHERNET", or "" when unpinned) — diagnostics only. */
    @Volatile var pinnedNetworkLabel: String = ""
        private set
    /** Latest discovery verdict, recomputed every adapt tick (§5.4). */
    @Volatile var currentVerdict: DiscoveryDiag.Verdict = DiscoveryDiag.Verdict.NONE
        private set

    /** One-line discovery health for the UI / a diagnostic export:
     *  per-channel sent/received counters, the socket's pinned network
     *  and the current verdict. Plain technical text by design (same
     *  register as playoutDiagText). */
    fun discoveryDiagText(): String {
        val s = diag.snapshot()
        fun ch(c: DiscoveryDiag.Channel) = "${s.sent(c)}/${s.received(c)}"
        // Localized via resources (board item #2; the verdict stays the
        // enum name — a technical token, same in both languages).
        return str(
            R.string.diag_line,
            ch(DiscoveryDiag.Channel.BROADCAST), ch(DiscoveryDiag.Channel.MDNS),
            ch(DiscoveryDiag.Channel.SWEEP), ch(DiscoveryDiag.Channel.BLE),
            ch(DiscoveryDiag.Channel.DIRECT),
            pinnedNetworkLabel.ifEmpty { str(R.string.diag_unbound) },
            currentVerdict.toString()
        )
    }

    private var recorder: AudioRecord? = null
    private var recorderRateHz = 0
    @Volatile private var recorderBuiltRate = -1
    private var track: AudioTrack? = null
    private var trackRateHz = 0
    @Volatile private var trackBuiltRate = -1
    private val fx = ArrayList<android.media.audiofx.AudioEffect>()
    private var goodWindows = 0
    @Volatile private var pendingRateCode = -1
    @Volatile private var pendingRateSinceMs = 0L
    private var lastRegistrySaveMs = 0L

    // ---------------- lifecycle ----------------

    /** Is there anything to do before the user has tapped start? With a PC to connect to by itself there is, unless
     * the user stopped the app the last time or wants no connection to be made for them. */
    fun startsByItself(context: Context): Boolean {
        if (running || AppSettings.reconnectMode(context) == RECONNECT_NEVER) return false
        val p = context.getSharedPreferences("airbridge_registry", Context.MODE_PRIVATE)
        if (p.getBoolean("stopped", false)) return false
        return try {
            val pcs = JSONArray(p.getString("devices", "[]"))
            (0 until pcs.length()).any { pcs.getJSONObject(it).optBoolean("autoConnect", true) }
        } catch (_: Exception) { false }
    }

    fun start(context: Context) {
        // Preserve the pre-33 in-app locale applied by the activity/service.
        appContext = AppLocale.wrap(context.applicationContext)
        if (statusText.isEmpty()) statusText = str(R.string.engine_status_not_started)
        if (playoutDiagText.isEmpty()) playoutDiagText = str(R.string.playout_diag_not_started)
        prefs = appContext!!.getSharedPreferences("airbridge_registry", Context.MODE_PRIVATE)
        loadIdentityAndRegistry()
        reloadSettings()
        if (running) return
        connectionLog.restore(appContext!!.getSharedPreferences("connection_trace", Context.MODE_PRIVATE)
            .getString("recent", "") ?: "")
        trace("ENGINE_START")
        val network = lanNetwork()
        try {
            openLanSocket(network, routeOf(network))
        } catch (e: Exception) {
            trace("BIND_FAILED port=${Protocol.PORT} error=${e.javaClass.simpleName}")
            Log.e(TAG, "bind failed", e)
            statusText = str(R.string.engine_status_bind_failed, Protocol.PORT, e.message.toString())
            return
        }
        running = true
        prefs?.edit()?.remove("stopped")?.apply()
        engineStartedMs = System.currentTimeMillis()
        acquireWifiLocks()
        statusText = str(R.string.status_searching_pc)
        // ONE persistent audio configuration for the whole session (defects
        // 1+2, research note §5.1): save old mode -> MODE_IN_COMMUNICATION
        // -> audio focus -> explicit output route -> THEN build streams.
        // Nothing in this block ever runs again until stop(): no mode
        // flips, no route renegotiation mid-session.
        try {
            val am = appContext!!.getSystemService(Context.AUDIO_SERVICE) as android.media.AudioManager
            savedAudioMode = am.mode
            @Suppress("DEPRECATION") savedSpeakerphone = am.isSpeakerphoneOn
            am.mode = android.media.AudioManager.MODE_IN_COMMUNICATION
            // minSdk is 26 (build script), so the AudioFocusRequest path is
            // the only one. The request carries the MEDIA attributes of the
            // playback track (volume-stream fix): for the session we are a
            // media player (AUDIOFOCUS_GAIN). The focus listener drives
            // ONLY the downlink side of FocusPolicy (board item #3); the
            // §3.6 call pause of the uplink is mode-polled, not
            // focus-driven. Delayed gain is accepted so the bounded
            // re-requests after a permanent loss can be queued by the
            // system instead of failing while another app holds focus.
            val attrs = AudioAttributes.Builder()
                .setUsage(AudioAttributes.USAGE_MEDIA)
                .setContentType(AudioAttributes.CONTENT_TYPE_MUSIC).build()
            val req = android.media.AudioFocusRequest.Builder(android.media.AudioManager.AUDIOFOCUS_GAIN)
                .setAudioAttributes(attrs)
                .setWillPauseWhenDucked(false)
                .setAcceptsDelayedFocusGain(true)
                .setOnAudioFocusChangeListener(focusChangeListener, android.os.Handler(android.os.Looper.getMainLooper()))
                .build()
            audioFocusRequest = req
            val res = try { am.requestAudioFocus(req) } catch (_: Exception) { android.media.AudioManager.AUDIOFOCUS_REQUEST_FAILED }
            applyFocusRequestResult(res, retry = false, nowMs = System.currentTimeMillis())
            applyOutputRoute()
            // OEMs may silently reset communication routing when audio
            // devices come and go: re-apply OUR pinned route (restore, not
            // renegotiate).
            val cb = object : android.media.AudioDeviceCallback() {
                override fun onAudioDevicesAdded(addedDevices: Array<out android.media.AudioDeviceInfo>?) { onAudioDevicesChanged(addedDevices, null) }
                override fun onAudioDevicesRemoved(removedDevices: Array<out android.media.AudioDeviceInfo>?) { onAudioDevicesChanged(null, removedDevices) }
            }
            deviceCallback = cb
            am.registerAudioDeviceCallback(cb, null)
            commDevices().forEach { knownDeviceKeys.add(deviceKey(it.type, it.name)) }
            if (Build.VERSION.SDK_INT >= 31) {
                val listener = android.media.AudioManager.OnCommunicationDeviceChangedListener { dev ->
                    Log.i(TAG, "audio now goes to ${dev?.let { friendlyName(it) }}")
                }
                commDeviceListener = listener
                am.addOnCommunicationDeviceChangedListener({ it.run() }, listener)
            }
        } catch (e: Exception) {
            Log.w(TAG, "audio mode setup failed: ${e.message}")
        }
        thread(name = "ab-recv") { recvLoop() }
        thread(name = "ab-capture") { captureLoop() }
        thread(name = "ab-playout") { playoutLoop() }
        thread(name = "ab-adapt") { adaptLoop() }
        thread(name = "ab-watch") { watchSends() }
        refreshTunnel()
        startDiscovery()
        registerNetworkCallback()
        // paired fast reconnect (v2.2.3 FB-6): aim at stored IPs right
        // away instead of waiting for a first broadcast sighting.
        tryDirectReconnectPaired(System.currentTimeMillis())
    }

    // ---------------- network-change resilience (v2.2 defect A) ----------------
    // Mesh WiFi roaming changes the phone's own IP (and sometimes the
    // PC's). A UDP socket created before the roam can keep sending via
    // the dead interface, and sessions keyed to stale IPs go nowhere.
    // On any local-address change: rebind the socket, restart mDNS,
    // re-resolve every session by deviceId against FRESH sightings, and
    // re-HELLO immediately — the stream resumes on the new network
    // without the user touching anything.

    private fun routeOf(network: Network?): RecoveryPolicy.LanRoute {
        val cm = appContext?.getSystemService(Context.CONNECTIVITY_SERVICE) as? ConnectivityManager
        val ips = try {
            network?.let { cm?.getLinkProperties(it) }?.linkAddresses.orEmpty()
                .map { it.address }.filterIsInstance<java.net.Inet4Address>()
                .filterNot { it.isLoopbackAddress }.mapNotNull { it.hostAddress }.toSet()
        } catch (_: Exception) { emptySet() }
        return RecoveryPolicy.LanRoute(network?.networkHandle, ips)
    }

    private fun registerNetworkCallback() {
        val ctx = appContext ?: return
        val cm = ctx.getSystemService(Context.CONNECTIVITY_SERVICE) as? ConnectivityManager ?: return
        val lan = NetworkRequest.Builder()
            .addTransportType(NetworkCapabilities.TRANSPORT_WIFI)
            .addTransportType(NetworkCapabilities.TRANSPORT_ETHERNET)
        val vpn = NetworkRequest.Builder()
            .addTransportType(NetworkCapabilities.TRANSPORT_VPN)
            .removeCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN) // asked for unless taken out
        networkCallbacks = listOf(lan, vpn).mapNotNull { wanted ->
            val cb = object : ConnectivityManager.NetworkCallback() {
                override fun onAvailable(network: Network) = maybeNetworkChanged()
                override fun onLost(network: Network) = maybeNetworkChanged()
                override fun onLinkPropertiesChanged(network: Network, lp: LinkProperties) = maybeNetworkChanged()
                override fun onCapabilitiesChanged(network: Network, caps: NetworkCapabilities) = maybeNetworkChanged()
            }
            try { cm.registerNetworkCallback(wanted.build(), cb); cb } catch (e: Exception) {
                Log.w(TAG, "network callback register failed: ${e.message}")
                null
            }
        }
    }

    private fun unregisterNetworkCallback() {
        val cm = appContext?.getSystemService(Context.CONNECTIVITY_SERVICE) as? ConnectivityManager
        for (cb in networkCallbacks) try { cm?.unregisterNetworkCallback(cb) } catch (_: Exception) {}
        networkCallbacks = emptyList()
    }

    @Synchronized private fun maybeNetworkChanged() {
        if (!running) return
        refreshTunnel()
        val network = lanNetwork()
        val route = routeOf(network)
        if (RecoveryPolicy.waitForLan(boundRoute, route)) {
            // Do not move a previously pinned LAN session to the default
            // cellular/VPN route while Wi-Fi is temporarily unavailable.
            if (!sawLanLoss) trace("LAN_LOST waiting for a local network")
            sawLanLoss = true
            return
        }
        if (!RecoveryPolicy.needsRebind(boundRoute, route, sawLanLoss)) return
        val now = android.os.SystemClock.elapsedRealtime()
        if (now < nextBindCheckMs) return
        try {
            openLanSocket(network, route)
            nextBindCheckMs = 0L
        } catch (e: Exception) {
            nextBindCheckMs = now + 3_000L
            trace("REBIND_FAILED port=${Protocol.PORT} error=${e.javaClass.simpleName}")
            return // keep the old route marked; the periodic check will retry
        }
        onNetworkChanged()
    }

    private fun openLanSocket(network: Network?, route: RecoveryPolicy.LanRoute) {
        val candidate = DatagramSocket(null)
        val routeLabel: String
        try {
            candidate.reuseAddress = true
            routeLabel = pinSocketToLan(candidate, network)
            if (network != null && routeLabel.isEmpty() && socket != null)
                throw java.net.SocketException("replacement LAN pin failed")
            candidate.bind(java.net.InetSocketAddress(Protocol.PORT))
            candidate.broadcast = true
            candidate.soTimeout = 500
        } catch (e: Exception) {
            candidate.close()
            throw e
        }
        val old = socket
        socket = candidate
        pinnedNetworkLabel = routeLabel
        // A failed initial pin preserves the original default-route fallback;
        // never label it a LAN binding. Retry when a usable LAN appears.
        boundRoute = if (routeLabel.isEmpty()) RecoveryPolicy.LanRoute(null, emptySet()) else route
        sawLanLoss = false
        try { old?.close() } catch (_: Exception) {}
        trace("BOUND local=${route.ipv4}:${Protocol.PORT} route=${pinnedNetworkLabel.ifEmpty { "default" }}")
    }

    private val sends = SendWatch { android.os.SystemClock.elapsedRealtime() }

    private fun watchSends() {
        while (running) {
            try { Thread.sleep(500) } catch (_: InterruptedException) { break }
            val closed = sends.closeStuck()
            // Opening needs a lock, and a thread that is waiting to send may hold it. This one must never wait.
            if (closed.isNotEmpty()) thread(name = "ab-reopen") { reopen(closed) }
        }
    }

    /** The sessions stay as they are. If the PC is gone, too, its silence ends them as always. */
    @Synchronized private fun reopen(closed: Set<DatagramSocket>) {
        if (!running) return
        if (tunnel?.socket in closed) { tunnel = null; answeredVia.clear(); refreshTunnel() }
        if (socket !in closed) return
        trace("SEND_STUCK the network took nothing for ${SendWatch.STUCK_MS / 1000} s")
        sawLanLoss = true // should it not work out here, the regular check goes on trying
        val network = lanNetwork()
        val route = routeOf(network)
        if (RecoveryPolicy.waitForLan(boundRoute, route)) return
        try { openLanSocket(network, route) } catch (e: Exception) {
            trace("REBIND_FAILED port=${Protocol.PORT} error=${e.javaClass.simpleName}")
        }
    }

    // ---------------- the way through a VPN, a mesh or a tunnel ----------------
    // The main socket stays on the Wi-Fi, so a VPN cannot swallow the home network. A PC at the
    // other end of the VPN is reached through a second socket that belongs to the VPN. It is bound
    // to this phone's address in there: that is what sorts the answers.

    private class Tunnel(val network: Network, val ip: String, val socket: DatagramSocket,
                         val lan: List<RoutePick.Prefix>, val routes: List<RoutePick.Prefix>, dns: List<Int>) {
        val hosts = TunnelNets.hosts(routes)
        val routers = TunnelNets.routers(routes)
        /** What there is behind it, as far as its routes tell and the routers have answered. */
        @Volatile var nets = TunnelNets.subnets(routes, dns)
        @Volatile var found = emptyList<Int>()
        var rounds = 0
        var askedMs = 0L
    }
    @Volatile private var tunnel: Tunnel? = null
    private class Heard(val tunnelled: Boolean, val ms: Long)
    /** Address -> which way it last answered. */
    private val answeredVia = ConcurrentHashMap<String, Heard>()
    private var tunnelTrouble = ""

    private fun prefixesOf(lp: LinkProperties?): List<RoutePick.Prefix> {
        val out = LinkedHashSet<RoutePick.Prefix>()
        fun add(a: InetAddress?, bits: Int) {
            if (a is java.net.Inet4Address) SubnetSweep.parseIpv4(a.hostAddress ?: "")?.let { out.add(RoutePick.Prefix(it, bits)) }
        }
        lp?.linkAddresses?.forEach { add(it.address, it.prefixLength) }
        lp?.routes?.forEach {
            if (Build.VERSION.SDK_INT < 33 || it.type == android.net.RouteInfo.RTN_UNICAST) add(it.destination.address, it.destination.prefixLength)
        }
        return out.toList()
    }

    @Synchronized private fun refreshTunnel() {
        if (!running) return
        val cm = appContext?.getSystemService(Context.CONNECTIVITY_SERVICE) as? ConnectivityManager ?: return
        var network: Network? = null; var ip = ""; var routes = emptyList<RoutePick.Prefix>(); var lan = emptyList<RoutePick.Prefix>()
        var dns = emptyList<Int>()
        try {
            for (n in cm.allNetworks) {
                if (cm.getNetworkCapabilities(n)?.hasTransport(NetworkCapabilities.TRANSPORT_VPN) != true) continue
                val lp = cm.getLinkProperties(n) ?: continue
                ip = lp.linkAddresses.map { it.address }.filterIsInstance<java.net.Inet4Address>()
                    .firstOrNull { !it.isLoopbackAddress }?.hostAddress ?: continue
                network = n; routes = prefixesOf(lp)
                dns = lp.dnsServers.mapNotNull { d -> d.hostAddress?.let(SubnetSweep::parseIpv4) }
                break
            }
            lan = lanNetwork()?.let { prefixesOf(cm.getLinkProperties(it)) } ?: emptyList()
        } catch (_: Exception) {}
        val old = tunnel
        if (old != null && network == old.network && ip == old.ip && routes == old.routes && lan == old.lan) return
        if (old != null) {
            tunnel = null; answeredVia.clear()
            try { old.socket.close() } catch (_: Exception) {}
            if (network == null) trace("TUNNEL_DOWN")
        }
        val way = network ?: run { tunnelTrouble = ""; return }
        val sock = DatagramSocket(null)
        try {
            sock.reuseAddress = true
            way.bindSocket(sock)
            sock.bind(java.net.InetSocketAddress(InetAddress.getByName(ip), Protocol.PORT))
            sock.soTimeout = 500
        } catch (e: Exception) {
            sock.close()
            // The VPN may leave this app out; that is no reason to write a line every few seconds.
            val trouble = "$ip ${e.javaClass.simpleName}"
            if (trouble != tunnelTrouble) { tunnelTrouble = trouble; trace("TUNNEL_FAILED local=$trouble") }
            return
        }
        tunnelTrouble = ""
        val opened = Tunnel(way, ip, sock, lan, routes, dns)
        tunnel = opened
        trace("TUNNEL_UP local=$ip routes=${routes.size} behind=${opened.nets.joinToString { SubnetSweep.formatIpv4(it) }}")
        thread(name = "ab-recv-vpn") { receiveFrom(true) { opened.socket.takeIf { tunnel === opened } } }
        lastAddressProbeMs = 0L
    }

    /** Its routes do not say which networks are behind the tunnel: see whose routers answer. */
    private fun searchBehind(t: Tunnel, nowMs: Long) {
        // A VPN that has only just come up may not pass anything yet, so one round is not enough.
        val pause = if (t.rounds < 3) 5_000L else if (t.found.isEmpty()) 60_000L else return
        if (t.routers.isEmpty() || nowMs - t.askedMs < pause) return
        t.askedMs = nowMs; t.rounds++
        thread(name = "ab-routers") {
            ping(t.network, t.routers) { answered ->
                val found = TunnelNets.found(answered) - t.nets.toSet()
                if (found.isEmpty()) return@ping
                t.found += found; t.nets += found
                trace("TUNNEL_NETS ${found.joinToString { SubnetSweep.formatIpv4(it) }}")
            }
        }
    }

    /** Pings all of these within a few seconds, and tells every now and then who has answered so far. */
    private fun ping(network: Network, targets: List<Int>, tell: (Set<Int>) -> Unit) {
        val answered = HashSet<Int>()
        val fd = try { Os.socket(OsConstants.AF_INET, OsConstants.SOCK_DGRAM, OsConstants.IPPROTO_ICMP) } catch (_: ErrnoException) { return }
        try {
            network.bindSocket(fd)
            val echo = ByteArray(16).also { it[0] = 8 } // the system fills in the rest
            val answer = ByteArray(64); val from = java.net.InetSocketAddress(0)
            val ready = arrayOf(StructPollfd().also { it.fd = fd; it.events = OsConstants.POLLIN.toShort() })
            fun collect(ms: Int) {
                while (running && Os.poll(ready, ms) > 0) {
                    Os.recvfrom(fd, answer, 0, answer.size, 0, from)
                    if (answer[0].toInt() == 0) from.address?.hostAddress?.let(SubnetSweep::parseIpv4)?.let { answered.add(it) }
                }
            }
            for ((i, ip) in targets.withIndex()) {
                try { Os.sendto(fd, echo, 0, echo.size, 0, InetAddress.getByName(SubnetSweep.formatIpv4(ip)), 0) } catch (_: ErrnoException) {}
                if (i % 256 == 255 || i == targets.lastIndex) { collect(400); tell(answered) } else if (i % 8 == 7) collect(20)
            }
        } catch (e: Exception) {
            trace("PING_FAILED error=${e.javaClass.simpleName}")
        } finally { try { Os.close(fd) } catch (_: ErrnoException) {} }
    }

    /** One datagram on its way, over the Wi-Fi or through the tunnel, whichever leads there. */
    private fun transmit(bytes: ByteArray, addr: InetAddress) {
        val packet = DatagramPacket(bytes, bytes.size, addr, Protocol.PORT)
        val main = socket; val t = tunnel
        if (t == null) { sends.send(main ?: throw java.net.SocketException("closed"), packet); return }
        val host = addr.hostAddress ?: ""
        val way = when (answeredVia[host]?.tunnelled) {
            true -> RoutePick.Way.TUNNEL
            false -> RoutePick.Way.LAN
            null -> SubnetSweep.parseIpv4(host)?.let { RoutePick.pick(it, t.lan, t.routes) } ?: RoutePick.Way.LAN
        }
        var sent = false; var error: Exception? = null
        if (way != RoutePick.Way.LAN) try { sends.send(t.socket, packet); sent = true } catch (e: Exception) { error = e }
        if (way != RoutePick.Way.TUNNEL && main != null) try { sends.send(main, packet); sent = true } catch (e: Exception) { error = e }
        if (!sent) throw error ?: java.net.SocketException("closed")
    }

    /** The addresses a PC lists for itself. */
    private fun addressesIn(o: JSONObject): List<String> {
        val a = o.optJSONArray("ips") ?: return emptyList()
        return (0 until minOf(a.length(), 8)).map { a.optString(it) }.filter { SubnetSweep.parseIpv4(it) != null }.distinct()
    }

    @Volatile private var lastAddressProbeMs = 0L
    private class Scanned(val ips: List<String>, val untilMs: Long)
    private val scannedCodes = ConcurrentHashMap<String, Scanned>()

    /** A PC that is not heard is asked at every address it is known to have; the one that answers is used.
     * One that has only just gone quiet is asked where it was, see [RecoveryPolicy.askAgain]. */
    private fun probeKnownAddresses(nowMs: Long) {
        val targets = LinkedHashSet<String>()
        fun connected(id: String) = sessions.values.any { it.deviceId == id && it.connected }
        if (sweepActive(nowMs)) for ((id, heardMs) in presence)
            if (RecoveryPolicy.askAgain(nowMs, heardMs) && !connected(id)) presenceIp[id]?.let { targets.add(it) }
        if (nowMs - lastAddressProbeMs >= 3000) {
            lastAddressProbeMs = nowMs
            fun quiet(id: String) = !peerDirectory.isFresh(id, nowMs) && !connected(id)
            for (d in registry.values) if (quiet(d.deviceId)) targets.addAll(d.ips)
            for ((id, code) in scannedCodes) if (nowMs > code.untilMs) scannedCodes.remove(id) else if (quiet(id)) targets.addAll(code.ips)
        }
        if (targets.isEmpty()) return
        val bytes = discoverPacket()
        for (ip in targets) try {
            transmit(bytes, InetAddress.getByName(ip)); diag.inc(DiscoveryDiag.Channel.DIRECT, DiscoveryDiag.Dir.SENT)
        } catch (_: Exception) {}
    }

    // ---------------- WiFi locks + LAN socket pinning (F4 / F3) ----------------

    private fun acquireWifiLocks() {
        val ctx = appContext ?: return
        try {
            val wm = ctx.getSystemService(Context.WIFI_SERVICE) as? android.net.wifi.WifiManager ?: return
            if (multicastLock == null) {
                val lock = wm.createMulticastLock("listalkcam-discovery")
                lock.setReferenceCounted(false)
                lock.acquire()
                multicastLock = lock
            }
            // The low-latency one only counts while the app is in front with the screen on.
            @Suppress("DEPRECATION")
            val modes = listOf(android.net.wifi.WifiManager.WIFI_MODE_FULL_HIGH_PERF) +
                if (Build.VERSION.SDK_INT >= 29) listOf(android.net.wifi.WifiManager.WIFI_MODE_FULL_LOW_LATENCY) else emptyList()
            if (wifiLocks.isEmpty()) wifiLocks = modes.map { mode ->
                wm.createWifiLock(mode, "listalkcam-engine").apply { setReferenceCounted(false); acquire() }
            }
        } catch (e: Exception) {
            Log.w(TAG, "wifi locks failed: ${e.message}")
        }
    }

    private fun releaseWifiLocks() {
        try { if (multicastLock?.isHeld == true) multicastLock?.release() } catch (_: Exception) {}
        multicastLock = null
        for (lock in wifiLocks) try { if (lock.isHeld) lock.release() } catch (_: Exception) {}
        wifiLocks = emptyList()
        pinnedNetworkLabel = ""
    }

    /** The LAN network to pin discovery/session traffic to: WiFi or
     *  Ethernet, never a VPN (a VPN's own Network object also carries
     *  the underlying transports in its capabilities on some builds, so
     *  TRANSPORT_VPN is excluded explicitly). Null = no LAN available. */
    private fun lanNetwork(): Network? {
        val ctx = appContext ?: return null
        val cm = ctx.getSystemService(Context.CONNECTIVITY_SERVICE) as? ConnectivityManager ?: return null
        var ethernet: Network? = null
        try {
            for (n in cm.allNetworks) {
                val caps = cm.getNetworkCapabilities(n) ?: continue
                if (caps.hasTransport(NetworkCapabilities.TRANSPORT_VPN)) continue
                if (caps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI)) return n
                if (caps.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET)) ethernet = n
            }
        } catch (_: Exception) {}
        return ethernet
    }

    /** Is the process DEFAULT network the home LAN? false only when we
     *  positively know it is not (VPN-only or cellular-only default) —
     *  that is the F3 hijack the WRONG_NETWORK verdict reports. */
    private fun defaultNetworkIsLan(): Boolean? {
        if (tunnel != null || lanNetwork() != null) return true
        val ctx = appContext ?: return null
        val cm = ctx.getSystemService(Context.CONNECTIVITY_SERVICE) as? ConnectivityManager ?: return null
        return try {
            val active = cm.activeNetwork ?: return null
            val caps = cm.getNetworkCapabilities(active) ?: return null
            when {
                caps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) ||
                    caps.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET) -> true
                caps.hasTransport(NetworkCapabilities.TRANSPORT_VPN) ||
                    caps.hasTransport(NetworkCapabilities.TRANSPORT_CELLULAR) -> false
                else -> null
            }
        } catch (_: Exception) { null }
    }

    /** Pin the engine socket to the LAN network (§5.6) so broadcasts,
     *  sweep probes and HELLOs cannot egress into a VPN tunnel or the
     *  cellular default route while the phone shows "WiFi connected". */
    private fun pinSocketToLan(sock: DatagramSocket, n: Network?): String {
        if (n == null) return ""
        return try {
            n.bindSocket(sock)
            val ctx = appContext
            val cm = ctx?.getSystemService(Context.CONNECTIVITY_SERVICE) as? ConnectivityManager
            val caps = cm?.getNetworkCapabilities(n)
            when {
                caps?.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) == true -> "WIFI"
                caps?.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET) == true -> "ETHERNET"
                else -> "LAN"
            }
        } catch (e: Exception) {
            trace("PIN_FAILED error=${e.javaClass.simpleName}")
            Log.w(TAG, "socket pin to LAN failed: ${e.message}")
            ""
        }
    }

    /** Move a session to a fresh address for the SAME deviceId, carrying
     *  its connect intent and pairing state; the old address is abandoned. */
    private fun retargetSession(old: Session, newIp: String) {
        if (newIp == old.ip) return
        if (cameraOwner === old) { stopCameraRelay(); cameraNote = R.string.camera_note_lost }
        val ns = ensureSession(newIp)
        if (old.deviceId != null) ns.deviceId = old.deviceId
        ns.name = old.name
        if (old.os.isNotEmpty()) ns.os = old.os
        ns.wantConnect = old.wantConnect
        ns.autoInitiated = old.autoInitiated
        ns.manualUntilMs = old.manualUntilMs
        ns.askedMs = old.askedMs; ns.heldOff = old.heldOff
        if (ns.manualUntilMs > System.currentTimeMillis()) ns.autoPaused = false
        ns.pendingPairCode = old.pendingPairCode
        ns.pendingPairToken = old.pendingPairToken
        ns.qrToken = old.qrToken
        ns.helloAttempts = old.helloAttempts
        ns.firstHelloAttemptMs = old.firstHelloAttemptMs
        ns.wasPresent = true
        ns.lastBeaconMs = System.currentTimeMillis()
        ns.lastHelloMs = 0L // re-HELLO immediately at the new address
        old.wantConnect = false
        old.connected = false
        old.reResolving = false
        old.resetJitterBuffer()
        Log.i(TAG, "session retargeted ${old.ip} -> $newIp (deviceId=${ns.deviceId})")
    }

    private fun onNetworkChanged() {
        if (!running) return
        stopCameraRelay()
        sessions.values.forEach { it.cameraRequestId="" }
        val now = System.currentTimeMillis()
        Log.i(TAG, "network changed, active route $boundRoute — re-resolving")
        statusText = str(R.string.engine_status_network_changed)
        // mDNS browsing is scoped to the old network: restart it.
        try { mdnsDiscovery?.stop() } catch (_: Exception) {}
        try { mdnsDiscovery?.start() } catch (_: Exception) {}
        // Re-resolve every session by deviceId against fresh sightings —
        // never trust the address a session was born with after a roam.
        for (s in sessions.values.toList()) {
            val id = s.deviceId ?: continue
            val target = RecoveryPolicy.retargetIp(peerDirectory.freshIp(id, now), s.ip)
            if (target != null) retargetSession(s, target)
        }
        for (s in sessions.values) {
            if (s.wantConnect) s.lastHelloMs = 0L
            if (s.connected) { s.reResolving = true; s.resolvingSinceMs = now }
        }
        sendDiscoverBroadcast()
        // new network (v2.2.3 FB-6): sweep candidates rebuild on the
        // next adapt tick via the changed local-IP set; also re-aim
        // direct reconnect attempts at stored paired IPs immediately.
        sweepSig = ""
        tryDirectReconnectPaired(now)
    }

    // ---------------- nearby discovery (v2.1: LAN + mDNS + BLE merged) ----------------

    private var bleDiscovery: BleDiscovery? = null
    private var mdnsDiscovery: MdnsDiscovery? = null

    val bleStatusText: String get() = bleDiscovery?.statusText ?: str(R.string.ble_status_not_started)
    val mdnsStatusText: String get() = mdnsDiscovery?.statusText ?: str(R.string.mdns_status_not_started)

    private fun startDiscovery() {
        val ctx = appContext ?: return
        if (bleDiscovery == null) {
            bleDiscovery = BleDiscovery(ctx) { hint, addr, rssi -> onBleSighting(hint, addr, rssi) }
        }
        try { bleDiscovery?.start() } catch (e: Exception) { Log.w(TAG, "BLE start failed: ${e.message}") }
        if (mdnsDiscovery == null) {
            mdnsDiscovery = MdnsDiscovery(ctx) { name, ip -> onMdnsSighting(name, ip) }
        }
        try { mdnsDiscovery?.start() } catch (e: Exception) { Log.w(TAG, "mDNS start failed: ${e.message}") }
    }

    /** Called after the user grants the nearby-devices permission. */
    fun restartDiscovery() {
        try { bleDiscovery?.stop() } catch (_: Exception) {}
        try { bleDiscovery?.start() } catch (_: Exception) {}
    }

    /**
     * Pull-to-refresh (wave 3, plan A.1.4): restart the discovery layer
     * and start a fresh cross-subnet sweep cycle + paired probe right
     * away instead of waiting for their schedules. HARD CONSTRAINT from
     * the plan: this must never touch a live session — and it doesn't:
     * the BLE restart only cycles the scanner, the sweep plan only
     * re-queues DISCOVER probes (consent still decides connections
     * inside onDeviceReappeared), and the socket/sessions are untouched.
     */
    fun refreshDiscovery() {
        restartDiscovery()
        sweepPlan.beginCycle()
        sweepFirst = sweepPlan.cycleNumber
        sweepCycleDoneAtMs = 0L
        lastPairedProbeMs = 0L
    }

    /** Start the BLE scan if permission is now held but the scan never started
     *  (engine start usually precedes the permission grant). */
    fun ensureBleScan() {
        val ble = bleDiscovery ?: return
        if (ble.hasPermission() && !ble.scanning) restartDiscovery()
    }

    private fun stopDiscovery() {
        try { bleDiscovery?.stop() } catch (_: Exception) {}
        try { mdnsDiscovery?.stop() } catch (_: Exception) {}
    }

    /** One row of the AirDrop-style nearby sheet: transports merged by device. */
    data class NearbyDevice(
        val key: String,
        var deviceId: String?,
        var ip: String?,
        var name: String,
        var os: String,
        val sources: MutableSet<String>,
        var rssi: Int?,
        var bleAddress: String?,
        var lastSeenMs: Long
    )

    private val nearby = ConcurrentHashMap<String, NearbyDevice>()

    private fun nearbyByDeviceId(id: String): NearbyDevice? = nearby.values.firstOrNull { it.deviceId == id }
    private fun nearbyByIp(ip: String): NearbyDevice? = nearby.values.firstOrNull { it.ip == ip }

    private fun upsertNearby(deviceId: String?, ip: String?, name: String, os: String, source: String, rssi: Int?, bleAddress: String?) {
        val now = System.currentTimeMillis()
        var entry: NearbyDevice? = when {
            deviceId != null -> nearbyByDeviceId(deviceId) ?: nearby[deviceId]
            else -> null
        }
        if (entry == null && ip != null) entry = nearbyByIp(ip)
        if (entry == null && bleAddress != null) entry = nearby["ble:$bleAddress"]
        if (entry == null) {
            val key = deviceId ?: ip?.let { "ip:$it" } ?: "ble:$bleAddress"
            entry = NearbyDevice(key, deviceId, ip, name, os, mutableSetOf(), rssi, bleAddress, now)
            nearby[key] = entry
        }
        // merge: a later sighting may upgrade the key from ip/ble to deviceId
        if (deviceId != null && entry.deviceId == null) {
            entry.deviceId = deviceId
            val upgraded = NearbyDevice(deviceId, deviceId, entry.ip, entry.name, entry.os, entry.sources, entry.rssi, entry.bleAddress, entry.lastSeenMs)
            nearby.remove(entry.key)
            nearby[deviceId] = upgraded
            entry = upgraded
        }
        if (ip != null) entry.ip = ip
        if (name.isNotEmpty()) entry.name = name
        if (os.isNotEmpty()) entry.os = os
        entry.sources.add(source)
        if (rssi != null) entry.rssi = rssi
        if (bleAddress != null) entry.bleAddress = bleAddress
        entry.lastSeenMs = now
    }

    fun onBleSighting(deviceIdHint: String?, address: String, rssi: Int) {
        diag.inc(DiscoveryDiag.Channel.BLE, DiscoveryDiag.Dir.RECEIVED)
        upsertNearby(deviceIdHint, null, "", "", "BLE", rssi, address)
    }

    fun onMdnsSighting(name: String, ip: String) {
        diag.inc(DiscoveryDiag.Channel.MDNS, DiscoveryDiag.Dir.RECEIVED)
        upsertNearby(null, ip, name, "", "MDNS", null, null)
    }

    /** Fresh (<7 s, aligned with PeerDirectory.FRESH_MS) nearby devices
     *  for the pairing sheet: paired pinned first, then strongest BLE
     *  RSSI, then most recent. */
    fun nearbyDevices(): List<NearbyDevice> {
        val now = System.currentTimeMillis()
        return nearby.values
            .filter { now - it.lastSeenMs < PeerDirectory.FRESH_MS }
            .sortedWith(
                compareByDescending<NearbyDevice> { it.deviceId != null && registry.containsKey(it.deviceId) }
                    .thenByDescending { it.rssi ?: Int.MIN_VALUE }
                    .thenByDescending { it.lastSeenMs }
            )
    }

    /** [byUser]: and it stays off when the app is opened again. */
    fun stop(byUser: Boolean = false) {
        if (byUser) prefs?.edit()?.putBoolean("stopped", true)?.apply()
        if (!running) return
        stopCameraRelay()
        for (s in sessions.values) {
            s.addr?.let { sendTo(Protocol.TYPE_BYE, ByteArray(0), it) }
        }
        running = false
        unregisterNetworkCallback()
        releaseWifiLocks()
        stopDiscovery()
        nearby.clear()
        pendingReturnAsk = null
        sessions.clear()
        statusText = str(R.string.engine_status_stopped)
        try { socket?.close() } catch (_: Exception) {}
        socket = null
        tunnel?.let { try { it.socket.close() } catch (_: Exception) {} }
        tunnel = null; answeredVia.clear(); scannedCodes.clear()
        releaseDevices()
        playoutWatchdog.reset()
        micChain.reset()
        micLevelling.reset()
        try {
            val am = appContext?.getSystemService(Context.AUDIO_SERVICE) as? android.media.AudioManager
            if (am != null) {
                deviceCallback?.let { try { am.unregisterAudioDeviceCallback(it) } catch (_: Exception) {} }
                deviceCallback = null
                commDeviceListener?.let { try { am.removeOnCommunicationDeviceChangedListener(it) } catch (_: Exception) {} }
                commDeviceListener = null
                pendingHeadsetName = null; pendingHeadsetKey = null
                if (Build.VERSION.SDK_INT >= 31) try { am.clearCommunicationDevice() } catch (_: Exception) {}
                audioFocusRequest?.let { try { am.abandonAudioFocusRequest(it) } catch (_: Exception) {} }
                audioFocusRequest = null
                if (savedAudioMode >= 0) {
                    am.mode = savedAudioMode
                    @Suppress("DEPRECATION") am.isSpeakerphoneOn = savedSpeakerphone
                }
            }
        } catch (_: Exception) {}
        focusPolicy.reset()
        captureWatchdog.reset()
        captureSilenced = false
        loopGuard.reset()
        saveRegistry()
    }

    // ---------------- registry persistence ----------------

    private fun loadIdentityAndRegistry() {
        val p = prefs ?: return
        var id = p.getString("phone_device_id", null)
        if (id == null) {
            id = UUID.randomUUID().toString().replace("-", "").substring(0, 12)
            p.edit().putString("phone_device_id", id).apply()
        }
        phoneDeviceId = id
        try {
            val arr = JSONArray(p.getString("devices", "[]"))
            for (i in 0 until arr.length()) {
                val o = arr.getJSONObject(i)
                val d = PairedDevice(
                    deviceId = o.getString("deviceId"),
                    name = o.optString("name"),
                    os = o.optString("os"),
                    lastIp = o.optString("lastIp"),
                    // Up to 3.1 all phones shared one secret, sent in the clear while pairing: worthless now.
                    token = if (o.optInt("keyVersion") >= 2) o.optString("token") else "",
                    autoConnect = o.optBoolean("autoConnect", true),
                    micSend = o.optBoolean("micSend", true),
                    speakerRecv = o.optBoolean("speakerRecv", true),
                    speakerVolume = o.optDouble("speakerVolume", 0.7).toFloat(),
                    muted = o.optBoolean("muted", false),
                    alias = o.optString("alias"),
                    lastSeenMs = o.optLong("lastSeenMs", 0L),
                    pinned = o.optBoolean("pinned", false),
                    ips = addressesIn(o)
                )
                registry[d.deviceId] = d
            }
        } catch (e: Exception) {
            Log.w(TAG, "registry load failed: ${e.message}")
        }
    }

    @Synchronized
    fun saveRegistry() {
        val p = prefs ?: return
        val arr = JSONArray()
        for (d in registry.values) {
            arr.put(JSONObject()
                .put("deviceId", d.deviceId).put("name", d.name).put("os", d.os)
                .put("lastIp", d.lastIp).put("token", d.token).put("keyVersion", 2)
                .put("autoConnect", d.autoConnect).put("micSend", d.micSend)
                .put("speakerRecv", d.speakerRecv).put("speakerVolume", d.speakerVolume.toDouble())
                .put("muted", d.muted).put("alias", d.alias)
                .put("lastSeenMs", d.lastSeenMs).put("pinned", d.pinned).put("ips", JSONArray(d.ips)))
        }
        p.edit().putString("devices", arr.toString()).apply()
        lastRegistrySaveMs = System.currentTimeMillis()
    }

    /** For the eye, in the pairing details. Never sent. */
    private fun fingerprint(key: String): String =
        MessageDigest.getInstance("SHA-256").digest("id:$key".toByteArray(Charsets.UTF_8)).take(8).joinToString("") { "%02x".format(it) }

    // ---------------- device view / UI actions ----------------

    /** On cable and Wi-Fi at once a PC is heard from two addresses. This is the one in use, or else
     * the one it keeps being heard from. */
    private fun sessionFor(deviceId: String): Session? =
        sessionOf(deviceId)?.takeIf { it.connected || it.wantConnect } ?: presenceIp[deviceId]?.let { sessions[it] }

    fun deviceViews(): List<DeviceView> {
        val now = System.currentTimeMillis()
        val out = ArrayList<DeviceView>()
        val seenIps = HashSet<String>()
        // paired devices first (from registry), enriched with live session/presence
        for (d in registry.values) {
            val sess = sessionFor(d.deviceId) ?: sessions[d.lastIp]
            val ip = sess?.ip ?: d.lastIp
            val online = (presence[d.deviceId]?.let { now - it < PeerDirectory.FRESH_MS } == true) || (sess?.connected == true)
            out.add(DeviceView(
                deviceId = d.deviceId, ip = ip, name = d.displayName, os = d.os,
                paired = true, online = online, connected = sess?.connected == true,
                rttMs = sess?.rttMs ?: -1.0, lossPct = sess?.lossPct ?: 0.0,
                autoConnect = d.autoConnect, micSend = d.micSend,
                speakerRecv = d.speakerRecv, speakerVolume = d.speakerVolume,
                muted = d.muted, lastSeenMs = maxOf(d.lastSeenMs, sess?.lastConnectedMs ?: 0L),
                autoPaused = sess?.autoPaused == true,
                connectedSinceMs = sess?.connectedSinceMs ?: 0L,
                justAutoConnected = sess?.justAutoConnectedMs?.let { now - it < 60000 } == true,
                pcAppVersion = sess?.pcAppVersion ?: "",
                versionMismatch = sess?.versionMismatch == true,
                connecting = sess?.let { isConnecting(it, now) } == true,
                asking = sess?.asking == true,
                pinned = d.pinned,
                pcMic = sess?.pcMic ?: "", pcSpeaker = sess?.pcSpeaker ?: ""
            ))
            seenIps.add(ip)
        }
        // unpaired live sessions / discoveries
        for (s in sessions.values.sortedBy { it.name }) {
            if (s.ip in seenIps) continue
            val id = s.deviceId
            if (id != null && (registry.containsKey(id) || sessionFor(id) !== s)) continue
            val online = now - s.lastBeaconMs < PeerDirectory.FRESH_MS || s.connected
            if (!online && !s.wantConnect) continue
            out.add(DeviceView(
                deviceId = s.deviceId, ip = s.ip, name = s.name, os = s.os,
                paired = false, online = online, connected = s.connected,
                rttMs = s.rttMs, lossPct = s.lossPct,
                autoConnect = false, micSend = true, speakerRecv = true, speakerVolume = 0.7f,
                muted = false, lastSeenMs = s.lastConnectedMs,
                autoPaused = false, justAutoConnected = false,
                pcAppVersion = s.pcAppVersion, versionMismatch = s.versionMismatch,
                connecting = isConnecting(s, now),
                asking = s.asking,
                connectedSinceMs = s.connectedSinceMs,
                pcMic = s.pcMic, pcSpeaker = s.pcSpeaker
            ))
        }
        // spec order: streaming > online > offline; recent first within a tier
        return out.sortedWith(
            compareByDescending<DeviceView> { it.connected }
                .thenByDescending { it.online }
                .thenByDescending { it.lastSeenMs }
        )
    }

    private fun beginExplicitHello(s: Session) {
        s.manualUntilMs = System.currentTimeMillis() + RecoveryPolicy.MANUAL_WINDOW_MS
        s.askedMs = 0L; s.notice = 0; s.heldOff = false
        s.helloAttempts = 0
        s.firstHelloAttemptMs = 0L
        s.autoPaused = false
        s.autoFailEpisodes = 0
        s.episodeStartMs = 0L
        s.lastHelloMs = 0L
        if (!s.connected) { // greet afresh: the PC may have forgotten the old one
            s.channel = null; s.agreed = null; s.pendingVerifyCode = null
        }
        trace("CONNECT_REQUEST target=${s.addr?.hostAddress}:${Protocol.PORT}")
        // UI callers never send on Android's main thread. The running
        // adapt worker performs the first send on its next tick (~1s).
    }

    /** Tap on an unpaired device: connect with an optional pairing code (empty = first-use pairing). */
    fun pairAndConnect(ip: String, pairCode: String?) {
        val s = ensureSession(ip)
        s.wantConnect = true
        s.autoInitiated = false
        s.pendingPairCode = pairCode?.trim()?.takeIf { it.isNotEmpty() }
        beginExplicitHello(s)
        s.manualUntilMs = System.currentTimeMillis() + RecoveryPolicy.PAIR_WINDOW_MS
    }

    /** The session with this PC, whichever of its addresses it runs on. */
    fun sessionOf(deviceId: String): Session? =
        sessions.values.filter { it.deviceId == deviceId }
            .maxByOrNull { (if (it.connected) 2 else 0) + (if (it.wantConnect) 1 else 0) }

    /** QR pairing: we already hold the PC's token from the code; HELLO proves it. */
    fun pairWithToken(ip: String, deviceId: String, name: String, os: String, token: String, more: JSONObject? = null) {
        val s = ensureSession(ip)
        more?.let { addressesIn(it) }?.takeIf { it.isNotEmpty() }?.let {
            scannedCodes[deviceId] = Scanned(it, System.currentTimeMillis() + RecoveryPolicy.PAIR_WINDOW_MS); lastAddressProbeMs = 0L
        }
        s.deviceId = deviceId
        if (name.isNotEmpty()) s.name = name
        if (os.isNotEmpty()) s.os = os
        s.pendingPairToken = null
        s.qrToken = token
        s.wantConnect = true
        s.autoInitiated = false
        beginExplicitHello(s)
    }

    // ---- 6-digit code search (broadcast HELLO; the PC whose code matches answers) ----
    @Volatile var codeSearch: String? = null
        private set
    @Volatile var codeSearchDeadlineMs = 0L
        private set

    fun startCodePairing(code: String) {
        trace("CODE_SEARCH_STARTED port=${Protocol.PORT}")
        codeSearchFound = false
        codeSearch = code
        codeSearchDeadlineMs = System.currentTimeMillis() + 20000
    }

    fun cancelCodePairing() { codeSearch = null }
    /** The last search reached the PC showing that code. */
    @Volatile var codeSearchFound = false
        private set

    /** The session (if any) whose digits have to be compared: before the PC lets this phone in, or
     * right after that with a PC up to 3.2.0. */
    fun comparingSession(): Session? =
        sessions.values.firstOrNull { it.pendingVerifyCode != null && (it.asking || it.connected) }

    /** The user says that the PC shows [code] as well. It lets this phone in once someone there has
     * said the same. False when that code is gone and there is nothing left to confirm. */
    fun confirmPairing(s: Session, code: String, autoConnect: Boolean): Boolean {
        if (s.pendingVerifyCode != code) return false
        val token = s.pendingPairToken
        if (token != null) { // a PC up to 3.2.0: this phone is in already
            if (!s.connected) return false
            remember(s, token, autoConnect)
            return true
        }
        s.agreed = s.channel?.takeIf { it.verifyCode == code } ?: return false
        s.autoConnectWhenPaired = autoConnect
        s.manualUntilMs = System.currentTimeMillis() + RecoveryPolicy.ASKED_WINDOW_MS
        sendHello(s) // now, not with the next tick: someone may be waiting at the PC
        return true
    }

    /** Paired: this PC and the key both ends worked out are kept from now on. */
    private fun remember(s: Session, key: String, autoConnect: Boolean) {
        val id = s.deviceId ?: return
        val known = registry[id]
        if (known == null) {
            registry[id] = PairedDevice(id, s.name, s.os, s.ip, key, autoConnect, lastSeenMs = System.currentTimeMillis())
        } else {
            known.token = key; known.lastIp = s.ip; known.name = s.name; known.autoConnect = autoConnect
            if (s.os.isNotEmpty()) known.os = s.os
        }
        s.pairedMs = System.currentTimeMillis() // first: the screen looks at it once there are no digits left
        s.pendingPairToken = null; s.pendingVerifyCode = null; s.pendingPairCode = null; s.agreed = null
        saveRegistry()
        trace("PAIRED target=${s.ip}")
    }

    fun cancelPairing(ip: String) {
        val s = sessions[ip] ?: return
        s.pendingPairToken = null
        s.pendingPairCode = null
        disconnectDevice(ip, "cancelled") // the PC forgets this phone again
    }

    /** Manual IP connect (unpaired until the PC answers with its identity). */
    fun connectManual(ip: String) {
        val s = ensureSession(ip)
        s.wantConnect = true
        beginExplicitHello(s)
    }

    /** Card tap on an auto-connect-failed/paused device = manual retry (§5). */
    fun retryAutoConnect(ip: String) {
        val s = ensureSession(ip)
        s.autoPaused = false
        s.autoFailEpisodes = 0
        s.episodeStartMs = 0L
        s.autoInitiated = true
        s.wantConnect = true
        beginExplicitHello(s)
    }

    /** Manual connect from a device card (auto-connect off but PC online). */
    fun connectDevice(ip: String) {
        val s = ensureSession(ip)
        s.autoInitiated = false
        s.wantConnect = true
        beginExplicitHello(s)
    }

    fun disconnectDevice(ip: String, reason: String? = null) {
        val s = sessions[ip] ?: return
        if(cameraOwner===s) stopCameraRelay()
        s.cameraRequestId=""
        val payload = if (reason == null) ByteArray(0) else JSONObject().put("reason", reason).toString().toByteArray(Charsets.UTF_8)
        s.addr?.let { sendTo(Protocol.TYPE_BYE, payload, it) }
        s.wantConnect = false
        s.heldOff = true
        s.connected = false
        s.channel = null; s.agreed = null; s.pendingVerifyCode = null
        s.reResolving = false
        s.helloAttempts = 0
        s.firstHelloAttemptMs = 0L
        s.resetJitterBuffer()
    }

    fun setAutoConnect(deviceId: String, on: Boolean) {
        registry[deviceId]?.let { it.autoConnect = on; saveRegistry() }
        if (on) {
            presenceIp[deviceId]?.let { ip ->
                val s = ensureSession(ip)
                s.wantConnect = true
            }
        }
    }

    fun setMicSend(deviceId: String, on: Boolean) { registry[deviceId]?.let { it.micSend = on; saveRegistry() } }
    fun setSpeakerRecv(deviceId: String, on: Boolean) { registry[deviceId]?.let { it.speakerRecv = on; saveRegistry() } }
    fun setSpeakerVolume(deviceId: String, vol: Float) {
        registry[deviceId]?.let { it.speakerVolume = vol.coerceIn(0f, 1f); saveRegistry() }
    }

    fun setMuted(deviceId: String, muted: Boolean) {
        registry[deviceId]?.let { it.muted = muted; saveRegistry() }
    }

    fun renameDevice(deviceId: String, alias: String) {
        registry[deviceId]?.let { it.alias = alias.trim(); saveRegistry() }
    }

    /**
     * FB-12 "connecting" for the density forms (wave 3): an attempt is
     * genuinely in flight — the reconnect window after a drop
     * (reResolving), or HELLOs are actually going out for a wanted
     * session. Deliberately NOT just wantConnect: an auto-paused
     * session keeps wantConnect set while its fuse is tripped, and a
     * wanted session whose PC has been gone for a while is offline,
     * not connecting — both render as compact chips.
     */
    private fun isConnecting(s: Session, now: Long): Boolean =
        !s.connected && !s.autoPaused &&
            (s.reResolving || (s.wantConnect &&
                (s.asking || s.lastHelloMs == 0L || now - s.lastHelloMs < 12000)))

    /** Compact-group pin (wave 3, plan A.2.5): sort order only, no
     *  effect on connection behaviour. */
    fun setPinned(deviceId: String, on: Boolean) {
        registry[deviceId]?.let { it.pinned = on; saveRegistry() }
    }

    fun pairingInfo(deviceId: String): String? {
        val d = registry[deviceId] ?: return null
        return str(R.string.pairing_info_format, d.deviceId, if (d.token.isEmpty()) "—" else fingerprint(d.token), d.lastIp)
    }

    fun forgetDevice(deviceId: String) {
        registry.remove(deviceId)
        saveRegistry()
    }

    private fun ensureSession(ip: String): Session {
        return sessions.getOrPut(ip) {
            val s = Session(ip)
            try { s.addr = InetAddress.getByName(ip) } catch (_: Exception) {}
            s.winStartMs = System.currentTimeMillis()
            s
        }
    }

    private fun pairedFor(session: Session): PairedDevice? {
        session.deviceId?.let { return registry[it] }
        // match by IP (beacon may not have linked the id yet)
        return registry.values.firstOrNull { it.lastIp == session.ip }
    }

    private fun effectiveMicSend(s: Session): Boolean {
        // Until the codes on both screens have been compared, this could be anyone's PC.
        if (!micEnabled || s.pendingPairToken != null) return false
        return pairedFor(s)?.micSend ?: true
    }

    private fun effectiveSpeakerRecv(s: Session): Boolean {
        if (!speakerEnabled || s.pendingPairToken != null) return false
        return pairedFor(s)?.speakerRecv ?: true
    }

    /** Why this phone sends or plays nothing for a PC, told once a second with PING: the meters there
     * must not move for sound that nobody hears. Empty while both take part. */
    private fun soundState(s: Session): ByteArray {
        val d = pairedFor(s)
        val mic = when {
            !micEnabled || d?.micSend == false -> "off"
            focusPolicy.uplinkPaused -> "call"
            captureSilenced -> "taken"
            else -> ""
        }
        val speaker = when {
            !speakerEnabled || d?.speakerRecv == false -> "off"
            d?.muted == true || d?.speakerVolume == 0f -> "muted"
            focusPolicy.downlinkPaused -> "paused"
            else -> ""
        }
        if (mic.isEmpty() && speaker.isEmpty()) return ByteArray(0)
        val o = JSONObject()
        if (mic.isNotEmpty()) o.put("mic", mic)
        if (speaker.isNotEmpty()) o.put("speaker", speaker)
        return o.toString().toByteArray(Charsets.UTF_8)
    }

    // ---------------- sending ----------------

    private fun sendTo(type: Int, payload: ByteArray, addr: InetAddress, seq: Int = 0, tsUs: Long = Protocol.nowUs(), flags: Int = Protocol.flags(Protocol.CODEC_PCM16, currentRateCode)): Boolean {
        if (socket == null) return false
        // Everything between two devices is sealed; without a channel there is nobody to tell.
        val channel = sessions[addr.hostAddress ?: ""]?.channel?.takeIf { it.ready } ?: return false
        return dispatch(channel.seal(Protocol.pack(type, flags, seq, tsUs, payload)), addr)
    }

    private fun dispatch(bytes: ByteArray, addr: InetAddress): Boolean {
        if (android.os.Looper.myLooper() == android.os.Looper.getMainLooper()) {
            // Taps arrive on the main thread, where Android refuses network use: a goodbye never left.
            // The caller may close the socket next, so wait for the packet to be on its way.
            val t = Thread({ try { transmit(bytes, addr) } catch (_: Exception) {} }, "tap-send")
            t.start()
            try { t.join(200) } catch (_: InterruptedException) {}
            return true
        }
        return try { transmit(bytes, addr); true } catch (e: Exception) {
            if (bytes[2].toInt() in Protocol.TYPE_KX1..Protocol.TYPE_KX3) trace("HELLO_SEND_FAILED target=${addr.hostAddress}:${Protocol.PORT} error=${e.javaClass.simpleName}")
            false
        }
    }

    private fun sendHello(s: Session) {
        val addr = s.addr ?: run { trace("HELLO_NOT_SENT invalid_address"); return }
        if (s.helloAttempts >= 2) answeredVia.remove(s.ip) // the way it last answered may be gone
        if (greet(s, addr)) {
            diag.inc(DiscoveryDiag.Channel.DIRECT, DiscoveryDiag.Dir.SENT)
            if (s.pendingVerifyCode == null) trace("HELLO_SENT target=${addr.hostAddress}:${Protocol.PORT} attempt=${s.helloAttempts + 1}")
        } else if (socket == null) trace("HELLO_NOT_SENT socket=closed")

        s.lastHelloMs = System.currentTimeMillis()
        // recovery bookkeeping (v2.2 defect A): attempts since the last
        // HELLO_ACK drive the retry backoff and the isolation verdict.
        if (!s.connected) {
            if (s.helloAttempts == 0) s.firstHelloAttemptMs = s.lastHelloMs
            s.helloAttempts++
        }
    }

    /** Opens a channel first when there is none; the answer to that sends the HELLO right away. */
    private fun greet(s: Session, addr: InetAddress): Boolean = synchronized(s) {
        var channel = s.channel
        val age = System.nanoTime() / 1_000_000L - (channel?.createdMs ?: 0L)
        // A new channel has new digits, so a few lost packets must not cost the one being compared.
        val patience = if (s.pendingVerifyCode != null) 6 else 2
        if (channel == null || channel.unanswered >= patience || (!channel.ready && age > 8000)) {
            channel = SecureChannel(); s.channel = channel
        }
        if (channel.ready) sendGreeting(s, channel, addr) else dispatch(channel.first(), addr)
    }

    private fun sendGreeting(s: Session, channel: SecureChannel, addr: InetAddress): Boolean {
        val paired = pairedFor(s)
        val json = JSONObject()
            .put("app", "PhoneAudioBridge")
            .put("kind", "hello")
            .put("name", phoneName)
            .put("deviceId", phoneDeviceId)
            .put("rate", sampleRateHz)
            .put("codec", "pcm16")
            .put("appVersion", UpdateChecker.APP_VERSION)
            .put("protoVersion", Protocol.PROTO_VERSION)
            // camera-relay capability (wave 4): negotiated here, never by
            // raising PROTO_VERSION — old PCs simply never see the field.
            .put("caps", org.json.JSONArray().put(Protocol.CAP_CAMERA))
        // The PC initializes its 手机音量 slider from OUR registry value
        // (single source of truth, §3.4) instead of a locally persisted
        // guess — report this PC's per-device gain with every HELLO.
        if (paired != null) {
            json.put("speakerVolume", paired.speakerVolume.toDouble())
            if (paired.token.isNotEmpty()) json.put("proof", channel.prove(paired.token, "phone"))
        }
        // For a PC that does not know this phone (any more): it can show the digits before it is let
        // in, and this says whether its user has confirmed them. A scanned code makes that unnecessary.
        json.put("compare", s.agreed === channel)
        s.qrToken?.let { json.put("qrProof", channel.prove(it, "phone")) }
        (s.pendingPairCode ?: codeSearch)?.let { json.put("pairCode", it) }
        channel.unanswered++
        val hello = Protocol.pack(Protocol.TYPE_HELLO, Protocol.flags(Protocol.CODEC_PCM16, currentRateCode), 0, Protocol.nowUs(), json.toString().toByteArray(Charsets.UTF_8))
        return dispatch(channel.third(hello), addr)
    }

    /**
     * The 6-digit code goes to every PC in sight, each over its own channel; only the one it
     * belongs to answers. Broadcast DISCOVERs and the sweep keep finding more of them meanwhile.
     */
    private fun searchByCode() {
        if (socket == null) return
        val targets = LinkedHashSet<String>()
        targets.addAll(sessions.keys)
        targets.addAll(presenceIp.values)
        for (d in registry.values) { if (d.lastIp.isNotEmpty()) targets.add(d.lastIp); targets.addAll(d.ips) }
        for (ip in targets) {
            val s = ensureSession(ip)
            if (s.connected) continue
            if (greet(s, s.addr ?: continue)) diag.inc(DiscoveryDiag.Channel.DIRECT, DiscoveryDiag.Dir.SENT)
        }
    }

    private fun discoverPacket(): ByteArray {
        val json = JSONObject()
            .put("app", "PhoneAudioBridge")
            .put("kind", "discover")
            .put("name", phoneName)
            .put("deviceId", phoneDeviceId)
            .toString().toByteArray(Charsets.UTF_8)
        return Protocol.pack(Protocol.TYPE_DISCOVER, Protocol.flags(Protocol.CODEC_PCM16, currentRateCode), 0, Protocol.nowUs(), json)
    }

    private fun sendDiscoverBroadcast() {
        val sock = socket ?: return
        val bytes = discoverPacket()
        try {
            sends.send(sock, DatagramPacket(bytes, bytes.size, InetAddress.getByName("255.255.255.255"), Protocol.PORT))
            diag.inc(DiscoveryDiag.Channel.BROADCAST, DiscoveryDiag.Dir.SENT)
        } catch (_: Exception) {}
    }

    /**
     * Cross-subnet sweep driver (v2.2.3 FB-6), called once per adapt
     * tick (1 s). Rebuilds the candidate plan when its inputs change
     * (local subnets / paired IPs / extra-subnet setting), then sends
     * at most [SWEEP_BATCH_PER_TICK] unicast DISCOVER probes — and only
     * while discovery is active (see [sweepActive]). A full cycle over
     * Gray's three subnets is ~760 probes ≈ 26 ticks; paired last IPs
     * and gateways are probed in the first tick.
     */
    /** Local IPv4 addresses split by interface kind (hardening F9):
     *  WiFi/Ethernet = physical; VPN = virtual. The sweep candidate
     *  ordering ranks physical above virtual so a pile of tunnel
     *  adapters can never crowd out real LAN subnets. Strangers live
     *  around the address in the mobile network: that one is left out. */
    private fun localIpClasses(): Pair<List<Int>, List<Int>> {
        val physical = ArrayList<Int>()
        val virtual = ArrayList<Int>()
        val ctx = appContext ?: return physical to virtual
        val cm = ctx.getSystemService(Context.CONNECTIVITY_SERVICE) as? ConnectivityManager
            ?: return physical to virtual
        try {
            for (n in cm.allNetworks) {
                val caps = cm.getNetworkCapabilities(n) ?: continue
                val isVirtual = caps.hasTransport(NetworkCapabilities.TRANSPORT_VPN)
                if (!isVirtual && !caps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) &&
                    !caps.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET)) continue
                val lp = cm.getLinkProperties(n) ?: continue
                for (la in lp.linkAddresses) {
                    val a = la.address
                    if (a.isLoopbackAddress || a !is java.net.Inet4Address) continue
                    val v = SubnetSweep.parseIpv4(a.hostAddress ?: continue) ?: continue
                    if (isVirtual) virtual.add(v) else physical.add(v)
                }
            }
        } catch (_: Exception) {}
        return physical to virtual
    }

    private fun driveSweep(nowMs: Long) {
        val (localPhysical, localVirtual) = localIpClasses()
        val localIps = localPhysical + localVirtual
        val pairedIps = registry.values.mapNotNull { SubnetSweep.parseIpv4(it.lastIp) }
        val extras = SubnetSweep.splitSpecs(extraSubnetsRaw)
        val behind = tunnel
        val tunnelNets = behind?.nets ?: emptyList()
        val sig = listOf(localIps, pairedIps, extras, tunnelNets, behind?.hosts).joinToString("|")
        if (sig != sweepSig) {
            sweepSig = sig
            // priority: paired last IPs first, then PCs sighted this run —
            // a sighted PC gets a unicast DISCOVER back so the PC's own
            // nearby list learns THIS phone across the subnet boundary too.
            val prio = LinkedHashSet<Int>()
            prio.addAll(pairedIps)
            prio.addAll(SubnetSweep.hostSpecs(extras))
            behind?.let { prio.addAll(it.hosts) }
            for (v in presenceIp.values) SubnetSweep.parseIpv4(v)?.let { prio.add(it) }
            sweepPlan.reset(
                SubnetSweep.candidateSubnets(localPhysical, localVirtual, pairedIps, extras, tunnelNets),
                prio.toList(),
                localIps.toSet()
            )
            sweepFirst = sweepPlan.cycleNumber
            sweepCycleDoneAtMs = 0L
        }
        if (!sweepActive(nowMs)) return
        behind?.let { searchBehind(it, nowMs) }
        if (sweepPlan.isCycleComplete()) {
            if (sweepCycleDoneAtMs == 0L) sweepCycleDoneAtMs = nowMs
            if (nowMs - sweepCycleDoneAtMs >= SWEEP_CYCLE_PAUSE_MS) {
                sweepPlan.beginCycle()
                sweepCycleDoneAtMs = 0L
            } else return
        }
        val batch = sweepPlan.nextBatch(if (sweepPlan.cycleNumber == sweepFirst) SWEEP_BATCH_FIRST else SWEEP_BATCH_PER_TICK)
        if (batch.isEmpty() || socket == null) return
        val bytes = discoverPacket()
        for (target in batch) {
            try {
                transmit(bytes, InetAddress.getByName(SubnetSweep.formatIpv4(target)) ?: continue)
                diag.inc(DiscoveryDiag.Channel.SWEEP, DiscoveryDiag.Dir.SENT)
            } catch (_: Exception) {}
        }
    }

    /** Discovery is "active" for sweep purposes while the UI is in the
     *  foreground (device list / discover sheet), a code search runs, a
     *  session is trying to connect, or any paired PC with a stored
     *  address is unconnected. The last clause is the hardening §5.5
     *  change: the sweep is PROBING, not connecting — it stays allowed
     *  in every reconnect mode (including 从不自动), because presence
     *  learned by probing still feeds the consent machinery and the
     *  device list; it never by itself opens a session. Otherwise the
     *  sweep stays silent (battery) — broadcast discovery is unaffected. */
    private fun sweepActive(nowMs: Long): Boolean {
        if (uiInForeground || codeSearch != null) return true
        if (sessions.values.any { it.wantConnect && !it.connected }) return true
        if (!userPaused) {
            for (d in registry.values) {
                if (d.lastIp.isEmpty()) continue
                val s = sessions.values.firstOrNull { it.deviceId == d.deviceId }
                if (s == null || !s.connected) return true
            }
        }
        return false
    }

    /**
     * Paired-device fast reconnect (v2.2.3 FB-6): before any presence
     * exists (cold start, network change, a just-marked absence), aim a
     * session straight at the paired PC's stored last IP and let the
     * EXISTING consent machinery ([onDeviceReappeared]: per-device
     * auto-connect, the §5 fuse, the return-ask) decide — in parallel
     * with broadcast discovery and the sweep, which retarget the
     * session if a fresher sighting disagrees. Mode gate: 总是自动
     * always; 每次询问/从不 only for a KNOWN short absence (<60 s —
     * the dropout that just happened), never for a cold guess.
     */
    private fun tryDirectReconnectPaired(nowMs: Long) {
        if (userPaused) return
        for (d in registry.values) {
            if (!d.autoConnect || d.lastIp.isEmpty()) continue
            val existing = sessions.values.firstOrNull { it.deviceId == d.deviceId }
            if (existing != null && (existing.connected || existing.wantConnect)) continue
            if (peerDirectory.isFresh(d.deviceId, nowMs)) continue // presence flow owns it
            val knownAbsence = existing?.let { if (it.absentSinceMs > 0L) nowMs - it.absentSinceMs else -1L } ?: -1L
            val allowed = reconnectMode == RECONNECT_AUTO || knownAbsence in 1..SHORT_DROPOUT_MS
            if (!allowed) continue
            val s = ensureSession(d.lastIp)
            if (s.deviceId == null) s.deviceId = d.deviceId
            Log.i(TAG, "direct reconnect attempt to paired ${d.displayName} at stored ${d.lastIp}")
            onDeviceReappeared(s, d, if (knownAbsence >= 0L) knownAbsence else 0L, nowMs)
        }
    }

    /**
     * Periodic paired probing (hardening §5.1): every ~15 s, aim the
     * stored-IP machinery at every paired PC that is neither connected
     * nor freshly present — regardless of the cold-start restriction in
     * [tryDirectReconnectPaired]. The §3.1 hole this closes: the old
     * triggers were purely event-driven, so a PC that came online ten
     * minutes after the phone (with no network change and no presence
     * edge on the phone) was never retried. CONSENT IS UNCHANGED: the
     * decision still happens inside [onDeviceReappeared] — AUTO
     * connects, NEVER does nothing, ASK raises the return-ask (once;
     * a dismissed ask stays dismissed, see Session.returnAskDismissed).
     * The absence fed to the policy is honest: the session's absence
     * clock when known, else the registry's persisted last-seen, else
     * "long" — never the fake 0 that would read as a short dropout.
     */
    private fun probePairedStoredIps(nowMs: Long) {
        if (userPaused) return
        for (d in registry.values) {
            if (!d.autoConnect || d.lastIp.isEmpty()) continue
            val existing = sessions.values.firstOrNull { it.deviceId == d.deviceId }
            if (existing != null && (existing.connected || existing.wantConnect)) continue
            if (peerDirectory.isFresh(d.deviceId, nowMs)) continue // presence flow owns it
            val absentFor = when {
                existing != null && existing.absentSinceMs > 0L -> nowMs - existing.absentSinceMs
                d.lastSeenMs > 0L -> nowMs - d.lastSeenMs
                else -> Long.MAX_VALUE / 4
            }
            val s = ensureSession(d.lastIp)
            if (s.deviceId == null) s.deviceId = d.deviceId
            onDeviceReappeared(s, d, absentFor, nowMs)
        }
    }

    // ---------------- receive ----------------

    private fun recvLoop() = receiveFrom(false) { socket }

    private val receiveLock = Any()
    private fun receiveFrom(tunnelled: Boolean, source: () -> DatagramSocket?) {
        val buf = ByteArray(4096)
        while (running) {
            val sock = source() ?: break
            val pkt = DatagramPacket(buf, buf.size)
            try { sock.receive(pkt) } catch (_: Exception) {
                if (sock.isClosed) Thread.sleep(50) // another one is about to be opened
                continue
            }
            // Wi-Fi and tunnel take turns: everything below belongs to one packet at a time.
            synchronized(receiveLock) { onPacket(buf, pkt, tunnelled) }
        }
    }

    private fun onPacket(buf: ByteArray, pkt: DatagramPacket, tunnelled: Boolean) {
        val h = Protocol.unpack(buf, pkt.length) ?: return
        val from = pkt.address.hostAddress ?: return
        val nowMs = System.currentTimeMillis()
        when (h.type) {
            Protocol.TYPE_BEACON, Protocol.TYPE_DISCOVER_RESP -> {
                noteWay(from, tunnelled, nowMs)
                val json = String(buf, Protocol.HEADER_SIZE, pkt.length - Protocol.HEADER_SIZE, Charsets.UTF_8)
                onPresence(json, from, nowMs)
            }
            Protocol.TYPE_KX2 -> {
                val s = sessions[from] ?: return
                val channel = s.channel?.takeIf { it.sid == h.seq } ?: return
                if (!channel.onSecond(buf.copyOfRange(Protocol.HEADER_SIZE, pkt.length))) return
                noteWay(from, tunnelled, nowMs)
                if (s.wantConnect || codeSearch != null) sendGreeting(s, channel, pkt.address)
            }
            Protocol.TYPE_SEALED -> {
                val s = sessions[from] ?: return
                val channel = s.channel?.takeIf { it.sid == h.seq } ?: return
                val inside = channel.open(buf, pkt.length) ?: return
                noteWay(from, tunnelled, nowMs)
                onSealed(s, channel, inside, pkt.address, nowMs)
            }
            // Anything else in the clear could come from anybody.
        }
    }

    private fun noteWay(ip: String, tunnelled: Boolean, nowMs: Long) {
        if (tunnel == null) return
        // At home with the VPN on, both ways lead to the PC. The Wi-Fi is the better one while it lasts.
        val last = answeredVia[ip]
        if (tunnelled && last != null && !last.tunnelled && nowMs - last.ms < 4000) return
        answeredVia[ip] = Heard(tunnelled, nowMs)
    }

    /** Is this the PC it says it is? A new pairing is settled by the codes on both screens instead. */
    private fun acceptAck(s: Session, channel: SecureChannel, o: JSONObject): Boolean {
        val proof = o.optString("proof")
        val qr = s.qrToken
        if (o.optBoolean("pair")) return qr == null || channel.proven(qr, "pc", proof)
        val key = registry[o.optString("deviceId")]?.token ?: return false
        return channel.proven(key, "pc", proof)
    }

    private fun onSealed(session: Session, channel: SecureChannel, buf: ByteArray, from: InetAddress, nowMs: Long) {
        val h = Protocol.unpack(buf, buf.size) ?: return
        val ip = session.ip
        when (h.type) {
            Protocol.TYPE_HELLO_ACK -> {
                diag.inc(DiscoveryDiag.Channel.DIRECT, DiscoveryDiag.Dir.RECEIVED)
                SubnetSweep.parseIpv4(ip)?.let { sweepPlan.noteResponse(it) }
                val json = String(buf, Protocol.HEADER_SIZE, buf.size - Protocol.HEADER_SIZE, Charsets.UTF_8)
                val s = session
                val answer = try { JSONObject(json) } catch (_: Exception) { return }
                if (!acceptAck(s, channel, answer)) {
                    trace("PC_NOT_VERIFIED source=$ip")
                    s.channel = null
                    return
                }
                val wasConnected = s.connected
                if (!wasConnected) trace("HELLO_ACK source=$ip attempts=${s.helloAttempts}")
                s.manualUntilMs = 0L
                s.askedMs = 0L; s.notice = 0; s.heldOff = false
                s.addr = from
                onHelloAck(s, channel, answer) // first: it holds the microphone back until the codes are compared
                s.connected = true
                if (!wasConnected) s.connectedSinceMs = nowMs
                s.lastRxMs = nowMs
                s.lastConnectedMs = nowMs
                s.autoFailEpisodes = 0
                s.episodeStartMs = 0L
                s.helloAttempts = 0
                s.firstHelloAttemptMs = 0L
                s.reResolving = false
                s.resolvingSinceMs = 0L
                if (h.rateCode != currentRateCode) applyRate(h.rateCode)
                statusText = pcsConnected(connectedCount)
                if (!wasConnected && s.autoInitiated && s.pendingPairToken == null) {
                    // §5: auto-connect happened — banner in UI, silent notification in background
                    s.justAutoConnectedMs = nowMs
                    onAutoConnected(s)
                }
            }
            Protocol.TYPE_AUDIO -> {
                val s = session
                // Media can overtake a dropped/delayed ACK. It is not
                // a completed handshake: keeping it pending allows retries.
                if (!s.connected) return
                s.lastRxMs = nowMs
                s.reResolving = false
                onAudioReceived(s, h, buf, buf.size)
            }
            Protocol.TYPE_PING -> {
                // No session, no answer: if our goodbye got lost, the PC notices within seconds.
                val s = sessions[ip]
                if (s == null || !s.connected) return
                sendTo(Protocol.TYPE_PONG, ByteArray(0), from, seq = h.seq, tsUs = h.timestampUs)
                s.lastRxMs = nowMs
                val o = jsonIn(buf)
                s.pcMic = o.optString("mic"); s.pcSpeaker = o.optString("speaker")
            }
            Protocol.TYPE_PONG -> {
                val s = sessions[ip] ?: return
                val rtt = (Protocol.nowUs() - h.timestampUs) / 1000.0
                if (rtt in 0.0..5000.0) s.rttMs = if (s.rttMs < 0) rtt else s.rttMs * 0.7 + rtt * 0.3
                s.lastRxMs = nowMs
                s.reResolving = false
            }
            Protocol.TYPE_RATE_REQ -> {
                if (h.rateCode != currentRateCode) applyRate(h.rateCode)
                val f = Protocol.flags(Protocol.CODEC_PCM16, currentRateCode)
                sendTo(Protocol.TYPE_RATE_ACK, ByteArray(0), from, flags = f)
            }
            Protocol.TYPE_RATE_ACK -> {
                if (pendingRateCode >= 0 && h.rateCode == pendingRateCode) {
                    applyRate(pendingRateCode)
                    pendingRateCode = -1
                }
            }
            Protocol.TYPE_BYE -> {
                sessions[ip]?.let {
                    if (cameraOwner === it) stopCameraRelay()
                    onGoodbye(it, channel, jsonIn(buf), nowMs)
                }
            }
            Protocol.TYPE_SET_VOLUME -> {
                // PC-side 手机音量 slider (remote control): apply at
                // the SAME registry point the device-card slider uses
                // (setSpeakerVolume) — one value, two handles (§3.4).
                val s = sessions[ip]
                if (s != null) {
                    val json = String(buf, Protocol.HEADER_SIZE, buf.size - Protocol.HEADER_SIZE, Charsets.UTF_8)
                    val v = try { JSONObject(json).optDouble("speakerVolume", Double.NaN) } catch (_: Exception) { Double.NaN }
                    val deviceId = s.deviceId ?: pairedFor(s)?.deviceId
                    if (!v.isNaN() && deviceId != null) setSpeakerVolume(deviceId, v.toFloat())
                }
            }
            Protocol.TYPE_VIDEO_CTRL -> {
                // camera-relay control (wave 4): start/stop for THIS
                // session only; the relay itself is shared and stops
                // when no session wants it any more.
                val s = sessions[ip]
                if (s != null && s.connected && from == s.addr) {
                    val json = String(buf, Protocol.HEADER_SIZE, buf.size - Protocol.HEADER_SIZE, Charsets.UTF_8)
                    handleVideoCtrl(s, json)
                }
            }

        }
    }

    /** The JSON of an opened packet; an empty object when it carries none. */
    private fun jsonIn(packet: ByteArray): JSONObject = try {
        JSONObject(String(packet, Protocol.HEADER_SIZE, packet.size - Protocol.HEADER_SIZE, Charsets.UTF_8))
    } catch (_: Exception) { JSONObject() }

    /** A PC that is only shutting down gives no reason, and is rejoined when it is back. */
    private fun onGoodbye(s: Session, channel: SecureChannel, o: JSONObject, nowMs: Long) {
        val reason = o.optString("reason")
        val wasConnected = s.connected
        s.cameraRequestId = ""; s.connected = false; s.resetJitterBuffer()
        if (reason == "asking") {
            val compare = o.optBoolean("compare")
            if (compare) {
                // Reached by its address alone, the PC has not said who it is before this.
                o.optString("deviceId").takeIf { it.isNotEmpty() }?.let { s.deviceId = it }
                o.optString("name").takeIf { it.isNotEmpty() }?.let { s.name = it }
                o.optString("os").takeIf { it.isNotEmpty() }?.let { s.os = it }
                s.qrToken = null // it did not recognise the scanned code, an old one perhaps: the digits settle it
                if (s.pendingVerifyCode != channel.verifyCode) trace("COMPARE_CODES target=${s.ip}")
            }
            val typed = if (compare) codeSearch else null // of all PCs in sight only the one with that code answers
            if (typed != null) {
                s.pendingPairCode = typed; s.wantConnect = true; s.autoInitiated = false
                s.manualUntilMs = nowMs; s.askedMs = 0L
            }
            // Go on asking: the question stays on the PC's screen that long. Give someone time to walk there.
            if (s.manualUntilMs > 0L && s.askedMs == 0L) s.manualUntilMs = nowMs + RecoveryPolicy.ASKED_WINDOW_MS
            s.askedMs = nowMs
            s.pendingVerifyCode = if (compare) channel.verifyCode else null
            if (typed != null) { codeSearchFound = true; codeSearch = null } // last: see pollPairingProgress
            return
        }
        val tapped = s.manualUntilMs > 0L // someone here is waiting for an answer
        s.channel = null; s.agreed = null; s.pendingVerifyCode = null
        val notice = when (reason) {
            "user" -> R.string.pc_ended
            "declined" -> R.string.pc_declined
            "manual" -> R.string.pc_manual // it only connects when someone presses connect there
            else -> return
        }
        s.wantConnect = false; s.reResolving = false; s.manualUntilMs = 0L; s.heldOff = true
        s.pendingPairCode = null; s.pendingPairToken = null; s.qrToken = null
        if (wasConnected || tapped) s.notice = notice
    }

    private fun onPresence(json: String, ip: String, nowMs: Long) {
        diag.inc(DiscoveryDiag.Channel.BROADCAST, DiscoveryDiag.Dir.RECEIVED)
        // a sighting answers the sweep: don't re-probe this host this cycle
        SubnetSweep.parseIpv4(ip)?.let { sweepPlan.noteResponse(it) }
        val o = try { JSONObject(json) } catch (_: Exception) { return }
        val deviceId = o.optString("deviceId")
        val name = o.optString("name").ifEmpty { ip }
        val os = o.optString("os")
        val s = ensureSession(ip)
        s.name = name
        if (os.isNotEmpty()) s.os = os
        if (deviceId.isNotEmpty()) s.deviceId = deviceId
        if (deviceId.isNotEmpty() && (s.lastBeaconMs == 0L || nowMs - s.lastBeaconMs > PeerDirectory.FRESH_MS)) trace("DISCOVERED source=$ip:${Protocol.PORT}")
        s.lastBeaconMs = nowMs
        upsertNearby(deviceId.ifEmpty { null }, ip, name, os, "LAN", null, null)
        if (deviceId.isEmpty()) return
        presence[deviceId] = nowMs
        // Heard from two addresses, it does not jump between them: the first one counts as long as it lasts.
        val at = presenceIp[deviceId]?.takeIf { nowMs - (sessions[it]?.lastBeaconMs ?: 0L) < PeerDirectory.FRESH_MS } ?: ip
        presenceIp[deviceId] = at
        peerDirectory.note(deviceId, ip, nowMs)
        updateVersionInfo(s, o)
        val paired = registry[deviceId]
        if (paired != null) {
            // paired PC sighted: refresh identity, persist occasionally
            val changed = paired.lastIp != at || paired.name != name
            paired.lastIp = at
            paired.name = name
            if (os.isNotEmpty()) paired.os = os
            paired.lastSeenMs = nowMs
            addressesIn(o).let { if (it.isNotEmpty()) paired.ips = it }
            if (changed || nowMs - lastRegistrySaveMs > 15000) saveRegistry()
            // presence edge: (re)appearance after an absence
            if (!s.wasPresent) {
                val absentFor = if (s.absentSinceMs > 0L) nowMs - s.absentSinceMs else 0L
                s.absentSinceMs = 0L
                onDeviceReappeared(s, paired, absentFor, nowMs)
            }
            s.wasPresent = true
            // Someone pressed connect on the PC (or pair, if it no longer knows this phone). Join at
            // once if this phone is trying to anyway or is set to always connect; otherwise ask here.
            if ((o.optBoolean("connect") || o.optBoolean("pair")) && !s.connected && !busyElsewhere(s) && !userPaused) {
                if (s.wantConnect || (reconnectMode == RECONNECT_AUTO && paired.autoConnect)) connectDevice(ip)
                else { s.returnAskRaised = false; raiseReturnAsk(s, paired, nowMs) }
            }
        } else if (o.optBoolean("pair") && !s.connected) {
            // Someone pressed pair on the PC. Nothing goes there until this phone's user agrees.
            if (s.wantConnect) pairAndConnect(ip, null) else pairAsk = PairAsk(ip, name, nowMs)
        }
    }

    /** A PC where someone just pressed "pair" for this phone; the screen asks and clears it. */
    class PairAsk(val ip: String, val name: String, val atMs: Long)
    @Volatile var pairAsk: PairAsk? = null

    /**
     * A paired PC (re)appeared. Behaviour by settings (v2.1):
     * - userPaused or per-device auto-connect OFF: nothing.
     * - short dropout (<60 s) or first sighting this run: silent auto-resume.
     * - mode 总是自动: auto-connect.
     * - mode 从不自动: nothing (the card offers manual 连接).
     * - mode 每次询问 + long absence (>=10 min): raise the return prompt
     *   (in-app banner in foreground, notification with actions in background).
     * - mode 每次询问 + medium absence (60 s..10 min): auto-connect.
     */
    private fun onDeviceReappeared(s: Session, paired: PairedDevice, absentForMs: Long, nowMs: Long) {
        if (userPaused) return
        if (!paired.autoConnect || s.autoPaused) return
        if (s.connected || s.wantConnect || busyElsewhere(s)) return
        if (s.heldOff && absentForMs <= SHORT_DROPOUT_MS) return
        s.heldOff = false
        when {
            absentForMs <= SHORT_DROPOUT_MS -> { s.autoInitiated = true; s.wantConnect = true }
            reconnectMode == RECONNECT_AUTO -> { s.autoInitiated = true; s.wantConnect = true }
            reconnectMode == RECONNECT_NEVER -> { /* manual only */ }
            absentForMs >= LONG_ABSENCE_MS -> if (!s.returnAskDismissed) raiseReturnAsk(s, paired, nowMs)
            else -> { s.autoInitiated = true; s.wantConnect = true }
        }
    }

    /** The same PC is already on, or being joined, at another of its addresses. */
    private fun busyElsewhere(s: Session): Boolean =
        s.deviceId != null && sessions.values.any { it !== s && it.deviceId == s.deviceId && (it.connected || it.wantConnect) }

    private fun raiseReturnAsk(s: Session, paired: PairedDevice, nowMs: Long) {
        if (s.returnAskRaised) return
        s.returnAskRaised = true
        pendingReturnAsk = ReturnAsk(paired.deviceId, s.ip, paired.displayName, nowMs)
        Log.i(TAG, "return ask raised for ${paired.displayName} (${s.ip})")
        if (!uiInForeground && notificationsEnabled) postReturnAskNotification(paired.displayName)
    }

    private fun postReturnAskNotification(name: String) {
        try {
            val ctx = appContext ?: return
            val nm = ctx.getSystemService(Context.NOTIFICATION_SERVICE) as android.app.NotificationManager
            if (Build.VERSION.SDK_INT >= 26) {
                nm.createNotificationChannel(
                    android.app.NotificationChannel("airbridge_ask", str(R.string.notif_channel_return_ask), android.app.NotificationManager.IMPORTANCE_DEFAULT)
                )
            }
            val openIntent = android.content.Intent(ctx, MainActivity::class.java)
            val openPi = android.app.PendingIntent.getActivity(
                ctx, 3, openIntent,
                android.app.PendingIntent.FLAG_UPDATE_CURRENT or android.app.PendingIntent.FLAG_IMMUTABLE
            )
            fun actionPi(action: String, req: Int): android.app.PendingIntent {
                val i = android.content.Intent(ctx, BridgeService::class.java).setAction(action)
                return if (Build.VERSION.SDK_INT >= 26)
                    android.app.PendingIntent.getForegroundService(ctx, req, i, android.app.PendingIntent.FLAG_UPDATE_CURRENT or android.app.PendingIntent.FLAG_IMMUTABLE)
                else
                    android.app.PendingIntent.getService(ctx, req, i, android.app.PendingIntent.FLAG_UPDATE_CURRENT or android.app.PendingIntent.FLAG_IMMUTABLE)
            }
            val n = android.app.Notification.Builder(ctx, "airbridge_ask")
                .setContentTitle(str(R.string.app_name))
                .setContentText(str(R.string.return_ask_text, name))
                .setSmallIcon(android.R.drawable.stat_sys_speakerphone)
                .setContentIntent(openPi)
                .addAction(android.app.Notification.Action.Builder(null, str(R.string.action_connect), actionPi(BridgeService.ACTION_RETURN_CONNECT, 31)).build())
                .addAction(android.app.Notification.Action.Builder(null, str(R.string.action_ignore), actionPi(BridgeService.ACTION_RETURN_IGNORE, 32)).build())
                .setAutoCancel(true)
                .build()
            nm.notify(3, n)
        } catch (e: Exception) {
            Log.w(TAG, "return-ask notification failed: ${e.message}")
        }
    }

    /** Cancel the return-ask notification (user decided in-app). */
    fun clearReturnAskNotification() {
        try {
            val ctx = appContext ?: return
            val nm = ctx.getSystemService(Context.NOTIFICATION_SERVICE) as android.app.NotificationManager
            nm.cancel(3)
        } catch (_: Exception) {}
    }

    /** Learn the PC's version from any of HELLO_ACK / BEACON / DISCOVER_RESP. Both ends fit
     *  together when the first two numbers agree (Protocol.cs, SameLine); the card and a dialog
     *  say so when they do not. */
    private fun updateVersionInfo(s: Session, o: JSONObject) {
        val av = o.optString("appVersion")
        if (av.isNotEmpty()) s.pcAppVersion = av
        val pv = o.optInt("protoVersion", -1)
        if (pv > 0) s.pcProtoVersion = pv
        fun majorMinor(v: String): Pair<Int, Int> {
            val parts = v.split(".")
            return (parts.getOrNull(0)?.toIntOrNull() ?: 0) to (parts.getOrNull(1)?.toIntOrNull() ?: 0)
        }
        s.versionMismatch =
            (s.pcProtoVersion > 0 && s.pcProtoVersion != Protocol.PROTO_VERSION) ||
            (s.pcAppVersion.isNotEmpty() && majorMinor(s.pcAppVersion) != majorMinor(UpdateChecker.APP_VERSION))
    }

    private fun onHelloAck(s: Session, channel: SecureChannel, o: JSONObject) {
        val deviceId = o.optString("deviceId")
        if (deviceId.isNotEmpty()) {
            s.deviceId = deviceId
            if (pendingReturnAsk?.deviceId == deviceId) pendingReturnAsk = null // answered by connecting
            // One session per PC: on cable and Wi-Fi at once, it answers from both addresses.
            for (other in sessions.values) if (other !== s && other.deviceId == deviceId) {
                if (cameraOwner === other) stopCameraRelay()
                other.connected = false; other.wantConnect = false; other.reResolving = false
                other.pendingPairToken = null; other.pendingVerifyCode = null; other.pendingPairCode = null; other.agreed = null
                other.resetJitterBuffer()
            }
        }
        val name = o.optString("name")
        if (name.isNotEmpty()) s.name = name
        val os = o.optString("os")
        if (os.isNotEmpty()) s.os = os
        updateVersionInfo(s, o)
        // camera-relay capability of this PC (wave 4): video is enabled
        // for a session only when BOTH ends advertised "video1".
        val capsArr = o.optJSONArray("caps")
        if (capsArr != null) {
            val caps = HashSet<String>()
            for (i in 0 until capsArr.length()) capsArr.optString(i).takeIf { it.isNotEmpty() }?.let { caps.add(it) }
            s.pcCaps = caps
            // a PC that (re)connected mid-stream and wants video gets the
            // config for the already-running relay right away.
            if (s.videoWanted && cameraRelayActive) sendVideoConfigTo(s)
        }
        s.pcMic = ""; s.pcSpeaker = ""
        if (o.optBoolean("pair") && deviceId.isNotEmpty()) {
            // Both ends worked this out for themselves; it was never sent.
            val key = channel.pairKey
            val scanned = s.qrToken != null // and acceptAck has seen the PC's proof that the code was its own
            when {
                registry[deviceId]?.token == key -> Unit // the same answer once more
                scanned || s.agreed === channel -> remember(s, key, scanned || s.autoConnectWhenPaired)
                else -> { // a PC up to 3.2.0: the digits are compared now
                    s.pendingPairToken = key; s.pendingVerifyCode = channel.verifyCode
                    trace("COMPARE_CODES target=${s.ip} (older PC)")
                }
            }
            if (codeSearch != null) { codeSearchFound = true; codeSearch = null }
        } else { s.pendingPairToken = null; s.pendingVerifyCode = null }
        s.qrToken = null
    }

    // ---------------- camera sharing ----------------
    // One rule: the camera opens only after a tap on this phone. Either a PC
    // asks ("request") and the user allows it, or the user picks the PC here
    // ("offer") and that PC answers with its request.
    // ConsentCamera captures; this section owns the wire. Frames wait in a
    // bounded queue for their own sender thread, so video can never block
    // the audio path. Under pressure video frames are dropped, never audio.

    /** The camera is on, or being opened. */
    @Volatile var cameraRelayActive = false
        private set
    /** Pictures are leaving the phone. */
    @Volatile var cameraStreaming = false
        private set
    @Volatile var cameraPcName = ""
        private set
    /** The camera to pick in other apps on that PC. With several phones each has its own. */
    val cameraNameOnPc: String get() = cameraOwner?.cameraNameThere ?: CAMERA_ON_PC
    private const val CAMERA_ON_PC = "LisTalkCam"
    /** Why sharing last ended or did not start: a string resource, so it follows the language. */
    @Volatile var cameraNote: Int? = null
        private set
    /** The newest frame as sent, for the picture on the camera card. */
    class CameraPreview(val jpeg: ByteArray, val turn: Int, val front: Boolean)
    @Volatile var cameraPreview: CameraPreview? = null
        private set
    @Volatile private var cameraRelay: ConsentCamera? = null
    @Volatile private var cameraOwner: Session? = null
    @Volatile private var approvedRequest: String = ""
    @Volatile private var videoConfigJson: String? = null

    private class VideoFrame(val jpeg: ByteArray, val captureUs: Long, val request: String)

    private val videoTxQueue = java.util.concurrent.ArrayBlockingQueue<VideoFrame>(3)
    /** No more picture than the network carries, or none arrives whole and the sound suffers too. */
    private val videoPace = VideoPace(ConsentCamera.FRAME_BUDGET)
    private fun paceMs() = android.os.SystemClock.elapsedRealtime()
    /** The camera is on, but the PC says that none of its pictures arrives. */
    val cameraStuck: Boolean get() = cameraStreaming && videoPace.stuck(paceMs())
    private var videoTxThread: Thread? = null
    @Volatile private var videoFrameId = 0
    @Volatile private var videoTxSeq = 0

    // counters (in-app diagnostics + bench verification via logcat)
    @Volatile var videoFramesEncoded = 0L
        private set
    @Volatile var videoFramesPacketized = 0L
        private set
    @Volatile var videoPacketsSent = 0L
        private set
    @Volatile var videoDroppedQueue = 0L
        private set
    @Volatile var videoDroppedNoTarget = 0L
        private set

    val videoStatsText: String
        get() = "encoded=$videoFramesEncoded packetized=$videoFramesPacketized sentPkts=$videoPacketsSent " +
            "droppedQueue=$videoDroppedQueue droppedNoTarget=$videoDroppedNoTarget active=$cameraRelayActive"

    data class CameraTarget(val ip: String, val id: String, val request: String, val name: String)

    private fun cameraTarget(s: Session): CameraTarget? = s.deviceId?.let {
        CameraTarget(s.ip, it, s.cameraRequestId, pairedFor(s)?.displayName ?: s.name)
    }

    // Not affected by a dropout of up to 5 s, after which the session itself ends. A PC that
    // turns up at another address meanwhile gets a new session, which has no camera.
    private fun cameraCapable(s: Session): Boolean =
        running && s.connected && !userPaused && registry.containsKey(s.deviceId ?: "") &&
        Protocol.CAP_CAMERA in s.pcCaps && s.addr?.hostAddress == s.ip

    private fun eligible(s: Session, request: String = s.cameraRequestId): Boolean =
        cameraCapable(s) && request.isNotEmpty() && request == s.cameraRequestId &&
        android.os.SystemClock.elapsedRealtime() - s.cameraRequestMs in 0..8000

    /** PCs asking for the camera and not answered yet. */
    fun cameraRequests(): List<CameraTarget> =
        sessions.values.filter { it !== cameraOwner && eligible(it) }.mapNotNull { cameraTarget(it) }

    /** Connected PCs that can use this phone's camera. */
    fun cameraPcs(): List<CameraTarget> = sessions.values.filter { cameraCapable(it) }.mapNotNull { cameraTarget(it) }

    /** False for an older PC, where sharing has to be started on the PC. */
    fun canOfferCamera(target: CameraTarget): Boolean =
        sessions[target.ip]?.let { Protocol.CAP_CAMERA_OFFER in it.pcCaps || eligible(it) } == true

    private class CameraOffer(val ip: String, val id: String, val untilMs: Long)
    @Volatile private var cameraOffer: CameraOffer? = null
    /** The user picked a PC and it has not answered yet. */
    val cameraOffering: Boolean get() = cameraOffer != null

    /** The user chose this PC here. Its next request is the answer to that
     * tap, so it needs no second one (see handleVideoCtrl). */
    @Synchronized
    fun offerCamera(target: CameraTarget): Boolean {
        val s = sessions[target.ip] ?: return false
        if (!uiInForeground || !cameraCapable(s) || target.id != s.deviceId) return false
        cameraNote = null
        if (eligible(s)) return approveCamera(target.copy(request = s.cameraRequestId)) // it was already asking
        val offer = CameraOffer(s.ip, target.id, android.os.SystemClock.elapsedRealtime() + 6000)
        cameraOffer = offer
        val payload = JSONObject().put("action", "offer").toString().toByteArray(Charsets.UTF_8)
        val t = Thread({
            while (cameraOffer === offer && android.os.SystemClock.elapsedRealtime() < offer.untilMs) {
                s.addr?.let { sendTo(Protocol.TYPE_VIDEO_CTRL, payload, it) }
                try { Thread.sleep(500) } catch (_: InterruptedException) { break }
            }
            synchronized(this@AudioEngine) {
                if (cameraOffer === offer) { cameraOffer = null; cameraNote = R.string.camera_note_no_answer }
            }
        }, "camera-offer")
        t.isDaemon = true
        t.start()
        return true
    }

    /** Only the foreground screen may call this, from a tap. */
    @Synchronized
    fun approveCamera(target: CameraTarget): Boolean {
        val s = sessions[target.ip] ?: return false
        val ctx = appContext ?: return false
        if (cameraOwner === s && approvedRequest == target.request) return true
        if (!uiInForeground || !eligible(s, target.request) || target.id != s.deviceId ||
            ctx.checkSelfPermission(android.Manifest.permission.CAMERA) != android.content.pm.PackageManager.PERMISSION_GRANTED) return false
        stopCameraRelay("moved")
        cameraOwner = s; approvedRequest = target.request; s.videoWanted = true; cameraRelayActive = true
        cameraPcName = target.name; cameraNote = null; videoFrameId = 0
        videoPace.reset(Protocol.CAP_CAMERA_GOT in s.pcCaps)
        val relay = newCamera(ctx, s, target.request)
        cameraRelay = relay; refreshServiceForeground(); ensureVideoTxThread(); relay.start()
        return true
    }

    /** "No" to a PC's request. */
    @Synchronized
    fun declineCamera(target: CameraTarget, reason: String = "declined") {
        val s = sessions[target.ip] ?: return
        if (cameraOwner !== s && s.cameraRequestId == target.request) endCameraRequest(s, reason)
    }

    /** The user switched it off, or left the app where it cannot go on: also gives up an unanswered offer. */
    @Synchronized
    fun endCameraShare(reason: String? = null) {
        if (cameraRelayActive || cameraOffer != null) cameraNote = if (reason == "left_app") R.string.camera_note_left else null
        cameraOffer = null
        stopCameraRelay(reason)
    }

    /** Lens or quality changed. Same PC, same consent, another camera. */
    @Synchronized
    fun restartCamera() {
        val s = cameraOwner ?: return
        val old = cameraRelay ?: return
        val next = newCamera(appContext ?: return, s, approvedRequest)
        cameraRelay = next
        cameraStreaming = false; cameraPreview = null; videoConfigJson = null; videoTxQueue.clear()
        old.stop { next.start() } // most phones cannot hold both cameras at once
    }

    private fun newCamera(ctx: Context, s: Session, request: String): ConsentCamera {
        val prefs = AppSettings.prefs(ctx)
        var self: ConsentCamera? = null
        var turn = 0
        val front = prefs.getBoolean(AppSettings.KEY_CAMERA_FRONT, false)
        fun current() = cameraRelay === self && cameraOwner === s && approvedRequest == request
        val camera = ConsentCamera(ctx, front, prefs.getBoolean(AppSettings.KEY_CAMERA_HD, true), object : ConsentCamera.Listener {
            override fun onConfig(config: JSONObject) {
                synchronized(this@AudioEngine) {
                    if (!current() || !eligible(s, request)) return
                    turn = config.optInt("rotation")
                    videoConfigJson = config.put("request", request).toString()
                    sendVideoConfigTo(s); sendVideoState(s, true, request)
                }
            }
            override fun ready(): Boolean {
                self?.frameBudget = videoPace.budget
                return videoTxQueue.isEmpty() && videoPace.ready(paceMs())
            }
            override fun onFrame(jpeg: ByteArray, captureUs: Long) {
                if (!current() || !eligible(s, request)) return
                videoFramesEncoded++
                cameraPreview = CameraPreview(jpeg, turn, front)
                cameraStreaming = true
                if (!videoTxQueue.offer(VideoFrame(jpeg, captureUs, request))) videoDroppedQueue++
            }
            override fun onError(reason: String) {
                synchronized(this@AudioEngine) {
                    if (!current()) return
                    stopCameraRelay(reason)
                    cameraNote = when (reason) {
                        ConsentCamera.IN_USE -> R.string.camera_note_in_use
                        ConsentCamera.NONE -> R.string.camera_note_none
                        else -> R.string.camera_note_error
                    }
                }
            }
        })
        self = camera
        return camera
    }

    @Synchronized
    fun stopCameraRelay(reason: String? = null) {
        val s = cameraOwner
        val relay = cameraRelay
        cameraOwner = null; cameraRelay = null; cameraRelayActive = false; approvedRequest = ""
        cameraStreaming = false; cameraPreview = null
        if (s != null) { s.videoWanted = false; endCameraRequest(s, reason) }
        videoConfigJson = null; videoTxQueue.clear()
        if (relay != null) { relay.stop(); refreshServiceForeground() }
    }

    /** Close a request for good. The PC repeats it until our answer arrives,
     * and a repeat must neither prompt again nor reopen the camera. */
    private fun endCameraRequest(s: Session, reason: String?) {
        if (s.cameraRequestId.isEmpty()) return
        s.cameraEndedId = s.cameraRequestId; s.cameraEndedReason = reason
        s.cameraRequestId = ""
        sendVideoState(s, false, s.cameraEndedId, reason)
        clearCameraAskNotification()
    }

    private fun ensureVideoTxThread() {
        if (videoTxThread?.isAlive == true) return
        val t = Thread({
            var lastLogMs = 0L
            while (running) {
                val frame = try {
                    videoTxQueue.poll(100, java.util.concurrent.TimeUnit.MILLISECONDS)
                } catch (_: InterruptedException) {
                    null
                }
                if (frame == null) {
                    if (!running) break
                    synchronized(this@AudioEngine) {
                        if (cameraOwner?.let { !eligible(it, approvedRequest) } == true) {
                            stopCameraRelay(); cameraNote = R.string.camera_note_lost
                        }
                    }
                    continue
                }
                val payloads = try {
                    VideoPackets.splitPayloads(videoFrameId, frame.jpeg, true, VideoPackets.CODEC_JPEG, 32)
                } catch (_: Exception) {
                    continue
                }
                videoFrameId++
                videoFramesPacketized++
                val targets = listOfNotNull(cameraOwner).filter { it.videoWanted && frame.request == approvedRequest && eligible(it,frame.request) }
                val now = System.currentTimeMillis()
                if (now - lastLogMs >= 2000) {
                    lastLogMs = now
                    Log.i(TAG, "VideoRelay $videoStatsText targets=${targets.size} budget=${videoPace.budget}; ${videoPace.timing}")
                }
                if (targets.isEmpty()) {
                    videoDroppedNoTarget++
                    continue
                }
                var seq = videoTxSeq
                val startMs = paceMs(); val startNs = System.nanoTime(); var pausedNs = 0L
                for ((i, payload) in payloads.withIndex()) {
                    // 12 packets a millisecond: a whole picture at once overruns Wi-Fi queues, and one lost part costs the picture.
                    val at = System.nanoTime()
                    if (i % 12 == 0 && at - startNs < i / 12 * 1_000_000L) {
                        try { Thread.sleep(1) } catch (_: InterruptedException) {}
                        pausedNs += System.nanoTime() - at
                    }
                    if (i == payloads.lastIndex) videoPace.sent(videoFrameId - 1, frame.jpeg.size, startMs, pausedNs / 1_000_000L, paceMs())
                    for (s in targets) {
                        // flags = 0: the header's codec/rate bits are an
                        // audio concept; video types don't use them.
                        if (s !== cameraOwner || frame.request != approvedRequest || !eligible(s,frame.request)) break
                        val dest=s.addr ?: break
                        sendTo(Protocol.TYPE_VIDEO_DATA, frame.request.toByteArray(Charsets.US_ASCII) + payload, dest, seq = seq, tsUs = frame.captureUs, flags = 0)
                        videoPacketsSent++
                    }
                    seq++
                }
                videoTxSeq = seq
            }
        }, "sr-video-tx")
        t.isDaemon = true
        videoTxThread = t
        t.start()
    }

    private fun sendVideoConfigTo(s: Session) {
        val addr = s.addr ?: return
        val json = videoConfigJson ?: return
        // plan §B.2: the config is small and priceless (nothing decodes
        // without the CSD) — send it 3x against UDP loss.
        repeat(3) { sendTo(Protocol.TYPE_VIDEO_CONFIG, json.toByteArray(Charsets.UTF_8), addr) }
    }

    private fun sendVideoState(s: Session, streaming: Boolean, request: String, reason: String? = null) {
        val addr = s.addr ?: return
        val json = JSONObject().put("action", "state").put("streaming", streaming).put("request", request)
        if (reason != null) json.put("reason", reason)
        sendTo(Protocol.TYPE_VIDEO_CTRL, json.toString().toByteArray(Charsets.UTF_8), addr)
    }

    @Synchronized private fun handleVideoCtrl(s: Session, json: String) {
        if (!s.connected || s.pendingPairToken != null || !registry.containsKey(s.deviceId ?: "") || Protocol.CAP_CAMERA !in s.pcCaps) return
        val o=try { JSONObject(json) } catch (_:Exception){ return }
        val req=o.optString("request"); if (!req.matches(Regex("[a-fA-F0-9]{32}"))) return
        when(o.optString("action")){
            "request" -> {
                if (req == s.cameraEndedId) { sendVideoState(s, false, req, s.cameraEndedReason); return }
                if(cameraOwner===s && approvedRequest!=req) stopCameraRelay()
                val first=s.cameraRequestId!=req
                s.cameraRequestId=req; s.cameraRequestMs=android.os.SystemClock.elapsedRealtime()
                s.cameraNameThere = o.optString("camera").takeIf { it.matches(Regex("LisTalkCam \\d")) } ?: CAMERA_ON_PC
                if (cameraOwner === s) { if (videoConfigJson != null) sendVideoConfigTo(s); return }
                // A request alone is only an invitation: it takes a tap to open the camera.
                // The one exception is the answer to a tap made here a moment ago.
                val offer = cameraOffer
                if (offer != null && offer.ip == s.ip && offer.id == s.deviceId) {
                    cameraOffer = null
                    if (cameraTarget(s)?.let { approveCamera(it) } == true) return
                }
                if (first) sendVideoState(s, false, req, "awaiting_phone_approval")
                if (!uiInForeground && notificationsEnabled) postCameraAskNotification(pairedFor(s)?.displayName ?: s.name)
            }
            "got" -> if (cameraOwner === s && req == approvedRequest)
                videoPace.got(o.optInt("picture", -1), o.optInt("lost"), o.optLong("tookMs"), paceMs())
            "stop" -> if(req==s.cameraRequestId){
                if (cameraOwner === s) { stopCameraRelay(); cameraNote = R.string.camera_note_pc_closed }
                s.cameraRequestId=""
                clearCameraAskNotification()
            }
        }
    }

    /** A PC is asking while the app is in the background. Reposted with every
     * repeat of the request, so it disappears by itself once the PC gives up. */
    private fun postCameraAskNotification(name: String) {
        try {
            val ctx = appContext ?: return
            val nm = ctx.getSystemService(Context.NOTIFICATION_SERVICE) as android.app.NotificationManager
            nm.createNotificationChannel(android.app.NotificationChannel(
                "listalk_camera", str(R.string.notif_channel_camera), android.app.NotificationManager.IMPORTANCE_HIGH))
            val open = android.app.PendingIntent.getActivity(
                ctx, 4, android.content.Intent(ctx, MainActivity::class.java),
                android.app.PendingIntent.FLAG_UPDATE_CURRENT or android.app.PendingIntent.FLAG_IMMUTABLE)
            nm.notify(4, android.app.Notification.Builder(ctx, "listalk_camera")
                .setContentTitle(str(R.string.app_name))
                .setContentText(str(R.string.camera_ask_notif, name))
                .setSmallIcon(android.R.drawable.ic_menu_camera)
                .setContentIntent(open)
                .setOnlyAlertOnce(true)
                .setTimeoutAfter(8000)
                .setAutoCancel(true)
                .build())
        } catch (e: Exception) {
            Log.w(TAG, "camera notification failed: ${e.message}")
        }
    }
    fun clearCameraAskNotification() {
        try {
            (appContext?.getSystemService(Context.NOTIFICATION_SERVICE) as? android.app.NotificationManager)?.cancel(4)
        } catch (_: Exception) {}
    }

    /** Ask BridgeService to re-post its foreground notification.
     * Two readers state-drive the re-post: Android 14 requires the
     * camera FGS type while the camera relay is live (it reads
     * [cameraRelayActive]), and the notification text reflects the
     * per-direction pause state (board item #3: call-paused uplink,
     * focus-paused downlink). A no-op while the service isn't
     * running — in Activity-bound mode the app is in the foreground,
     * where camera access needs no FGS type. */
    private fun refreshServiceForeground() {
        if (!BridgeService.isRunning) return
        val ctx = appContext ?: return
        try {
            ctx.startService(android.content.Intent(ctx, BridgeService::class.java).setAction(BridgeService.ACTION_REFRESH_FG))
        } catch (_: Exception) {}
    }

    // ---- auto-connect event (§5: quiet banner in-app, silent notification in background) ----
    @Volatile var uiInForeground = false
    @Volatile var lastAutoEventText: String = ""
    @Volatile var lastAutoEventAtMs = 0L
    @Volatile var lastAutoEventIps: List<String> = emptyList()

    private fun onAutoConnected(s: Session) {
        val now = System.currentTimeMillis()
        val recent = sessions.values.filter { it.justAutoConnectedMs > 0 && now - it.justAutoConnectedMs < 4000 }
        val names = recent.map { pairedFor(it)?.displayName ?: it.name }
        lastAutoEventText = if (names.size > 1) {
            str(R.string.auto_event_multi, names.size, names.joinToString(str(R.string.list_separator)))
        } else {
            str(R.string.auto_event_single, pairedFor(s)?.displayName ?: s.name)
        }
        lastAutoEventIps = recent.map { it.ip }
        lastAutoEventAtMs = now
        if (!uiInForeground && notificationsEnabled) postAutoConnectNotification(lastAutoEventText)
    }

    private fun postAutoConnectNotification(text: String) {
        try {
            val ctx = appContext ?: return
            val nm = ctx.getSystemService(Context.NOTIFICATION_SERVICE) as android.app.NotificationManager
            if (Build.VERSION.SDK_INT >= 26) {
                nm.createNotificationChannel(
                    android.app.NotificationChannel("airbridge_auto", str(R.string.notif_channel_auto), android.app.NotificationManager.IMPORTANCE_LOW)
                )
            }
            val intent = android.content.Intent(ctx, MainActivity::class.java)
            val pi = android.app.PendingIntent.getActivity(
                ctx, 2, intent,
                android.app.PendingIntent.FLAG_UPDATE_CURRENT or android.app.PendingIntent.FLAG_IMMUTABLE
            )
            val n = android.app.Notification.Builder(ctx, "airbridge_auto")
                .setContentTitle(str(R.string.app_name))
                .setContentText(str(R.string.auto_connected_notif_text, text))
                .setSmallIcon(android.R.drawable.stat_sys_speakerphone)
                .setContentIntent(pi)
                .setAutoCancel(true)
                .build()
            nm.notify(2, n)
        } catch (e: Exception) {
            Log.w(TAG, "auto-connect notification failed: ${e.message}")
        }
    }

    private fun onAudioReceived(s: Session, h: Protocol.Header, buf: ByteArray, len: Int) {
        if (s.lastRxSeq >= 0) {
            val gap = h.seq - s.lastRxSeq
            if (gap > 1) { val lost = (gap - 1).toLong(); s.winLost += lost }
        }
        if (s.lastRxSeq < 0 || h.seq > s.lastRxSeq) s.lastRxSeq = h.seq
        val transit = Protocol.nowUs() - h.timestampUs
        if (s.prevTransitUs != Long.MIN_VALUE) {
            val d = abs(transit - s.prevTransitUs).toDouble()
            s.jitterUs += (d - s.jitterUs) / 16.0
        }
        s.prevTransitUs = transit
        s.rxPackets++; s.winRx++
        rxPackets++
        val payload = ByteArray(len - Protocol.HEADER_SIZE)
        System.arraycopy(buf, Protocol.HEADER_SIZE, payload, 0, payload.size)
        s.playout.offer(h.seq, payload)
    }

    private fun popFrame(s: Session): ByteArray? = s.playout.pop(s.jitterBufferMs / 10)

    // ---------------- adaptation / presence loop ----------------

    private fun adaptLoop() {
        var lastDiscoverMs = 0L
        var lastRoutePoll = 0L
        while (running) {
            try { Thread.sleep(1000) } catch (_: Exception) { break }
            if (!running) break
            val nowMs = System.currentTimeMillis()
            val elapsed = android.os.SystemClock.elapsedRealtime()
            if (elapsed - lastRoutePoll >= 5_000L) { lastRoutePoll = elapsed; maybeNetworkChanged() }
            if (!anyConnected) { micLevel *= 0.5f; speakerLevel *= 0.5f }

            // keep discovering (PCs also beacon, but broadcast covers quiet ones)
            if (nowMs - lastDiscoverMs >= 2000) {
                sendDiscoverBroadcast()
                lastDiscoverMs = nowMs
            }

            // cross-subnet unicast sweep (v2.2.3 FB-6): the only
            // discovery channel that crosses routers between subnets
            driveSweep(nowMs)
            probeKnownAddresses(nowMs)

            // periodic paired probing (hardening §5.1): stored-IP
            // attempts are no longer only event-driven — a paired PC
            // that comes online later is retried every ~15 s, with the
            // consent decision still inside onDeviceReappeared.
            if (DiscoveryDiag.ProbeSchedule.isDue(lastPairedProbeMs, nowMs)) {
                lastPairedProbeMs = nowMs
                probePairedStoredIps(nowMs)
            }

            // route-drift watchdog: re-pin if the OEM stack moved the
            // confirmed communication device away from our target.
            confirmOutputRoute()

            // call gate + focus recovery (board item #3): poll the
            // telephony-owned audio mode for the uplink call gate and
            // perform any due bounded focus re-request.
            pollCallAndFocus(nowMs)

            // presence staleness edges (v2.1): a session whose beacons stop
            // becomes "absent" — the absence clock for the re-entry logic.
            for (s in sessions.values) {
                if (s.wasPresent && s.lastBeaconMs > 0L && nowMs - s.lastBeaconMs > PeerDirectory.FRESH_MS) {
                    s.wasPresent = false
                    s.absentSinceMs = s.lastBeaconMs
                    // absence edge (v2.2.3 FB-6): immediately aim a
                    // direct unicast attempt at the stored IP instead of
                    // waiting for a broadcast that may never cross.
                    tryDirectReconnectPaired(nowMs)
                }
            }

            // 6-digit code pairing search: broadcast + unicast fan-out (C3)
            // until a PC answers or the deadline passes
            val searching = codeSearch
            if (searching != null) {
                if (nowMs > codeSearchDeadlineMs) {
                    trace("CODE_SEARCH_TIMEOUT no pairing ACK")
                    codeSearch = null
                } else {
                    searchByCode()
                }
            }

            var anyBad = false
            var allGood = connectedCount > 0
            for (s in sessions.values) {
                s.jitterMs = s.jitterUs / 1000.0
                // window loss every ~2 s
                if (nowMs - s.winStartMs >= 2000) {
                    val total = s.winRx + s.winLost
                    s.lossPct = if (total > 0) s.winLost * 100.0 / total else 0.0
                    s.winRx = 0; s.winLost = 0; s.winStartMs = nowMs
                }
                if (s.connected) {
                    // keepalive
                    val addr = s.addr
                    if (addr != null) {
                        s.pingSeq++
                        sendTo(Protocol.TYPE_PING, soundState(s), addr, seq = s.pingSeq)
                    }
                    // dead-peer detection (v2.2 defect A): >2 s of silence
                    // enters the re-resolving state IMMEDIATELY — burst a
                    // DISCOVER, retarget from any fresher sighting, and let
                    // the status line say 正在重新连接… instead of silently
                    // sending audio into the void. The 5 s drop below then
                    // formally closes the session.
                    if (s.lastRxMs > 0 && nowMs - s.lastRxMs > RecoveryPolicy.DEAD_PEER_MS && !s.reResolving) {
                        s.reResolving = true
                        s.resolvingSinceMs = nowMs
                        sendDiscoverBroadcast()
                        val id = s.deviceId
                        if (id != null) {
                            RecoveryPolicy.retargetIp(peerDirectory.freshIp(id, nowMs), s.ip)
                                ?.let { retargetSession(s, it) }
                        }
                    }
                    if (s.lastRxMs > 0 && nowMs - s.lastRxMs > 5000) {
                        trace("LINK_TIMEOUT target=${s.addr?.hostAddress} idleMs=${nowMs - s.lastRxMs}")
                        if (cameraOwner === s) { stopCameraRelay(); cameraNote = R.string.camera_note_lost }
                        s.cameraRequestId=""
                        s.connected = false
                        s.channel = null
                        reconnectCount++
                        s.resetJitterBuffer()
                        statusText = str(R.string.engine_status_disconnected_reconnecting, s.name)
                    }
                    if (s.lossPct > 5.0 || s.jitterMs > 15.0) anyBad = true
                    if (!(s.lossPct < 1.0 && s.jitterMs < 5.0)) allGood = false
                } else if (s.wantConnect) {
                    // (re)connect while the PC is (recently) present
                    if (s.manualUntilMs > 0L && nowMs >= s.manualUntilMs) {
                        s.manualUntilMs = 0L
                        s.wantConnect = false
                        s.pendingPairCode = null
                        s.pendingPairToken = null
                        s.qrToken = null
                        val compared = s.pendingVerifyCode != null
                        s.pendingVerifyCode = null; s.agreed = null
                        s.notice = if (compared) R.string.pair_not_finished else if (nowMs - s.askedMs < 20_000) R.string.pc_not_confirmed else if (s.pcProtoVersion in 1 until Protocol.PROTO_VERSION) R.string.pc_too_old else R.string.pc_no_answer
                        trace("HELLO_TIMEOUT target=${s.addr?.hostAddress}:${Protocol.PORT} attempts=${s.helloAttempts}; no ACK received")
                        continue
                    }
                    val present = RecoveryPolicy.retryEligible(nowMs, s.lastBeaconMs, s.manualUntilMs)
                    // §5 fuse: an auto-connect episode that fails for 10 s counts
                    // once; 3 failed episodes pause auto-retry until the PC has
                    // been gone >10 s (a fresh appearance resets the fuse).
                    if (s.autoInitiated) {
                        if (!present && nowMs - s.lastBeaconMs > 10000) {
                            s.autoPaused = false
                            s.autoFailEpisodes = 0
                            s.episodeStartMs = 0L
                        }
                        if (s.asking) s.episodeStartMs = 0L // it answers, only not with yes or no yet
                        else if (present) {
                            if (s.episodeStartMs == 0L) s.episodeStartMs = nowMs
                            if (nowMs - s.episodeStartMs > 10000) {
                                s.autoFailEpisodes++
                                s.episodeStartMs = 0L
                                if (s.autoFailEpisodes >= 3) {
                                    s.autoPaused = true
                                    Log.w(TAG, "auto-connect paused for ${s.name} after 3 failed episodes")
                                }
                            }
                        }
                    }
                    if (present && !s.autoPaused) {
                        // re-resolve before every retry (v2.2 defect A): a
                        // fresher sighting for this deviceId wins over the
                        // address this session was born with.
                        // Not while the PC answers right here with its question: elsewhere it would
                        // start over, with other digits.
                        val id = s.deviceId
                        val retargeted = if (id != null && !s.asking) {
                            RecoveryPolicy.retargetIp(peerDirectory.freshIp(id, nowMs), s.ip)
                                ?.let { retargetSession(s, it); true } ?: false
                        } else false
                        // exponential backoff, capped (SessionRecovery.kt)
                        val pause = if (s.asking && s.pendingVerifyCode != null) RecoveryPolicy.COMPARE_RETRY_MS
                            else RecoveryPolicy.helloBackoffMs(s.helloAttempts)
                        if (!retargeted && nowMs - s.lastHelloMs >= pause) sendHello(s)
                    }
                }
            }

            // a peer that vanished entirely is "searching", not "reconnecting"
            for (s in sessions.values) {
                if (!s.connected && s.reResolving && nowMs - maxOf(s.lastRxMs, s.lastBeaconMs) > 10000) {
                    s.reResolving = false
                }
            }

            // isolation verdict (v2.2 defect A): the PC is VISIBLE (fresh
            // beacons) yet repeated HELLOs go unanswered — that is not
            // "not found". Hardening (F13): the status names BOTH causes
            // (router isolation OR the PC's firewall / auto-reconnect
            // setting) — the old text blamed the router alone, which was
            // wrong whenever the PC firewall was at fault. Suppressed
            // while a pairing confirm is pending (the PC may be waiting
            // on us).
            var isolatedName: String? = null
            for (s in sessions.values) {
                if (s.connected || s.asking || s.pendingPairToken != null || codeSearch != null) continue
                val id = s.deviceId ?: continue
                if (s.helloAttempts == 0) continue
                val resolvingFor = if (s.firstHelloAttemptMs > 0) nowMs - s.firstHelloAttemptMs else 0L
                val silence = if (s.lastRxMs > 0) nowMs - s.lastRxMs else Long.MAX_VALUE / 4
                val st = RecoveryPolicy.linkState(silence, peerDirectory.isFresh(id, nowMs), s.helloAttempts, resolvingFor)
                if (st == RecoveryPolicy.LinkState.ISOLATED) {
                    isolatedName = pairedFor(s)?.displayName ?: s.name
                    break
                }
            }

            // global rate adaptation: worst link governs the shared capture rate.
            // HYSTERESIS (defect 2): a negotiated change is applied only at a
            // silence/idle boundary and at most once per 20 s — the device
            // streams themselves are never rebuilt (fixed 48 kHz), so an
            // apply is now just a software resample-factor change, and even
            // that never lands mid-sound.
            if (micLevel < 0.02f && speakerLevel < 0.02f) {
                if (silenceSinceMs == 0L) silenceSinceMs = nowMs
            } else silenceSinceMs = 0L
            val idleBoundary = !anyConnected || (silenceSinceMs > 0L && nowMs - silenceSinceMs >= 1000)
            if (pendingRateCode >= 0 && nowMs - pendingRateSinceMs > 1500 &&
                nowMs - lastRateApplyMs >= 20_000 && idleBoundary) {
                applyRate(pendingRateCode)
                pendingRateCode = -1
            } else if (pendingRateCode < 0 && anyConnected) {
                if (anyBad && currentRateCode < Protocol.RATE_16K) {
                    requestRate(currentRateCode + 1)
                    goodWindows = 0
                } else if (allGood && currentRateCode > Protocol.RATE_48K) {
                    goodWindows++
                    if (goodWindows >= 15) { requestRate(currentRateCode - 1); goodWindows = 0 }
                } else {
                    goodWindows = 0
                }
            }

            // prune dead unpaired sessions (never paired, gone >60 s, not wanted)
            val it = sessions.entries.iterator()
            while (it.hasNext()) {
                val e = it.next()
                val s = e.value
                val paired = s.deviceId != null && registry.containsKey(s.deviceId)
                if (!paired && !s.connected && !s.wantConnect && nowMs - maxOf(s.lastBeaconMs, s.lastRxMs) > 60000) {
                    it.remove()
                }
            }
            // discovery verdict (hardening §5.4): rule-based over the
            // per-channel counters, so "nothing found" says WHY instead
            // of spinning silently. Selection logic is the JVM-proven
            // pure core (DiscoveryDiag.kt); wording lives in strings.xml.
            val diagSnap = diag.snapshot()
            val verdict = DiscoveryDiag.VerdictPolicy.select(
                nowMs = nowMs, startedMs = engineStartedMs,
                totalSent = diagSnap.totalSent, totalReceived = diagSnap.totalReceived,
                hasPaired = registry.isNotEmpty(),
                visibleUnreachable = isolatedName != null,
                anyAutoPaused = sessions.values.any { it.autoPaused },
                // Whoever hears a PC is evidently in the right network.
                onLanNetwork = if (anyConnected || presence.values.any { nowMs - it < PeerDirectory.FRESH_MS }) true else defaultNetworkIsLan(),
                sweepGatedOff = false // the phone sweep has no UI gate (§5.5)
            )
            currentVerdict = verdict
            statusText = when {
                verdict == DiscoveryDiag.Verdict.VISIBLE_UNREACHABLE ->
                    str(R.string.engine_status_isolated, isolatedName ?: "")
                verdict == DiscoveryDiag.Verdict.WRONG_NETWORK ->
                    str(R.string.engine_status_wrong_network)
                verdict == DiscoveryDiag.Verdict.SEND_NO_RECEIVE ->
                    str(R.string.engine_status_send_no_receive)
                sessions.values.any { it.reResolving } -> str(R.string.engine_status_reconnecting)
                connectedCount > 0 -> pcsConnected(connectedCount)
                verdict == DiscoveryDiag.Verdict.AUTO_PAUSED ->
                    str(R.string.engine_status_auto_paused)
                sessions.values.any { it.wantConnect } -> str(R.string.engine_status_connecting)
                else -> str(R.string.status_searching_pc)
            }
        }
    }

    private fun requestRate(rateCode: Int) {
        pendingRateCode = rateCode
        pendingRateSinceMs = System.currentTimeMillis()
        val f = Protocol.flags(Protocol.CODEC_PCM16, rateCode)
        for (s in sessions.values) {
            if (s.connected) s.addr?.let { sendTo(Protocol.TYPE_RATE_REQ, ByteArray(0), it, flags = f) }
        }
    }

    private fun applyRate(rateCode: Int) {
        if (rateCode == currentRateCode) return
        currentRateCode = rateCode
        lastRateApplyMs = System.currentTimeMillis()
        loopGuard.reset()     // guard history is in samples at the old rate
        for (s in sessions.values) {
            s.lastRxSeq = -1
            s.prevTransitUs = Long.MIN_VALUE
            s.resetJitterBuffer()
        }
    }

    // ---------------- capture: phone mic -> ALL connected PCs (fan-out) ----------------

    private fun buildRecorder(): Boolean {
        releaseRecorder()
        val wanted = sampleRateHz
        // Mic mode is resolved ONCE here (session boundary — defect 2
        // fixed-config rule): 语音通话 = VOICE_COMMUNICATION + platform fx;
        // 高清拾音 = VOICE_RECOGNITION (UNPROCESSED fallback) + our echo
        // chain only; 自动 picks by the current output device.
        val hd = effectiveMicHd()
        val sources = if (hd) intArrayOf(
            MediaRecorder.AudioSource.VOICE_RECOGNITION,
            MediaRecorder.AudioSource.UNPROCESSED,
            MediaRecorder.AudioSource.VOICE_COMMUNICATION
        ) else intArrayOf(
            MediaRecorder.AudioSource.VOICE_COMMUNICATION,
            MediaRecorder.AudioSource.VOICE_RECOGNITION
        )
        // Device rate is FIXED at 48 kHz for the whole session (research
        // note §5.1.3): negotiated-rate changes are absorbed by the
        // software downsample factor in captureLoop, the AudioRecord is
        // never rebuilt mid-session (defect 2).
        for (source in sources) {
            for (rate in intArrayOf(48000, wanted)) {
                try {
                    val minBuf = AudioRecord.getMinBufferSize(rate, AudioFormat.CHANNEL_IN_MONO, AudioFormat.ENCODING_PCM_16BIT)
                    if (minBuf <= 0) continue
                    val rec = AudioRecord.Builder()
                        .setAudioSource(source)
                        .setAudioFormat(AudioFormat.Builder()
                            .setEncoding(AudioFormat.ENCODING_PCM_16BIT)
                            .setSampleRate(rate)
                            .setChannelMask(AudioFormat.CHANNEL_IN_MONO).build())
                        .setBufferSizeInBytes(maxOf(minBuf, Protocol.frameSamples(Protocol.rateCodeForHz(rate)) * 2 * 4))
                        .build()
                    if (rec.state != AudioRecord.STATE_INITIALIZED) { rec.release(); continue }
                    builtMicHd = hd && source != MediaRecorder.AudioSource.VOICE_COMMUNICATION
                    builtMicSource = source
                    attachEffects(rec.audioSessionId)
                    rec.startRecording()
                    recorder = rec
                    recorderRateHz = rate
                    if (micChain.block != rate / 100) micChain = EchoProcessor(rate)
                    // Point the mic array at the user where supported (API 29+).
                    if (Build.VERSION.SDK_INT >= 29) {
                        try { rec.setPreferredMicrophoneDirection(AudioRecord.MIC_DIRECTION_TOWARDS_USER) } catch (_: Exception) {}
                    }
                    applyInputDevice() // main-mic / headset-mic preference
                    Log.i(TAG, "recorder built: source=$source rate=$rate hd=$builtMicHd routed=${try { rec.routedDevice?.productName } catch (_: Exception) { null }}")
                    return true
                } catch (e: Exception) {
                    Log.w(TAG, "recorder src=$source @${rate}Hz failed: ${e.message}")
                }
            }
        }
        return false
    }

    private fun attachEffects(sessionId: Int) {
        releaseEffects()
        fxAecActive = false
        if (builtMicHd) return // HD: the plain microphone and only our own processing
        // The phone's own echo canceller may help and does no harm in front of ours. Its noise
        // suppressor and gain control would: they change the sound from moment to moment, which
        // hides the echo from the filter. Both are done after the echo removal instead.
        try {
            if (AcousticEchoCanceler.isAvailable())
                AcousticEchoCanceler.create(sessionId)?.let { it.enabled = echoSuppressionEnabled; fx.add(it); fxAecActive = it.enabled }
        } catch (_: Exception) {}
        try { if (NoiseSuppressor.isAvailable()) NoiseSuppressor.create(sessionId)?.let { it.enabled = false; fx.add(it) } } catch (_: Exception) {}
        try { if (AutomaticGainControl.isAvailable()) AutomaticGainControl.create(sessionId)?.let { it.enabled = false; fx.add(it) } } catch (_: Exception) {}
        Log.i(TAG, "audiofx: AEC=$fxAecActive")
    }

    private fun releaseEffects() { for (e in fx) try { e.release() } catch (_: Exception) {}; fx.clear() }
    private fun releaseRecorder() { try { recorder?.stop() } catch (_: Exception) {}; try { recorder?.release() } catch (_: Exception) {}; recorder = null; releaseEffects() }

    private fun captureLoop() {
        realtime()
        var block = ShortArray(480)
        var step = RateStep(1); var stepBy = 1
        while (running) {
            val targets = sessions.values.filter { it.connected && effectiveMicSend(it) }
            if (targets.isEmpty()) { Thread.sleep(15); continue }
            if (recorder == null) {
                if (!buildRecorder()) { captureSilenced = true; Thread.sleep(300); continue }
                captureSilenced = false
                recorderBuiltRate = currentRateCode
                captureWatchdog.onRecorderStarted(System.currentTimeMillis())
                // Starting the record stream is one of the events that
                // makes OEM stacks reset the communication device
                // (research note §1.2): re-pin OUR route afterwards.
                applyOutputRoute()
            }
            val rec = recorder ?: continue
            // Silenced-recorder poll (board item #3): ~1/s, matched by
            // audio session id — see refreshCaptureSilenced.
            val silencePollNowMs = System.currentTimeMillis()
            if (silencePollNowMs - lastSilencePollMs >= 1000) {
                lastSilencePollMs = silencePollNowMs
                refreshCaptureSilenced(rec)
            }
            val rateCode = currentRateCode
            val need = recorderRateHz / 100 // 10 ms as the hardware delivers them
            if (block.size != need) block = ShortArray(need)
            var filled = 0
            var readFailed = false
            while (filled < need && running) {
                val n = try { rec.read(block, filled, need - filled) } catch (_: Exception) { -1 }
                if (n <= 0) { readFailed = true; break }
                filled += n
            }
            if (filled < need) {
                // Read failure (board item #3): the pre-#3 loop broke
                // out and retried the SAME dead recorder forever — the
                // rebuild branch above was unreachable from a read
                // error. Failures now go through the watchdog: on its
                // verdict (streak + rate limit), or when the recorder
                // reports itself stopped, release the recorder so the
                // null branch rebuilds it. The sleep keeps a
                // permanently broken stack from hot-spinning meanwhile.
                if (readFailed) {
                    val stopped = try {
                        rec.recordingState == android.media.AudioRecord.RECORDSTATE_STOPPED
                    } catch (_: Exception) { false }
                    if (captureWatchdog.onReadError(System.currentTimeMillis(), recorderStopped = stopped)) {
                        Log.e(TAG, "capture read failing (recorderStopped=$stopped); rebuilding recorder")
                        noteCaptureFault(str(R.string.capture_fault_rebuilt))
                        captureRebuilds++
                        releaseRecorder()
                    }
                    Thread.sleep(50)
                }
                continue
            }
            captureWatchdog.onReadSuccess()
            // Echo, noise and level at the hardware's rate; only then down to what the network carries.
            // A change of that rate therefore costs the echo filter nothing.
            val procNowMs = System.currentTimeMillis()
            val chain = micChain
            chain.processCapture(block, echoSuppressionEnabled, quieter = nsMode == 0)
            if (!builtMicHd || micSensitivity == 1) micLevelling.apply(block, chain.voice, strong = micSensitivity == 1)
            val factor = maxOf(1, recorderRateHz / Protocol.rateHz(rateCode))
            if (factor != stepBy) { step = RateStep(factor); stepBy = factor }
            val frame = step.down(block)
            val frameSamples = frame.size
            val payload = ByteArray(frameSamples * 2)
            var sumSq = 0.0
            var peak = 0
            for (i in frame.indices) {
                payload[i * 2] = (frame[i].toInt() and 0xFF).toByte()
                payload[i * 2 + 1] = ((frame[i].toInt() shr 8) and 0xFF).toByte()
                sumSq += frame[i].toDouble() * frame[i].toDouble()
                val a = kotlin.math.abs(frame[i].toInt())
                if (a > peak) peak = a
            }
            val rms = kotlin.math.sqrt(sumSq / frameSamples) / 32768.0
            val lvl = (rms * 3.0).toFloat().coerceIn(0f, 1f)
            micLevel = maxOf(lvl, micLevel * 0.72f)
            // Capture watchdog (board item #3): sustained near-zero
            // frames mean the recorder was silenced by another capture
            // or died quietly — rebuild it (bounded by the watchdog).
            // Frames are inhibited while the platform reports us
            // silenced or a call owns the mic: explained silence.
            if (captureWatchdog.onFrame(peak / 32768f, procNowMs, inhibited = captureSilenced || focusPolicy.inCall)) {
                Log.e(TAG, "capture silent too long (platformSilenced=$captureSilenced); rebuilding recorder")
                // Nothing on screen: a quiet room looks just like this, and nothing is wrong there.
                captureRebuilds++
                releaseRecorder()
                continue
            }
            // Call gate (§3.6, board item #3): while a real telephony
            // call is up the capture chain keeps running locally, but
            // NOTHING is sent — call audio must never leak to the PCs.
            // Media audio-focus events no longer gate this path at all.
            // The loop-guard history is likewise fed only with frames
            // actually sent.
            if (!focusPolicy.uplinkPaused) {
                // Loop-guard history: the exact samples about to be sent.
                loopGuard.pushSentMic(frame)
                // fan-out: same frame, per-session sequence numbers
                for (s in targets) {
                    val addr = s.addr ?: continue
                    s.txSeq++
                    txPackets++
                    sendTo(Protocol.TYPE_AUDIO, payload, addr, seq = s.txSeq, flags = Protocol.flags(Protocol.CODEC_PCM16, rateCode))
                }
            }
        }
        releaseRecorder()
    }

    // ---------------- playout: mix ALL PCs -> phone speaker ----------------

    private fun buildTrack(): Boolean {
        releaseTrack()
        val wanted = sampleRateHz
        // Device rate FIXED at 48 kHz for the whole session (see
        // buildRecorder): the AudioTrack is never rebuilt mid-session.
        for (rate in intArrayOf(48000, wanted)) {
            try {
                val frameBytes = Protocol.frameSamples(Protocol.rateCodeForHz(rate)) * 2
                val minBuf = AudioTrack.getMinBufferSize(rate, AudioFormat.CHANNEL_OUT_MONO, AudioFormat.ENCODING_PCM_16BIT)
                if (minBuf <= 0) continue
                val builder = AudioTrack.Builder()
                    .setAudioAttributes(AudioAttributes.Builder()
                        // MEDIA usage (volume-stream fix): playback is the
                        // system media stream, so the hardware volume keys,
                        // the system panel and the in-app slider all drive
                        // STREAM_MUSIC — the old VOICE_COMMUNICATION usage
                        // pinned playback to the voice-call stream, where
                        // the keys never reached it. NOTE (design §5): the
                        // platform AEC's reference coupling may weaken on
                        // some OEMs now that playback left the voice stream;
                        // our echo reference tap is post-render and stream-
                        // independent, but layer-1 ERLE must be re-verified
                        // per device (real-device gate, not assumed).
                        .setUsage(AudioAttributes.USAGE_MEDIA)
                        .setContentType(AudioAttributes.CONTENT_TYPE_MUSIC).build())
                    .setAudioFormat(AudioFormat.Builder()
                        .setEncoding(AudioFormat.ENCODING_PCM_16BIT)
                        .setSampleRate(rate)
                        .setChannelMask(AudioFormat.CHANNEL_OUT_MONO).build())
                    .setBufferSizeInBytes(maxOf(minBuf, frameBytes * 4))
                    .setTransferMode(AudioTrack.MODE_STREAM)
                if (Build.VERSION.SDK_INT >= 26) builder.setPerformanceMode(AudioTrack.PERFORMANCE_MODE_LOW_LATENCY)
                val t = builder.build()
                if (t.state != AudioTrack.STATE_INITIALIZED) { t.release(); continue }
                t.play()
                track = t
                trackRateHz = rate
                playoutWatchdog.onTrackStarted(System.currentTimeMillis())
                return true
            } catch (e: Exception) {
                Log.w(TAG, "track @${rate}Hz failed: ${e.message}")
            }
        }
        return false
    }

    private fun releaseTrack() { try { track?.stop() } catch (_: Exception) {}; try { track?.release() } catch (_: Exception) {}; track = null }

    /** The two audio threads miss their moment if the system lets others go first. */
    private fun realtime() {
        try { android.os.Process.setThreadPriority(android.os.Process.THREAD_PRIORITY_URGENT_AUDIO) } catch (_: Exception) {}
    }

    private fun playoutLoop() {
        realtime()
        var lastHeadSampleMs = 0L
        var step = RateStep(1); var stepBy = 1
        var volume = -1
        while (running) {
            val sources = sessions.values.filter { it.connected && effectiveSpeakerRecv(it) }
            if (sources.isEmpty()) { Thread.sleep(15); continue }
            if (track == null) {
                if (!buildTrack()) { Thread.sleep(300); continue }
                trackBuiltRate = currentRateCode
                applyOutputRoute() // stream creation can reset OEM routing: re-pin
            }
            val t = track ?: continue
            val rateCode = currentRateCode
            val frameSamples = Protocol.frameSamples(rateCode)
            // MIX INPUTS (defect 5a audit): the ONLY inputs to this mix are
            // network speaker frames popped from each session's jitter
            // buffer. Locally captured mic frames are NEVER an input — not
            // directly, and not via the echo reference (pushPlayback is a
            // read-only tap INTO the canceller; nothing reads it back into
            // the render path). Mic frames leave the phone only as network
            // packets in captureLoop.
            val mix = IntArray(frameSamples)
            for (s in sources) {
                val payload = popFrame(s) ?: continue
                val shorts = ShortArray(frameSamples)
                var i = 0
                while (i < frameSamples && i * 2 + 1 < payload.size) {
                    val v = (payload[i * 2].toInt() and 0xFF) or (payload[i * 2 + 1].toInt() shl 8)
                    shorts[i] = v.toShort()
                    i++
                }
                // Downlink focus pause (board item #3): the frame was
                // still popped — the jitter buffer keeps draining so
                // nothing stale piles up while another app holds audio
                // focus — but it is NOT mixed; the write path below
                // renders silence, keeping the track fed and the echo
                // reference timeline sample-continuous.
                if (focusPolicy.downlinkPaused) continue
                // Loop-guard (defect 5c): if this frame is our OWN mic
                // voice returned by the PC (contaminated capture source),
                // drop it and surface the status note.
                if (loopGuard.checkIncoming(shorts)) {
                    loopNoteUntilMs = System.currentTimeMillis() + 6000
                    continue
                }
                val pd = pairedFor(s)
                // Focus duck (board item #3): another app holds a
                // duckable focus claim — lower our render volume
                // instead of pausing the downlink outright.
                val duck = if (focusPolicy.downlinkDucked) FocusPolicy.DUCK_GAIN.toDouble() else 1.0
                val vol = if (pd?.muted == true) 0.0 else (pd?.speakerVolume ?: 0.7f).toDouble() * duck
                for (j in 0 until frameSamples) mix[j] += (shorts[j] * vol).toInt()
            }
            // v2.1: a frame is written EVERY tick (silence when no source
            // had one) — the speaker pipeline never underruns, and the echo
            // reference timeline stays sample-continuous, which the echo
            // alignment depends on.
            // The echo removal is given exactly what the player is given: after the mix, the volumes,
            // the limit and the step up to the hardware's rate.
            val mixed = ShortArray(frameSamples)
            var sumSq = 0.0
            for (i in 0 until frameSamples) {
                mixed[i] = mix[i].coerceIn(-32768, 32767).toShort()
                sumSq += mixed[i].toDouble() * mixed[i].toDouble()
            }
            val factor = maxOf(1, trackRateHz / Protocol.rateHz(rateCode))
            if (factor != stepBy) { step = RateStep(factor); stepBy = factor }
            val finalShorts = step.up(mixed)
            val chain = micChain
            if (finalShorts.size == chain.block) chain.pushPlayback(finalShorts)
            val rms = kotlin.math.sqrt(sumSq / frameSamples) / 32768.0
            val lvl = (rms * 3.0).toFloat().coerceIn(0f, 1f)
            speakerLevel = maxOf(lvl, speakerLevel * 0.72f)
            val out = ByteArray(finalShorts.size * 2)
            for (i in finalShorts.indices) {
                out[i * 2] = (finalShorts[i].toInt() and 0xFF).toByte()
                out[i * 2 + 1] = ((finalShorts[i].toInt() shr 8) and 0xFF).toByte()
            }
            // v2.1 defect: write()'s return value was DISCARDED and the
            // exception path just slept 5 ms and kept writing into the
            // same dead track forever — total silence, no trace. A
            // failed write now rebuilds the track, and the watchdog
            // below catches the sneakier case (writes "succeed" but
            // the play head never advances).
            val written = try { t.write(out, 0, out.size) } catch (_: Exception) { -1 }
            if (written < 0) {
                trackWriteErrors++
                Log.e(TAG, "AudioTrack.write -> $written; rebuilding track")
                notePlayoutFault(str(R.string.playout_fault_interrupted))
                releaseTrack()
                trackRebuilds++
                Thread.sleep(50)
                continue
            }
            playoutWatchdog.onWrite(finalShorts.size)
            // Health sampling ~4x/s: head liveness + diagnostics line.
            val nowMs = System.currentTimeMillis()
            if (nowMs - lastHeadSampleMs >= 250) {
                lastHeadSampleMs = nowMs
                val head = try { t.playbackHeadPosition } catch (_: Exception) { -1 }
                if (head >= 0 && playoutWatchdog.onHeadSample(head, nowMs)) {
                    Log.e(TAG, "playback head stalled at $head while writing; rebuilding track")
                    notePlayoutFault(str(R.string.playout_fault_stalled))
                    releaseTrack()
                    trackRebuilds++
                    continue
                }
                val am = appContext?.getSystemService(Context.AUDIO_SERVICE) as? android.media.AudioManager
                val vol = am?.getStreamVolume(android.media.AudioManager.STREAM_MUSIC) ?: -1
                val volMax = am?.getStreamMaxVolume(android.media.AudioManager.STREAM_MUSIC) ?: -1
                // Someone turned the phone up or down: tell the echo filter by how much, so it need not find out.
                if (am != null && Build.VERSION.SDK_INT >= 28 && volume > 0 && vol > 0 && vol != volume) try {
                    val out = actualOutputDevice()?.type ?: android.media.AudioDeviceInfo.TYPE_BUILTIN_SPEAKER
                    fun db(index: Int) = am.getStreamVolumeDb(android.media.AudioManager.STREAM_MUSIC, index, out)
                    chain.volumeChanged((db(vol) - db(volume)).coerceIn(-60f, 60f))
                } catch (_: Exception) {}
                volume = vol
                val stateName = when (try { t.playState } catch (_: Exception) { -1 }) {
                    AudioTrack.PLAYSTATE_PLAYING -> str(R.string.track_state_playing)
                    AudioTrack.PLAYSTATE_PAUSED -> str(R.string.state_paused)
                    AudioTrack.PLAYSTATE_STOPPED -> str(R.string.engine_status_stopped)
                    else -> str(R.string.track_state_unknown)
                }
                playoutDiagText = str(
                    R.string.playout_diag_format,
                    actualOutputDevice()?.name ?: "?", stateName, head,
                    trackWriteErrors, trackRebuilds, routeReapplyCount, vol, volMax
                )
            }
        }
        releaseTrack()
    }

    private fun releaseDevices() { releaseRecorder(); releaseTrack() }
}
