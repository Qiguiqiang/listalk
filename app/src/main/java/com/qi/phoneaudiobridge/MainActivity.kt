package com.qi.phoneaudiobridge

import android.Manifest
import android.animation.Animator
import android.animation.AnimatorListenerAdapter
import android.animation.ValueAnimator
import android.app.Activity
import android.app.AlertDialog
import android.app.PictureInPictureParams
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.content.res.ColorStateList
import android.content.res.Configuration
import android.database.ContentObserver
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.graphics.Matrix
import android.graphics.Rect
import android.graphics.RectF
import android.provider.Settings
import android.graphics.Color
import android.media.AudioManager
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.text.Editable
import android.text.TextWatcher
import android.util.Rational
import android.view.Gravity
import android.view.HapticFeedbackConstants
import android.view.MotionEvent
import android.view.View
import android.view.ViewGroup
import android.view.WindowManager
import android.view.animation.PathInterpolator
import android.widget.Button
import android.widget.EditText
import android.widget.FrameLayout
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.PopupMenu
import android.widget.ProgressBar
import android.widget.ScrollView
import android.widget.SeekBar
import android.widget.Switch
import android.widget.TextView
import android.widget.Toast
import org.json.JSONObject
import java.io.File
import java.text.SimpleDateFormat
import java.util.Calendar
import java.util.Date
import java.util.Locale
import kotlin.math.log10
import kotlin.math.roundToInt

/**
 * The one screen of the app: the card of the connected PC with this phone's camera, microphone and
 * speaker, the other PCs below it (one card each when several are connected), the pairing overlays
 * (QR scan, 6-digit code, comparing the codes) and the settings.
 */
class MainActivity : Activity() {

    /** Per-app language (board item #2): pre-33 wrap; on 33+ the
     * framework LocaleManager (see AppLocale.apply) governs. */
    override fun attachBaseContext(newBase: Context) {
        super.attachBaseContext(AppLocale.wrap(newBase))
        Skin.nightOverride(newBase)?.let { applyOverrideConfiguration(it) }
    }

    // Colours for words; for areas and dots there are skin.accent, skin.sky and skin.ok.
    private lateinit var skin: Skin
    private val accent get() = skin.accentText
    private val sky get() = skin.skyText
    private val warn by lazy { getColor(R.color.warn) }
    private val error by lazy { getColor(R.color.error) }
    private val text1 by lazy { getColor(R.color.text1) }
    private val text2 by lazy { getColor(R.color.text2) }
    private val text3 by lazy { getColor(R.color.text3) }

    private lateinit var tvStatus: TextView
    private lateinit var viewStatusDot: View
    private lateinit var bannerReconnect: TextView
    private lateinit var bannerAuto: LinearLayout
    private lateinit var tvBannerAutoText: TextView
    private lateinit var tvHeroEyebrow: TextView
    private lateinit var tvHeroTitle: TextView
    private lateinit var tvHeroSub: TextView
    private lateinit var tvLatencyBadge: TextView
    private lateinit var heroCard: View
    private lateinit var btnPcMenu: View
    private lateinit var liveBlock: View
    private lateinit var meterMic: LinearLayout
    private lateinit var meterSpk: LinearLayout
    private lateinit var tvMicDb: TextView
    private lateinit var tvSpkDb: TextView
    private lateinit var chipRow: LinearLayout
    private lateinit var chipRate: TextView
    private lateinit var tvStats: TextView
    private lateinit var rowAutoConnect: View
    private lateinit var tvAutoConnect: TextView
    private lateinit var swAutoConnect: Switch
    private lateinit var rowActions: View
    private lateinit var btnDisconnect: Button
    private lateinit var deviceSection: View
    private lateinit var deviceContainer: LinearLayout
    private lateinit var swMic: Switch
    private lateinit var tvMicState: TextView
    private lateinit var swSpeaker: Switch
    private lateinit var tvSpkState: TextView
    private lateinit var tvPcVolume: TextView
    private lateinit var tvLoopGuardNote: TextView
    private lateinit var bannerHeadset: View
    private lateinit var tvHeadsetText: TextView
    private var lastDeviceSignature = ""
    private lateinit var tvNoDevice: TextView
    private lateinit var btnStart: Button
    private lateinit var btnStop: Button
    private lateinit var btnStats: TextView
    private var showStats = false
    private lateinit var swCamera: Switch
    private lateinit var tvCameraState: TextView
    private lateinit var tvCameraUse: TextView
    private lateinit var cameraLive: View
    private lateinit var ivCamera: ImageView
    private lateinit var btnCameraLens: Button
    private lateinit var btnCameraQuality: Button
    private lateinit var tvCameraIdle: View
    private lateinit var ivSmallWindow: ImageView

    // settings + discovery overlays (v2.1)
    private lateinit var overlaySettings: LinearLayout
    private lateinit var overlayDiscover: LinearLayout
    private lateinit var discoverContainer: LinearLayout
    private lateinit var tvDiscoverStatus: TextView
    private lateinit var tvDiscoverEmpty: TextView
    private lateinit var bannerReturnAsk: LinearLayout
    private lateinit var tvReturnAskText: TextView
    private var lastDiscoverSignature = ""
    private val startGate = BridgeStartGate()
    private var usingService = false
    private var syncingEchoSwitches = false

    // pairing overlays
    private lateinit var overlayScan: FrameLayout
    private lateinit var overlayCode: LinearLayout
    private lateinit var overlayConfirm: LinearLayout
    private lateinit var tvScanHint: TextView
    private lateinit var etPairCode: EditText
    private lateinit var tvCodeError: TextView
    private lateinit var btnCodeSubmit: Button
    private var qrScanner: QrScanner? = null

    private val micSegs = ArrayList<View>()
    private val spkSegs = ArrayList<View>()
    private val handler = Handler(Looper.getMainLooper())

    // Playback-volume slider (volume-stream fix): bound to the system
    // MEDIA stream — the same index the hardware keys move. The observer
    // keeps the slider following key/panel changes (it previously bound
    // the voice-call stream and was initialized once, never refreshed).
    private var seekPlaybackVolume: SeekBar? = null
    private val volumeObserver = object : ContentObserver(handler) {
        override fun onChange(selfChange: Boolean) { refreshPlaybackVolumeSeek() }
    }

    private fun refreshPlaybackVolumeSeek() {
        val seek = seekPlaybackVolume ?: return
        val am = getSystemService(Context.AUDIO_SERVICE) as AudioManager
        val cur = am.getStreamVolume(AudioManager.STREAM_MUSIC)
        if (seek.progress != cur) seek.progress = cur
    }
    private var polling = false
    private var opened = false
    private var searchStartMs = 0L
    private var wasRunning = false
    private var lastCardSignature = ""
    private var bannerShownAtMs = 0L
    private var bannerIps: List<String> = emptyList()
    private var flashDeviceId: String? = null
    private var flashUntilMs = 0L

    /** The PC the top card belongs to: the only one connected. With several, that card is about
     * this phone, and each PC has one of its own below. */
    private var onlyPc: AudioEngine.DeviceView? = null
    private var syncing = false // a switch is being moved to where it belongs; nobody tapped it

    // Pairing flow state. PCs are followed by device id, never by address: one on cable
    // and Wi-Fi at once shows up under both, and may switch in the middle of pairing.
    private var awaitingId: String? = null
    private var awaitingHint = R.string.pair_waiting
    private var pairAskDialog: AlertDialog? = null
    private var pairSubmittedAtMs = 0L // a 6-digit code is being looked up
    private var confirmId: String? = null
    private var confirmCode = "" // the digits on the page
    private var confirmShown = false
    private var draggingVolume = false

    // ---- wave 3 interaction layer (plan Part A) ----
    // The single overlay stack behind all three back channels; the pure
    // rules live in InteractionPolicy (JVM-tested).
    private val overlayStack = InteractionPolicy.OverlayStack()
    private val overlayInterpolator = PathInterpolator(0.3f, 0.8f, 0.35f, 1f)
    // Registered (API 33+) only while an overlay is open — at home the
    // system default back behaviour applies (plan A.1.2). Held as Any
    // because the callback classes do not exist below API 33.
    private var backInvokedCallback: Any? = null
    private var backGestureView: View? = null

    // FB-12 density: ids the user manually expanded (exclusive — at most
    // one), the previous poll's connected set (for disconnect pruning),
    // the last rendered form per device (for transition fades), and a
    // pending height animation for a manual expand/collapse.
    private var manualExpandedIds: MutableSet<String> = mutableSetOf()
    private var prevConnectedIds: Set<String> = emptySet()
    private var lastForms = HashMap<String, InteractionPolicy.DeviceForm>()
    private var pendingFormAnim: Pair<String, Int>? = null
    private var listAnimUntilMs = 0L
    private var anyConnectedNow = false

    // Pull-to-refresh (A.1.4): pill view + in-flight bookkeeping. The
    // refresh completes when the nearby set changes and then settles,
    // or after a 3 s timeout — whichever comes first.
    private lateinit var homeScroll: ScrollView
    private lateinit var tvPullRefresh: TextView
    private var pullRefreshing = false
    private var pullRefreshStartMs = 0L
    private var pullRefreshSettledSinceMs = 0L

    // A PC up to 3.2.0 lets this phone in before the digits are compared, and hangs up when they are
    // turned down there. So the pairing only counts once the session has stayed up for
    // InteractionPolicy.VERIFY_OK_MS after the tap here (see pollPairingProgress).
    private var confirmVerifying = false
    private var confirmVerifyStartMs = 0L
    private var confirmVerifyFailed = false

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        AppLocale.remind(this)
        AudioEngine.attachContext(applicationContext)
        usingService = BridgeService.isRunning
        setContentView(R.layout.activity_main)
        skin = Skin(this)
        skin.paint(findViewById(android.R.id.content))
        Skin.tellSystem(this)
        // Foreground fallback (design §3.3 scheme D): while this Activity
        // is up, the hardware volume keys target the media stream — the
        // stream playback actually rides — even on OEMs that would
        // otherwise pin the keys to the voice-call stream in comm mode.
        volumeControlStream = AudioManager.STREAM_MUSIC
        bindViews()
        buildMeter(meterMic, micSegs)
        buildMeter(meterSpk, spkSegs)
        wireMainButtons()
        wirePairingOverlays()
        wireSettingsUi()
        wireDiscoverUi()
        wireUpdateUi()
        wirePullToRefresh()
        if (!updateChecked) checkUpdate(manual = false)
    }

    override fun onSaveInstanceState(outState: Bundle) {
        super.onSaveInstanceState(outState)
        outState.putString("page", overlayStack.current?.name)
        outState.putInt("scroll", findViewById<View>(R.id.settingsScroll).scrollY)
    }

    /** Switches and lists show the settings and the engine, never an earlier state of the screen: a
     * switch put back that way would act as if tapped. Only the place is kept, so that new colours
     * or another language do not throw anyone back to the start. */
    override fun onRestoreInstanceState(savedInstanceState: Bundle) {
        when (val page = savedInstanceState.getString("page")?.let { InteractionPolicy.Overlay.valueOf(it) }) {
            null, InteractionPolicy.Overlay.CONFIRM -> return // pollPairingProgress shows that one again
            InteractionPolicy.Overlay.SCAN -> openScan()
            else -> showOverlay(page, animate = false)
        }
        refreshSettingsStates()
        val scroll = findViewById<View>(R.id.settingsScroll)
        scroll.post { scroll.scrollTo(0, savedInstanceState.getInt("scroll")) }
    }

    // ---------------- wave 3: overlay stack + back channels ----------------

    private fun overlayView(o: InteractionPolicy.Overlay): View = when (o) {
        InteractionPolicy.Overlay.SETTINGS -> overlaySettings
        InteractionPolicy.Overlay.DISCOVER -> overlayDiscover
        InteractionPolicy.Overlay.SCAN -> overlayScan
        InteractionPolicy.Overlay.CODE -> overlayCode
        InteractionPolicy.Overlay.CONFIRM -> overlayConfirm
    }

    /** Show one overlay — any other closes instantly (the stack holds
     *  exactly one, plan A.1.1) — with the standard 260 ms slide/fade-in. */
    private fun showOverlay(o: InteractionPolicy.Overlay, animate: Boolean = true) {
        overlayStack.show(o)
        keyboard(o == InteractionPolicy.Overlay.CODE)
        for (kind in InteractionPolicy.Overlay.values()) {
            val v = overlayView(kind)
            v.animate().cancel()
            if (kind == o) {
                v.visibility = View.VISIBLE
                if (!animate) continue
                v.alpha = 0f
                v.translationX = dp(16).toFloat()
                v.animate().alpha(1f).translationX(0f)
                    .setDuration(260).setInterpolator(overlayInterpolator).start()
            } else {
                v.visibility = View.GONE
                v.alpha = 1f
                v.translationX = 0f
            }
        }
        overlayChanged()
    }

    /** Close every overlay immediately (success paths that already ran
     *  their own side effects, e.g. finishConfirmSuccess). */
    private fun hideAllOverlays() {
        overlayStack.clear()
        keyboard(false)
        for (kind in InteractionPolicy.Overlay.values()) {
            val v = overlayView(kind)
            v.animate().cancel()
            v.visibility = View.GONE
            v.alpha = 1f
            v.translationX = 0f
        }
        overlayChanged()
    }

    /** Cards and banners come and go softly, and what is below them glides instead of jumping. */
    private fun easeLayout(group: ViewGroup) {
        group.layoutTransition = android.animation.LayoutTransition().apply {
            setDuration(200)
            setStartDelay(android.animation.LayoutTransition.APPEARING, 60)
            setStartDelay(android.animation.LayoutTransition.CHANGE_DISAPPEARING, 0)
            setAnimateParentHierarchy(false)
        }
    }

    /** The digits are the only thing to do on the code page, so the keyboard comes with it. */
    private fun keyboard(show: Boolean) {
        val imm = getSystemService(Context.INPUT_METHOD_SERVICE) as android.view.inputmethod.InputMethodManager
        if (show) {
            etPairCode.requestFocus()
            etPairCode.post { imm.showSoftInput(etPairCode, 0) }
        } else imm.hideSoftInputFromWindow(etPairCode.windowToken, 0)
    }

    /** Back on the top overlay: per-overlay side effects first, then the
     *  260 ms slide/fade-out (plan A.1.3 level 1 + A.1.5). */
    private fun closeTopOverlay() {
        val top = overlayStack.back() ?: return
        applyOverlayCloseSideEffects(top)
        if (top == InteractionPolicy.Overlay.SCAN || top == InteractionPolicy.Overlay.CODE) {
            showOverlay(InteractionPolicy.Overlay.DISCOVER) // where both are opened from
            return
        }
        keyboard(false)
        val v = overlayView(top)
        v.animate().cancel()
        v.animate().alpha(0f).translationX(dp(16).toFloat())
            .setDuration(260).setInterpolator(overlayInterpolator)
            .withEndAction {
                // A reopen during the out-animation wins: only settle
                // into GONE if this view is not the current overlay.
                if (overlayStack.current?.let { overlayView(it) } != v) {
                    v.visibility = View.GONE
                    v.alpha = 1f
                    v.translationX = 0f
                }
            }
            .start()
        overlayChanged()
    }

    /** What "leaving this overlay via Back" means for each overlay.
     *  Correctness-critical (plan A.1.3 table): scan must power the
     *  camera down, confirm must not strand a pairing half-done, code
     *  must NOT cancel the in-flight search (it self-times-out). */
    private fun applyOverlayCloseSideEffects(top: InteractionPolicy.Overlay) {
        when (top) {
            InteractionPolicy.Overlay.SCAN -> stopScanner()
            InteractionPolicy.Overlay.CONFIRM -> {
                if (confirmVerifying) {
                    // Pairing already registered — backing out only
                    // stops watching it (B-05 watch), nothing to cancel.
                    confirmVerifying = false
                    confirmVerifyFailed = false
                } else {
                    confirmSession()?.let { AudioEngine.cancelPairing(it.ip) }
                }
                confirmShown = false
                awaitingId = null
            }
            InteractionPolicy.Overlay.CODE,
            InteractionPolicy.Overlay.SETTINGS,
            InteractionPolicy.Overlay.DISCOVER -> Unit // hide only
        }
    }

    private fun stopScanner() {
        qrScanner?.stop()
        qrScanner = null
    }

    /** The one back handler behind all three channels (plan A.1.3). */
    private fun handleBack() {
        if (overlayStack.current != null) {
            closeTopOverlay()
            if (Build.VERSION.SDK_INT >= 30) {
                findViewById<View>(android.R.id.content)
                    .performHapticFeedback(HapticFeedbackConstants.CONFIRM)
            }
        } else {
            // Level 2: background the task — never finish(). The engine
            // stops only via 全部停止 / notification disconnect (see
            // the onDestroy note).
            if (!shrink()) moveTaskToBack(true)
        }
    }

    @Suppress("DEPRECATION")
    override fun onBackPressed() {
        // API 26–32 channel. On API 33+ the dispatcher callbacks below
        // take over while an overlay is open; at home the system
        // default applies there and never reaches this override.
        handleBack()
    }

    /** An overlay opened or closed. A screen reader leaves out the home page underneath, and the
     *  API 33+ back callbacks are registered exactly while one is open: at home the system default,
     *  with its own predictive animation, stays in charge. */
    private fun overlayChanged() {
        val want = overlayStack.current != null
        homeScroll.importantForAccessibility =
            if (want) View.IMPORTANT_FOR_ACCESSIBILITY_NO_HIDE_DESCENDANTS else View.IMPORTANT_FOR_ACCESSIBILITY_AUTO
        if (Build.VERSION.SDK_INT < 33) return
        if (want == (backInvokedCallback != null)) return
        if (want) {
            val cb = if (Build.VERSION.SDK_INT >= 34) newBackAnimationCallback()
                     else newBackInvokedCallback()
            backInvokedCallback = cb
            onBackInvokedDispatcher.registerOnBackInvokedCallback(
                android.window.OnBackInvokedDispatcher.PRIORITY_DEFAULT,
                cb as android.window.OnBackInvokedCallback)
        } else {
            onBackInvokedDispatcher.unregisterOnBackInvokedCallback(
                backInvokedCallback as android.window.OnBackInvokedCallback)
            backInvokedCallback = null
        }
    }

    private fun newBackInvokedCallback(): android.window.OnBackInvokedCallback =
        android.window.OnBackInvokedCallback { handleBack() }

    /** Predictive back (API 34, plan A.1.2): the open overlay follows
     *  the edge gesture (slides right ≤12% of its width, fades toward
     *  0.85); a cancelled gesture springs it back in 180 ms. No custom
     *  edge-arrow bubble is drawn — the system provides it (A.4). */
    private fun newBackAnimationCallback(): android.window.OnBackAnimationCallback =
        object : android.window.OnBackAnimationCallback {
            override fun onBackStarted(event: android.window.BackEvent) {
                backGestureView = overlayStack.current?.let { overlayView(it) }
            }

            override fun onBackProgressed(event: android.window.BackEvent) {
                val v = backGestureView ?: return
                if (event.progress < 0.02f) return // ignore touch-down noise
                v.translationX = event.progress * v.width * 0.12f
                v.alpha = 1f - 0.15f * event.progress
            }

            override fun onBackCancelled() {
                val v = backGestureView ?: return
                backGestureView = null
                v.animate().translationX(0f).alpha(1f)
                    .setDuration(180).setInterpolator(overlayInterpolator).start()
            }

            override fun onBackInvoked() {
                backGestureView = null
                handleBack()
            }
        }

    // ---------------- wave 3: pull-to-refresh (plan A.1.4) ----------------

    /** Observing touch listener on the home ScrollView — returns false
     *  for every event so normal scrolling/clicks are never stolen; it
     *  only watches for a downward pull that starts at scrollY == 0. */
    private fun wirePullToRefresh() {
        var downY = 0f
        var pulling = false
        var crossed = false
        homeScroll.setOnTouchListener { _, ev ->
            when (ev.actionMasked) {
                MotionEvent.ACTION_DOWN -> {
                    downY = ev.y
                    pulling = false
                    crossed = false
                }
                MotionEvent.ACTION_MOVE -> {
                    if (!pulling && homeScroll.scrollY == 0 && ev.y - downY > dp(8) &&
                        InteractionPolicy.pullRefreshAllowed(
                            AudioEngine.running, anyConnectedNow,
                            overlayStack.current != null, pullRefreshing)) {
                        pulling = true
                    }
                    if (pulling) {
                        val dy = ev.y - downY
                        tvPullRefresh.visibility = View.VISIBLE
                        tvPullRefresh.translationY =
                            (dy * 0.5f).coerceAtMost(dp(72).toFloat())
                        val over = dy >= dp(InteractionPolicy.PULL_THRESHOLD_DP)
                        tvPullRefresh.text = getString(
                            if (over) R.string.pull_refresh_release
                            else R.string.pull_refresh_pull)
                        if (over && !crossed) {
                            crossed = true
                            tvPullRefresh.performHapticFeedback(
                                HapticFeedbackConstants.VIRTUAL_KEY)
                        }
                        if (!over) crossed = false
                    }
                }
                MotionEvent.ACTION_UP, MotionEvent.ACTION_CANCEL -> {
                    if (pulling) {
                        pulling = false
                        if (ev.y - downY >= dp(InteractionPolicy.PULL_THRESHOLD_DP)) {
                            startPullRefresh()
                        } else {
                            hidePullPill()
                        }
                    }
                }
            }
            false
        }
    }

    private fun startPullRefresh() {
        pullRefreshing = true
        pullRefreshStartMs = System.currentTimeMillis()
        pullRefreshSettledSinceMs = 0L
        tvPullRefresh.visibility = View.VISIBLE
        tvPullRefresh.text = getString(R.string.pull_refresh_refreshing)
        // Discovery restart ONLY — sessions/sockets are never touched
        // (AudioEngine.refreshDiscovery contract, plan A.1.4).
        AudioEngine.refreshDiscovery()
        searchStartMs = pullRefreshStartMs // restart the empty-state timer
    }

    /** Completion, driven from refreshUi's signature check: the nearby
     *  set changed and then settled for 600 ms, or 3 s elapsed —
     *  whichever comes first (plan A.1.4). */
    private fun pollPullRefresh(now: Long, cardsChanged: Boolean) {
        if (!pullRefreshing) return
        if (cardsChanged) {
            pullRefreshSettledSinceMs = 0L
        } else if (pullRefreshSettledSinceMs == 0L) {
            pullRefreshSettledSinceMs = now
        }
        val settled = pullRefreshSettledSinceMs != 0L &&
            now - pullRefreshSettledSinceMs > 600 &&
            now - pullRefreshStartMs > 600
        if (settled || now - pullRefreshStartMs > 3000) {
            pullRefreshing = false
            hidePullPill()
            Toast.makeText(this, R.string.list_updated_toast, Toast.LENGTH_SHORT).show()
        }
    }

    private fun hidePullPill() {
        tvPullRefresh.visibility = View.GONE
        tvPullRefresh.translationY = 0f
    }

    // ---------------- updates ----------------

    private fun wireUpdateUi() {
        UpdateChecker.strings = UpdateChecker.Strings(
            http = { getString(R.string.update_error_http, it) },
            invalid = getString(R.string.update_manifest_invalid),
            network = getString(R.string.update_error_network)
        )
        findViewById<TextView>(R.id.tvUpdateInfo).text = getString(R.string.update_current_version, UpdateChecker.APP_VERSION)
        findViewById<Button>(R.id.btnCheckUpdate).setOnClickListener {
            checkUpdate(manual = true)
        }
    }

    private fun checkUpdate(manual: Boolean) {
        val tvInfo = findViewById<TextView>(R.id.tvUpdateInfo)
        // v2.2 defect B: a click must be VISIBLE immediately — never a
        // silent no-op. The card then lands on exactly one outcome:
        // 已是最新版本 / 发现新版本 / 检查失败：<plain reason>.
        if (manual) tvInfo.text = getString(R.string.update_checking, UpdateChecker.APP_VERSION)
        Thread {
            val report = UpdateChecker.check()
            runOnUiThread {
                if (isFinishing || isDestroyed) return@runOnUiThread // the screen was rebuilt, and the new one asks again
                updateChecked = true
                val info = report.info
                when {
                    // Nobody asked for the check made at start, so only a tap hears that it failed.
                    info == null -> if (manual) tvInfo.text = getString(R.string.update_check_failed_card, report.error)
                    loading != null -> {} // it is on its way already
                    UpdateChecker.isNewer(info.version) -> {
                        val notes = if (resources.configuration.locales[0].language == "zh") info.notesZh else info.notesEn
                        tvInfo.text = getString(R.string.update_found_card, info.version, UpdateChecker.APP_VERSION)
                        AlertDialog.Builder(this)
                            .setTitle(getString(R.string.update_found_title, info.version))
                            .setMessage(notes.ifEmpty { getString(R.string.update_found_default_notes) })
                            .setPositiveButton(getString(R.string.update_download_install)) { _, _ -> startUpdate(info) }
                            .setNegativeButton(getString(R.string.action_later), null)
                            .open()
                    }
                    else -> {
                        tvInfo.text = getString(R.string.update_uptodate_card, UpdateChecker.APP_VERSION)
                        if (manual) Toast.makeText(this, getString(R.string.update_uptodate_toast, UpdateChecker.APP_VERSION), Toast.LENGTH_SHORT).show()
                    }
                }
            }
        }.start()
    }

    // An update takes the permission to install, the download and the system's installer. When that permission is given,
    // Android may end this app. What the user has asked for is therefore written down, and the app goes on with it.
    private var loading: AlertDialog? = null
    private var downloaded: File? = null // it was ready while the app was not on the screen

    private fun startUpdate(info: UpdateChecker.UpdateInfo) {
        if (packageManager.canRequestPackageInstalls()) { downloadUpdate(info.version, info.sha256); return }
        AlertDialog.Builder(this)
            .setTitle(getString(R.string.install_perm_title))
            .setMessage(getString(R.string.install_perm_msg))
            .setPositiveButton(getString(R.string.action_go_settings)) { _, _ ->
                AppSettings.prefs(this).edit()
                    .putString(WANTED_UPDATE, "${info.version} ${info.sha256} ${System.currentTimeMillis()}").commit()
                try {
                    startActivity(Intent(Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES, android.net.Uri.parse("package:$packageName")))
                } catch (_: Exception) {}
            }
            .setNegativeButton(getString(R.string.action_cancel), null)
            .open()
    }

    /** The app is on the screen again. */
    private fun goOnWithUpdate() {
        downloaded?.let { downloaded = null; openInstaller(it); return }
        val prefs = AppSettings.prefs(this)
        val (version, sha256, at) = prefs.getString(WANTED_UPDATE, null)?.split(" ") ?: return
        prefs.edit().remove(WANTED_UPDATE).apply()
        val recent = System.currentTimeMillis() - (at.toLongOrNull() ?: 0) in 0..600_000
        if (recent && packageManager.canRequestPackageInstalls()) downloadUpdate(version, sha256)
    }

    private fun downloadUpdate(version: String, sha256: String) {
        if (loading != null) return
        val bar = ProgressBar(this, null, android.R.attr.progressBarStyleHorizontal).apply {
            isIndeterminate = true
            progressTintList = ColorStateList.valueOf(skin.accent)
            indeterminateTintList = progressTintList
        }
        val note = TextView(this).apply { setText(R.string.update_connecting); setTextColor(text2); textSize = 13f }
        val box = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL; setPadding(dp(24), dp(16), dp(24), 0) }
        for (v in listOf(bar, note)) box.addView(v, LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT))
        val stop = java.util.concurrent.atomic.AtomicBoolean()
        val dialog = AlertDialog.Builder(this)
            .setTitle(getString(R.string.update_downloading, version))
            .setView(box)
            .setNegativeButton(getString(R.string.action_cancel)) { _, _ -> stop.set(true); loading = null }
            .setCancelable(false)
            .open()
        loading = dialog
        Thread {
            cacheDir.listFiles { f -> f.name.startsWith("update-") }?.forEach { it.delete() }
            val apk = File(cacheDir, "update-${java.util.UUID.randomUUID()}.apk")
            val got = UpdateChecker.download(UpdateChecker.packageUrl(version), apk, stop::get) { done, size ->
                runOnUiThread {
                    bar.isIndeterminate = size <= 0
                    if (size > 0) { bar.max = size.toInt(); bar.progress = done.toInt() }
                    note.text = String.format(Locale.ROOT, if (size > 0) "%.1f / %.1f MB" else "%.1f MB", done / 1e6, size / 1e6)
                }
            }
            val right = got && UpdateChecker.verify(apk, sha256) && UpdateChecker.isUpgradeOfThisApp(this, apk, version)
            if (!right) apk.delete()
            runOnUiThread {
                if (stop.get() || isDestroyed) return@runOnUiThread
                loading = null
                dialog.dismiss()
                when {
                    right && polling -> openInstaller(apk)
                    right -> downloaded = apk // only an app that is on the screen may open another one
                    else -> AlertDialog.Builder(this)
                        .setTitle(getString(R.string.update_failed_title))
                        .setMessage(getString(if (got) R.string.update_verify_failed else R.string.update_download_failed))
                        .setPositiveButton(getString(R.string.action_retry)) { _, _ -> downloadUpdate(version, sha256) }
                        .setNegativeButton(getString(R.string.action_cancel), null)
                        .open()
                }
            }
        }.start()
    }

    private fun openInstaller(apk: File) {
        try {
            startActivity(UpdateInstaller.installIntent(apk))
        } catch (e: Exception) {
            Toast.makeText(this, getString(R.string.installer_failed_toast, e.message.toString()), Toast.LENGTH_LONG).show()
        }
    }

    private fun bindViews() {
        homeScroll = findViewById(R.id.homeScroll)
        tvPullRefresh = findViewById(R.id.tvPullRefresh)
        tvStatus = findViewById(R.id.tvStatus)
        viewStatusDot = findViewById(R.id.viewStatusDot)
        bannerReconnect = findViewById(R.id.bannerReconnect)
        bannerAuto = findViewById(R.id.bannerAuto)
        tvBannerAutoText = findViewById(R.id.tvBannerAutoText)
        tvHeroEyebrow = findViewById(R.id.tvHeroEyebrow)
        tvHeroTitle = findViewById(R.id.tvHeroTitle)
        tvHeroSub = findViewById(R.id.tvHeroSub)
        tvLatencyBadge = findViewById(R.id.tvLatencyBadge)
        heroCard = findViewById(R.id.heroCard)
        btnPcMenu = findViewById(R.id.btnPcMenu)
        liveBlock = findViewById(R.id.liveBlock)
        meterMic = findViewById(R.id.meterMic)
        meterSpk = findViewById(R.id.meterSpk)
        tvMicDb = findViewById(R.id.tvMicDb)
        tvSpkDb = findViewById(R.id.tvSpkDb)
        chipRow = findViewById(R.id.chipRow)
        chipRate = findViewById(R.id.chipRate)
        tvStats = findViewById(R.id.tvStats)
        rowAutoConnect = findViewById(R.id.rowAutoConnect)
        tvAutoConnect = findViewById(R.id.tvAutoConnect)
        swAutoConnect = findViewById(R.id.swAutoConnect)
        rowActions = findViewById(R.id.rowActions)
        btnDisconnect = findViewById(R.id.btnDisconnect)
        deviceSection = findViewById(R.id.deviceSection)
        deviceContainer = findViewById(R.id.deviceContainer)
        swMic = findViewById(R.id.cbMic)
        tvMicState = findViewById(R.id.tvMicState)
        swSpeaker = findViewById(R.id.cbSpeaker)
        tvSpkState = findViewById(R.id.tvSpkState)
        tvPcVolume = findViewById(R.id.tvPcVolume)
        tvLoopGuardNote = findViewById(R.id.tvLoopGuardNote)
        bannerHeadset = findViewById(R.id.bannerHeadset)
        tvHeadsetText = findViewById(R.id.tvHeadsetText)
        tvNoDevice = findViewById(R.id.tvNoDevice)
        btnStart = findViewById(R.id.btnStart)
        btnStop = findViewById(R.id.btnStop)
        btnStats = findViewById(R.id.btnStats)
        for (group in listOf(homeScroll.getChildAt(0), heroCard, findViewById<View>(R.id.partCamera))) easeLayout(group as ViewGroup)
        swCamera = findViewById(R.id.swCamera)
        tvCameraState = findViewById(R.id.tvCameraState)
        cameraLive = findViewById(R.id.cameraLive)
        ivCamera = findViewById(R.id.ivCamera)
        ivCamera.clipToOutline = true
        btnCameraLens = findViewById(R.id.btnCameraLens)
        btnCameraQuality = findViewById(R.id.btnCameraQuality)
        tvCameraIdle = findViewById(R.id.tvCameraIdle)
        tvCameraUse = findViewById(R.id.tvCameraUse)
        ivSmallWindow = findViewById(R.id.ivSmallWindow)
        if (!smallWindows) findViewById<TextView>(R.id.tvCameraLeave).setText(R.string.camera_leave_notif)
        overlaySettings = findViewById(R.id.overlaySettings)
        overlayDiscover = findViewById(R.id.overlayDiscover)
        discoverContainer = findViewById(R.id.discoverContainer)
        tvDiscoverStatus = findViewById(R.id.tvDiscoverStatus)
        tvDiscoverEmpty = findViewById(R.id.tvDiscoverEmpty)
        bannerReturnAsk = findViewById(R.id.bannerReturnAsk)
        tvReturnAskText = findViewById(R.id.tvReturnAskText)
        overlayScan = findViewById(R.id.overlayScan)
        overlayCode = findViewById(R.id.overlayCode)
        overlayConfirm = findViewById(R.id.overlayConfirm)
        tvScanHint = findViewById(R.id.tvScanHint)
        etPairCode = findViewById(R.id.etPairCode)
        tvCodeError = findViewById(R.id.tvCodeError)
        btnCodeSubmit = findViewById(R.id.btnCodeSubmit)
    }

    private fun wireMainButtons() {
        btnStart.setOnClickListener {
            if (!AudioEngine.running) {
                AudioEngine.userPaused = false
                withReadyBridge { /* starting the bridge is the requested action */ }
            } else if (AudioEngine.userPaused) {
                AudioEngine.resumeAll()
                // B-04: the foreground-service notification captured its
                // "paused" state when it was built and never re-read it,
                // so after a restore it kept offering 恢复 while already
                // running. Rebuild it now (ACTION_REFRESH_FG re-posts
                // without restarting the engine).
                if (BridgeService.isRunning) {
                    startService(Intent(this, BridgeService::class.java)
                        .setAction(BridgeService.ACTION_REFRESH_FG))
                }
            }
        }
        btnStop.setOnClickListener {
            stopService(Intent(this, BridgeService::class.java))
            AudioEngine.stop(byUser = true)
        }
        btnStats.setOnClickListener { showStats = !showStats; refreshUi() }
        btnPcMenu.setOnClickListener { onlyPc?.let { pc -> showDeviceMenu(it, pc) } }
        btnDisconnect.setOnClickListener { onlyPc?.let { pc -> AudioEngine.disconnectDevice(pc.ip) }; refreshUi() }
        tvPcVolume.setOnClickListener { onlyPc?.deviceId?.let { id -> AudioEngine.setSpeakerVolume(id, .7f) }; refreshUi() }
        swAutoConnect.setOnCheckedChangeListener { _, on ->
            if (!syncing) onlyPc?.deviceId?.let { AudioEngine.setAutoConnect(it, on) }
        }
        swCamera.setOnCheckedChangeListener { _, on ->
            if (syncing) return@setOnCheckedChangeListener
            if (on) startCameraShare() else AudioEngine.endCameraShare()
            refreshUi()
        }
        btnCameraLens.setOnClickListener { flipCameraSetting(AppSettings.KEY_CAMERA_FRONT, false) }
        btnCameraQuality.setOnClickListener { flipCameraSetting(AppSettings.KEY_CAMERA_HD, true) }
        // v2.1 pairing hierarchy: nearby discovery is THE entry; scan/code/IP are 其他方式
        findViewById<Button>(R.id.btnAddNearby).setOnClickListener { openDiscover() }
        findViewById<TextView>(R.id.btnOpenSettings).setOnClickListener { openSettings() }
        findViewById<TextView>(R.id.btnBannerUndo).setOnClickListener {
            for (ip in bannerIps) AudioEngine.disconnectDevice(ip)
            bannerAuto.visibility = View.GONE
        }
        findViewById<TextView>(R.id.btnReturnAskConnect).setOnClickListener {
            AudioEngine.acceptReturnAsk()
            AudioEngine.clearReturnAskNotification()
            bannerReturnAsk.visibility = View.GONE
        }
        findViewById<TextView>(R.id.btnReturnAskIgnore).setOnClickListener {
            AudioEngine.dismissReturnAsk()
            AudioEngine.clearReturnAskNotification()
            bannerReturnAsk.visibility = View.GONE
        }

        // Switched on means that sound flows. So whatever was off for this PC alone, from a time
        // when several were connected, comes back on as well.
        swMic.setOnCheckedChangeListener { _, on ->
            if (syncing) return@setOnCheckedChangeListener
            AudioEngine.micEnabled = on
            if (on) onlyPc?.deviceId?.let { AudioEngine.setMicSend(it, true) }
            refreshUi()
        }
        swSpeaker.setOnCheckedChangeListener { _, on ->
            if (syncing) return@setOnCheckedChangeListener
            AudioEngine.speakerEnabled = on
            if (on) onlyPc?.deviceId?.let { AudioEngine.setSpeakerRecv(it, true); AudioEngine.setMuted(it, false) }
            refreshUi()
        }

        // Playback rides the MEDIA stream (USAGE_MEDIA): this slider is
        // the same STREAM_MUSIC index the hardware keys and the system
        // panel move — one master volume, several handles (§3.4). The
        // observer + onResume refresh keep it following key changes.
        val am = getSystemService(Context.AUDIO_SERVICE) as AudioManager
        val seek = findViewById<SeekBar>(R.id.seekVolume)
        seekPlaybackVolume = seek
        seek.max = am.getStreamMaxVolume(AudioManager.STREAM_MUSIC)
        seek.progress = am.getStreamVolume(AudioManager.STREAM_MUSIC)
        seek.setOnSeekBarChangeListener(object : SeekBar.OnSeekBarChangeListener {
            override fun onProgressChanged(sb: SeekBar?, progress: Int, fromUser: Boolean) {
                if (fromUser) am.setStreamVolume(AudioManager.STREAM_MUSIC, progress, 0)
            }
            override fun onStartTrackingTouch(sb: SeekBar?) {}
            override fun onStopTrackingTouch(sb: SeekBar?) {}
        })
        contentResolver.registerContentObserver(Settings.System.CONTENT_URI, true, volumeObserver)

        val swEcho = findViewById<Switch>(R.id.swEcho)
        swEcho.isChecked = AppSettings.prefs(this).getBoolean(AppSettings.KEY_ECHO, true)
        swEcho.setOnCheckedChangeListener { _, checked -> setEchoEnabled(checked) }
    }

    /** Echo toggle lives in two places (channel card + Settings): one writer. */
    private fun setEchoEnabled(checked: Boolean) {
        AppSettings.prefs(this).edit().putBoolean(AppSettings.KEY_ECHO, checked).apply()
        AudioEngine.echoSuppressionEnabled = checked
        if (syncingEchoSwitches) return
        syncingEchoSwitches = true
        try {
            findViewById<Switch>(R.id.swEcho).isChecked = checked
            findViewById<Switch>(R.id.swEchoSettings).isChecked = checked
        } finally { syncingEchoSwitches = false }
        findViewById<TextView>(R.id.tvEchoLayers).text = echoStatusText()
    }

    /** Start honoring the 后台运行 setting: service mode (default) keeps the
     *  bridge alive in background; off = engine bound to this Activity. */
    private fun startBridge() {
        if (AppSettings.bgServiceEnabled(this)) {
            usingService = true
            startBridgeService()
        } else {
            usingService = false
            AudioEngine.start(applicationContext)
        }
    }

    private fun startBridgeService() {
        val intent = Intent(this, BridgeService::class.java)
        if (Build.VERSION.SDK_INT >= 26) startForegroundService(intent) else startService(intent)
    }

    /** Manual IP = last-resort fallback under 「其他方式」 (v2.1 hierarchy). */
    private fun showManualIpDialog() {
        val et = EditText(this)
        et.hint = getString(R.string.manual_ip_hint)
        et.inputType = android.text.InputType.TYPE_CLASS_TEXT
        et.setTextColor(text1)
        et.setHintTextColor(text3)
        AlertDialog.Builder(this)
            .setTitle(getString(R.string.manual_ip_title))
            .setMessage(getString(R.string.manual_ip_msg))
            .setView(android.widget.FrameLayout(this).apply { setPadding(dp(20), dp(8), dp(20), 0); addView(et) })
            .setPositiveButton(getString(R.string.action_connect)) { _, _ ->
                val ip = et.text.toString().trim()
                if (ip.isEmpty()) {
                    Toast.makeText(this, getString(R.string.manual_ip_empty_toast), Toast.LENGTH_SHORT).show()
                    return@setPositiveButton
                }
                withReadyBridge { AudioEngine.connectManual(ip) }
            }
            .setNegativeButton(getString(R.string.action_cancel), null)
            .open()
    }

    /** Shows a dialog with its buttons in the theme colour. */
    private fun AlertDialog.Builder.open(): AlertDialog = show().also { d ->
        for (which in intArrayOf(AlertDialog.BUTTON_POSITIVE, AlertDialog.BUTTON_NEGATIVE)) d.getButton(which)?.setTextColor(accent)
    }

    // ---------------- meters ----------------

    private fun buildMeter(container: LinearLayout, out: ArrayList<View>) {
        for (i in 0 until 24) {
            val v = View(this)
            val lp = LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.MATCH_PARENT, 1f)
            if (i > 0) lp.marginStart = dp(3)
            v.layoutParams = lp
            v.setBackgroundResource(R.drawable.bg_meter_seg)
            container.addView(v)
            out.add(v)
        }
    }

    private fun paintMeter(segs: List<View>, level: Float, channelColor: Int, enabled: Boolean) {
        val lit = if (enabled) (level * segs.size).roundToInt().coerceIn(0, segs.size) else 0
        val off = getColor(R.color.seg_off)
        for (i in segs.indices) {
            val color = when {
                i >= lit || !enabled -> off
                i >= 22 -> 0xFFFF5C5C.toInt()
                i >= 17 -> 0xFFFFB224.toInt()
                else -> channelColor
            }
            segs[i].backgroundTintList = ColorStateList.valueOf(color)
        }
    }

    private fun levelDb(level: Float): String {
        val rms = level / 3.0
        if (rms < 0.0005) return "-∞ dB"
        return "${(20 * log10(rms)).roundToInt()} dB"
    }

    // ---------------- camera ----------------
    // The camera opens only after a tap here: the switch on the card, or "allow"
    // on the question that appears when a PC asks.
    private var afterCameraPermission: (() -> Unit)? = null
    private var cameraAsk: AlertDialog? = null
    private var cameraAskFor: AudioEngine.CameraTarget? = null
    private var shownPreview: AudioEngine.CameraPreview? = null
    private val previewWorker = java.util.concurrent.Executors.newSingleThreadExecutor()

    private fun startCameraShare() {
        val pcs = AudioEngine.cameraPcs()
        if (pcs.size < 2) { pcs.firstOrNull()?.let { shareCameraWith(it) }; return }
        AlertDialog.Builder(this).setTitle(R.string.camera_choose_pc)
            .setItems(pcs.map { "${it.name} (${it.ip})" }.toTypedArray()) { _, i -> shareCameraWith(pcs[i]) }
            .setNegativeButton(R.string.action_cancel, null).open()
    }

    private fun shareCameraWith(pc: AudioEngine.CameraTarget) {
        if (!AudioEngine.canOfferCamera(pc)) {
            AlertDialog.Builder(this).setMessage(getString(R.string.camera_start_on_pc, pc.name))
                .setPositiveButton(R.string.action_got_it, null).open()
            return
        }
        withCameraPermission {
            if (!AudioEngine.offerCamera(pc)) Toast.makeText(this, R.string.camera_note_no_answer, Toast.LENGTH_LONG).show()
        }
    }

    private fun withCameraPermission(action: () -> Unit) {
        afterCameraPermission = action
        if (checkSelfPermission(Manifest.permission.CAMERA) == PackageManager.PERMISSION_GRANTED) runAfterCameraPermission()
        else requestPermissions(arrayOf(Manifest.permission.CAMERA), REQ_CAMERA_RELAY)
    }

    /** The answer arrives before this screen is in front again, and the
     * camera may only open from the front: whichever comes last runs it. */
    private fun runAfterCameraPermission() {
        if (!AudioEngine.uiInForeground ||
            checkSelfPermission(Manifest.permission.CAMERA) != PackageManager.PERMISSION_GRANTED) return
        val action = afterCameraPermission ?: return
        afterCameraPermission = null
        action()
    }

    private fun flipCameraSetting(key: String, default: Boolean) {
        val p = AppSettings.prefs(this)
        p.edit().putBoolean(key, !p.getBoolean(key, default)).apply()
        AudioEngine.restartCamera()
        refreshUi()
    }

    private fun refreshCamera(connected: Boolean) {
        val e = AudioEngine
        val on = e.cameraRelayActive
        // Some phones take the camera away once the screen is off, so it must not time out.
        if (on) window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
        else window.clearFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
        prepareSmallWindow()
        tvCameraIdle.visibility = if (connected) View.GONE else View.VISIBLE
        cameraLive.visibility = if (on) View.VISIBLE else View.GONE
        refreshCameraAsk()
        if (!connected) return
        val supported = e.cameraPcs().isNotEmpty()
        setSwitch(swCamera, on || e.cameraOffering)
        swCamera.isEnabled = on || supported
        val note = e.cameraNote
        tvCameraState.text = when {
            on && e.cameraStuck -> getString(R.string.camera_state_stuck)
            on && e.cameraStreaming -> getString(R.string.camera_state_sharing, e.cameraPcName)
            on -> getString(R.string.camera_state_opening)
            e.cameraOffering -> getString(R.string.camera_state_waiting)
            !supported -> getString(if (e.userPaused) R.string.state_paused else R.string.camera_state_unsupported)
            note != null -> getString(note)
            else -> getString(R.string.camera_card_desc)
        }
        tvCameraState.setTextColor(when {
            on && e.cameraStreaming && !e.cameraStuck -> accent
            on || e.cameraOffering || (note != null && supported) -> warn
            else -> text2
        })
        if (!on) { shownPreview = null; ivCamera.setImageDrawable(null); ivSmallWindow.setImageDrawable(null); return }
        val p = AppSettings.prefs(this)
        btnCameraLens.setText(if (p.getBoolean(AppSettings.KEY_CAMERA_FRONT, false)) R.string.camera_use_back else R.string.camera_use_front)
        tvCameraUse.text = getString(R.string.camera_use_on_pc, e.cameraNameOnPc)
        btnCameraQuality.setText(if (p.getBoolean(AppSettings.KEY_CAMERA_HD, true)) R.string.camera_quality_hd else R.string.camera_quality_smooth)
        showCameraPreview()
    }

    /** The picture on the card is the frame the PC gets, turned upright. */
    private fun showCameraPreview() {
        val p = AudioEngine.cameraPreview ?: return
        if (p === shownPreview) return
        shownPreview = p
        previewWorker.execute {
            val raw = BitmapFactory.decodeByteArray(p.jpeg, 0, p.jpeg.size,
                BitmapFactory.Options().apply { inSampleSize = 2; inPreferredConfig = Bitmap.Config.RGB_565 }) ?: return@execute
            val m = Matrix().apply {
                postRotate(p.turn.toFloat())
                if (p.front) postScale(-1f, 1f) // people expect their own picture mirrored
            }
            val upright = Bitmap.createBitmap(raw, 0, 0, raw.width, raw.height, m, true)
            handler.post {
                if (!AudioEngine.cameraRelayActive) return@post
                ivCamera.setImageBitmap(upright)
                ivSmallWindow.setImageBitmap(upright)
            }
        }
    }

    /** A PC wants the camera: ask, and take the question away when it is no longer open. */
    private fun refreshCameraAsk() {
        val asking = AudioEngine.cameraRequests().firstOrNull()
        if (asking == cameraAskFor) return
        cameraAsk?.dismiss()
        cameraAsk = null
        cameraAskFor = asking
        if (asking == null) return
        cameraAsk = AlertDialog.Builder(this)
            .setTitle(R.string.camera_ask_title)
            .setMessage(getString(R.string.camera_ask_msg, asking.name))
            .setPositiveButton(R.string.camera_ask_allow) { _, _ ->
                withCameraPermission {
                    if (!AudioEngine.approveCamera(asking)) Toast.makeText(this, R.string.camera_request_expired, Toast.LENGTH_LONG).show()
                }
            }
            .setNegativeButton(R.string.camera_ask_deny) { _, _ -> AudioEngine.declineCamera(asking) }
            .setOnCancelListener { AudioEngine.declineCamera(asking) }
            .open()
    }

    // ---------------- the small window ----------------
    // Whoever leaves the app with the camera on still sees its picture, in a small window above other
    // apps (picture-in-picture). Closing that window switches the camera off. With the screen off, and on
    // phones without such windows, the camera goes on as long as the ongoing notification says so.

    private val smallWindows by lazy { packageManager.hasSystemFeature(PackageManager.FEATURE_PICTURE_IN_PICTURE) }
    private var started = false
    private var leftSmallWindow = false // it was opened up or closed, and which of the two is not known yet
    private var toldSystem = "" // what it was told last about the small window

    private fun smallWindow(): PictureInPictureParams {
        val picture = ivCamera.drawable
        val b = PictureInPictureParams.Builder()
        if (picture != null) {
            b.setAspectRatio(Rational(picture.intrinsicWidth, picture.intrinsicHeight))
            // The picture on the card is where the small window grows out of.
            val at = Rect()
            if (overlayStack.current == null && ivCamera.getGlobalVisibleRect(at) && at.height() == ivCamera.height) {
                val shown = RectF(0f, 0f, picture.intrinsicWidth.toFloat(), picture.intrinsicHeight.toFloat())
                ivCamera.imageMatrix.mapRect(shown)
                shown.offset(at.left.toFloat(), at.top.toFloat())
                b.setSourceRectHint(Rect().also { shown.round(it) })
            }
        }
        if (Build.VERSION.SDK_INT >= 31) b.setAutoEnterEnabled(AudioEngine.cameraRelayActive)
        return b.build()
    }

    /** Told in advance, the system shrinks the app in one movement as soon as it is left. */
    private fun prepareSmallWindow() {
        if (!smallWindows) return
        val params = smallWindow()
        val now = "${AudioEngine.cameraRelayActive} $params"
        if (now == toldSystem) return
        toldSystem = now
        try { setPictureInPictureParams(params) } catch (_: RuntimeException) {}
    }

    /** False when there is nothing to show, or small windows are switched off for this app. */
    private fun shrink(): Boolean = smallWindows && AudioEngine.cameraRelayActive &&
        try { enterPictureInPictureMode(smallWindow()) } catch (_: RuntimeException) { false }

    override fun onUserLeaveHint() {
        super.onUserLeaveHint()
        if (Build.VERSION.SDK_INT < 31) shrink() // later versions do it by themselves, see prepareSmallWindow
    }

    private fun showSmall(small: Boolean) {
        ivSmallWindow.visibility = if (small) View.VISIBLE else View.GONE
        handler.removeCallbacks(smallWindowRunnable)
        if (small) handler.post(smallWindowRunnable)
    }

    private val smallWindowRunnable = object : Runnable {
        override fun run() {
            if (!isInPictureInPictureMode) return
            // Switched off at the PC, or the PC is gone: nothing is left to show.
            if (!AudioEngine.cameraRelayActive) { moveTaskToBack(true); return }
            showCameraPreview()
            prepareSmallWindow() // the phone may have been turned
            handler.postDelayed(this, 66)
        }
    }

    override fun onPictureInPictureModeChanged(small: Boolean, newConfig: Configuration) {
        super.onPictureInPictureModeChanged(small, newConfig)
        showSmall(small)
        if (small) return
        // Closed: the screen has stopped, or is about to. Opened up: it resumes.
        if (started) leftSmallWindow = true else AudioEngine.endCameraShare()
    }

    override fun onStart() {
        super.onStart()
        started = true
        showSmall(isInPictureInPictureMode)
    }

    override fun onStop() {
        super.onStop()
        started = false
        if (isChangingConfigurations) return
        if (leftSmallWindow) AudioEngine.endCameraShare()
        // Without the service there is no notification, and no camera for an app that is out of sight.
        else if (!AudioEngine.cameraRelayActive || !BridgeService.isRunning) AudioEngine.endCameraShare("left_app")
    }

    // ---------------- permissions ----------------

    // A user gesture survives a permission sheet and asynchronous FGS startup.
    // No QR token, code or destination is written to preferences or saved state.
    private fun withReadyBridge(whenReady: () -> Unit) {
        val needMic = checkSelfPermission(Manifest.permission.RECORD_AUDIO) != PackageManager.PERMISSION_GRANTED
        val offerNotifications = Build.VERSION.SDK_INT >= 33 &&
            checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED &&
            !AppSettings.prefs(this).getBoolean("offered_notification_permission", false)
        val next = startGate.begin(AudioEngine.running, needMic || offerNotifications, whenReady)
        if (next == BridgeStartGate.Step.REQUEST) {
            val needed = ArrayList<String>()
            if (needMic) needed.add(Manifest.permission.RECORD_AUDIO)
            if (offerNotifications && Build.VERSION.SDK_INT >= 33) {
                AppSettings.prefs(this).edit().putBoolean("offered_notification_permission", true).apply()
                needed.add(Manifest.permission.POST_NOTIFICATIONS)
            }
            requestPermissions(needed.toTypedArray(), REQ_AUDIO)
        } else if (next == BridgeStartGate.Step.START) startRequestedBridge()
    }

    private fun startRequestedBridge() {
        startGate.starting(android.os.SystemClock.elapsedRealtime())
        try {
            if (!AudioEngine.running) startBridge()
            drainRequestedBridge()
        } catch (e: RuntimeException) {
            startGate.clear()
            Toast.makeText(this, getString(R.string.bridge_start_failed, e.javaClass.simpleName), Toast.LENGTH_LONG).show()
        }
    }

    private fun drainRequestedBridge() {
        if (startGate.tick(AudioEngine.running, android.os.SystemClock.elapsedRealtime()) == BridgeStartGate.Step.TIMED_OUT) {
            Toast.makeText(this, getString(R.string.bridge_start_failed, AudioEngine.statusText), Toast.LENGTH_LONG).show()
        }
    }

    override fun onRequestPermissionsResult(requestCode: Int, permissions: Array<out String>, grantResults: IntArray) {
        super.onRequestPermissionsResult(requestCode, permissions, grantResults)
        if (requestCode == REQ_AUDIO) {
            val granted = checkSelfPermission(Manifest.permission.RECORD_AUDIO) == PackageManager.PERMISSION_GRANTED
            when (startGate.permissions(granted)) {
                BridgeStartGate.Step.START -> startRequestedBridge()
                BridgeStartGate.Step.DENIED -> Toast.makeText(this, R.string.mic_perm_toast, Toast.LENGTH_LONG).show()
                else -> Unit
            }
        } else if (requestCode == REQ_CAMERA && grantResults.isNotEmpty() && grantResults[0] == PackageManager.PERMISSION_GRANTED) {
            if (overlayScan.visibility == View.VISIBLE) startScanner()
        } else if (requestCode == REQ_CAMERA) {
            tvScanHint.text = getString(R.string.scan_need_camera_perm_short)
            tvScanHint.setTextColor(getColor(R.color.scan_error))
        } else if (requestCode == REQ_CAMERA_RELAY) {
            if (grantResults.firstOrNull() == PackageManager.PERMISSION_GRANTED) runAfterCameraPermission()
            else {
                afterCameraPermission = null
                cameraAskFor?.let { AudioEngine.declineCamera(it, "no_permission") }
                Toast.makeText(this, R.string.camera_need_permission, Toast.LENGTH_LONG).show()
            }
            refreshUi()
        }
    }

    override fun onDestroy() {
        startGate.clear()
        cameraAsk?.dismiss()
        pairAskDialog?.dismiss()
        loading?.dismiss()
        if (isFinishing) AudioEngine.endCameraShare() // swiped away
        previewWorker.shutdownNow()
        contentResolver.unregisterContentObserver(volumeObserver)
        stopScanner()
        // Wave 3 (plan A.1.3 consequence, audit B-02): destroying the
        // Activity no longer stops the engine — Back at home backgrounds
        // the task instead of finishing, and a system-driven destroy
        // must not silently kill the bridge either. The engine stops
        // only on an explicit stop: 全部停止 (btnStart), the
        // notification's disconnect action, or Settings' stop. In
        // Activity-bound mode the engine object simply outlives the UI
        // in the same process and the next launch reattaches to it.
        super.onDestroy()
    }

    // ---------------- lifecycle / polling ----------------

    override fun onResume() {
        super.onResume()
        AudioEngine.uiInForeground = true
        leftSmallWindow = false
        AudioEngine.clearCameraAskNotification() // the question is on screen now
        runAfterCameraPermission()
        refreshPlaybackVolumeSeek() // keys may have moved it while we were away
        polling = true
        handler.post(pollRunnable)
        if (!opened && AudioEngine.startsByItself(this) &&
            checkSelfPermission(Manifest.permission.RECORD_AUDIO) == PackageManager.PERMISSION_GRANTED) withReadyBridge { }
        opened = true
        goOnWithUpdate()
    }

    override fun onPause() {
        polling = false
        handler.removeCallbacks(pollRunnable)
        AudioEngine.uiInForeground = false
        super.onPause()
    }

    private val pollRunnable = object : Runnable {
        override fun run() {
            if (!polling) return
            drainRequestedBridge()
            refreshUi()
            handler.postDelayed(this, 100)
        }
    }

    // ---------------- main refresh ----------------

    /** Moves a switch to where it belongs without acting as if it had been tapped. Not when it is
     * there already: that would restart its animation ten times a second. */
    private fun setSwitch(sw: Switch, on: Boolean) {
        if (sw.isChecked == on) return
        syncing = true
        sw.isChecked = on
        syncing = false
    }

    private fun refreshUi() {
        val e = AudioEngine
        val now = System.currentTimeMillis()
        if (e.running && !wasRunning) searchStartMs = now
        wasRunning = e.running
        val views = e.deviceViews()
        val conn = views.filter { it.connected }

        // header overview (§1: ● N 台推流中 / ● N 台在线 / ○ 暂无在线)
        val onlineCount = views.count { it.online }
        when {
            conn.isNotEmpty() -> { tvStatus.text = getString(R.string.header_streaming, conn.size); tvStatus.setTextColor(text1); viewStatusDot.backgroundTintList = Skin.flat(skin.ok) }
            onlineCount > 0 -> { tvStatus.text = getString(R.string.header_online, onlineCount); tvStatus.setTextColor(text2); viewStatusDot.backgroundTintList = Skin.flat(skin.ok) }
            else -> { tvStatus.text = getString(R.string.header_none_online); tvStatus.setTextColor(text3); viewStatusDot.backgroundTintList = Skin.flat(text3) }
        }

        // unified versioning: NEVER fail silently on a version mismatch
        for (v in views) {
            if (v.versionMismatch && v.pcAppVersion.isNotEmpty()) {
                val key = "${v.deviceId ?: v.ip}@${v.pcAppVersion}"
                if (shownVersionWarnings.add(key)) {
                    AlertDialog.Builder(this)
                        .setTitle(getString(R.string.version_mismatch_title))
                        .setMessage(getString(R.string.version_mismatch_msg, v.pcAppVersion, UpdateChecker.APP_VERSION))
                        .setPositiveButton(getString(R.string.action_check_update_now)) { _, _ -> checkUpdate(manual = true) }
                        .setNegativeButton(getString(R.string.action_got_it), null)
                        .open()
                }
            }
        }

        // reconnect banner (legacy single-purpose) — kept for drop events
        val reconnecting = e.running && conn.isEmpty() && e.reconnectCount > 0 && views.any { it.online }
        bannerReconnect.visibility = if (reconnecting) View.VISIBLE else View.GONE
        if (reconnecting) bannerReconnect.text = getString(R.string.reconnect_banner, e.reconnectCount)

        // how an attempt ended, said once
        for (s in e.sessions.values) if (s.notice != 0) {
            Toast.makeText(this, getString(s.notice, e.registry[s.deviceId ?: ""]?.displayName ?: s.name), Toast.LENGTH_LONG).show()
            s.notice = 0
        }

        // auto-connect / pairing banner (§5): show each engine event once, 3 s
        if (e.lastAutoEventAtMs > lastShownAutoEventAt && e.lastAutoEventAtMs > 0) {
            lastShownAutoEventAt = e.lastAutoEventAtMs
            bannerIps = e.lastAutoEventIps
            tvBannerAutoText.text = "✓ ${e.lastAutoEventText}"
            bannerAuto.visibility = View.VISIBLE
            bannerShownAtMs = now
        }
        if (bannerAuto.visibility == View.VISIBLE && now - bannerShownAtMs > 3000) {
            bannerAuto.visibility = View.GONE
        }

        // hero / overview
        val asking = views.firstOrNull { it.asking }
        val only = conn.singleOrNull()
        onlyPc = only
        (tvHeroEyebrow.parent as View).visibility = if (e.running) View.VISIBLE else View.GONE
        when {
            conn.isNotEmpty() -> {
                tvHeroEyebrow.text = getString(R.string.hero_live_eyebrow)
                tvHeroEyebrow.setTextColor(accent)
                tvHeroTitle.text = only?.name ?: resources.getQuantityString(R.plurals.pcs_connected, conn.size, conn.size)
                tvHeroSub.text = if (only == null) conn.joinToString(getString(R.string.list_separator)) { it.name }
                    else ((now - only.connectedSinceMs) / 1000).coerceAtLeast(0).let { getString(R.string.elapsed_streaming, it / 60, it % 60) }
            }
            e.userPaused -> {
                tvHeroEyebrow.text = getString(R.string.state_paused)
                tvHeroEyebrow.setTextColor(warn)
                tvHeroTitle.text = getString(R.string.hero_paused_title)
                tvHeroSub.text = getString(R.string.hero_paused_sub)
            }
            asking != null -> {
                tvHeroEyebrow.text = getString(R.string.hero_asking_eyebrow)
                tvHeroEyebrow.setTextColor(warn)
                tvHeroTitle.text = getString(R.string.hero_asking)
                tvHeroSub.text = getString(if (asking.paired) R.string.hero_asking_connect else R.string.hero_asking_pair, asking.name)
            }
            e.running -> {
                tvHeroEyebrow.text = getString(R.string.hero_searching_eyebrow)
                tvHeroEyebrow.setTextColor(warn)
                tvHeroTitle.text = if (onlineCount > 0) getString(R.string.hero_online_not_streaming, onlineCount) else getString(R.string.status_searching_pc)
                tvHeroSub.text = troubleText() ?: getString(
                    if (views.any { it.paired && it.online && !it.connecting }) R.string.hero_tap_connect else R.string.hero_auto_hint)
            }
            else -> {
                tvHeroTitle.text = getString(R.string.hero_not_started)
                tvHeroSub.text = getString(R.string.hero_hint_first_run)
            }
        }

        // latency badge = worst connected RTT (§1)
        val rtt = e.worstRttMs
        tvLatencyBadge.visibility = if (conn.isEmpty()) View.GONE else View.VISIBLE
        when {
            conn.isEmpty() -> Unit
            only?.versionMismatch == true -> badge(tvLatencyBadge, getString(R.string.badge_pc_version_mismatch), error)
            rtt < 0 -> badge(tvLatencyBadge, getString(R.string.latency_measuring), text2)
            rtt < 30 -> badge(tvLatencyBadge, getString(R.string.latency_good, rtt), skin.okText)
            rtt <= 80 -> badge(tvLatencyBadge, getString(R.string.latency_fair, rtt), warn)
            else -> badge(tvLatencyBadge, getString(R.string.latency_poor, rtt), error)
        }

        val connVis = if (conn.isNotEmpty()) View.VISIBLE else View.GONE
        liveBlock.visibility = connVis
        val statsVis = if (conn.isNotEmpty() && showStats) View.VISIBLE else View.GONE
        chipRow.visibility = statsVis
        tvStats.visibility = statsVis
        rowActions.visibility = connVis
        btnStats.text = getString(R.string.conn_details) + if (showStats) " ▴" else " ▾"
        val onlyVis = if (only != null) View.VISIBLE else View.GONE
        btnPcMenu.visibility = onlyVis
        rowAutoConnect.visibility = onlyVis
        btnDisconnect.visibility = onlyVis
        if (only != null) {
            setSwitch(swAutoConnect, only.autoConnect)
            tvAutoConnect.setText(if (only.justAutoConnected) R.string.card_auto_connected_just_now else R.string.label_auto_connect)
            tvAutoConnect.setTextColor(if (only.justAutoConnected) accent else text1)
        }
        // The only PC there is has the card above, so there is nothing left to list.
        deviceSection.visibility = if (only != null && views.size == 1) View.GONE else View.VISIBLE
        val flash = only != null && flashing(only, now)
        if (flash != (heroCard.foreground != null)) {
            heroCard.foreground = if (flash) getDrawable(R.drawable.fg_flash) else null
            heroCard.foregroundTintList = Skin.flat(skin.accent)
        }
        refreshCamera(conn.isNotEmpty())
        if (conn.isNotEmpty()) {
            val micOn = e.micEnabled && only?.micSend != false
            val speakerOn = e.speakerEnabled && only?.speakerRecv != false && only?.muted != true
            setSwitch(swMic, micOn)
            setSwitch(swSpeaker, speakerOn)
            // The meters show what gets through, so they never move here for sound the PC does not take.
            val pcMic = pcSilence(true, only?.pcMic ?: "")
            val pcSpeaker = pcSilence(false, only?.pcSpeaker ?: "")
            val micFlows = micOn && pcMic == null && !e.uplinkCallPaused
            val speakerFlows = speakerOn && pcSpeaker == null
            paintMeter(micSegs, e.micLevel, skin.accent, micFlows)
            paintMeter(spkSegs, e.speakerLevel, skin.sky, speakerFlows)
            tvMicDb.text = levelDb(if (micFlows) e.micLevel else 0f)
            tvSpkDb.text = levelDb(if (speakerFlows) e.speakerLevel else 0f)
            // Each PC has a volume of its own, 70 % to begin with, set by the slider there. Worth
            // a word only when it is so low that the speaker seems broken.
            val volume = only?.let { Protocol.percentForGain(it.speakerVolume) } ?: 100
            tvPcVolume.visibility = if (speakerOn && volume < 30) View.VISIBLE else View.GONE
            tvPcVolume.text = getString(R.string.pc_volume_low, volume)
            if (e.currentRateCode == Protocol.RATE_48K) {
                chipRate.text = "48 kHz"; chipRate.setTextColor(text1)
            } else {
                chipRate.text = getString(R.string.chip_rate_optimized, e.sampleRateHz / 1000); chipRate.setTextColor(warn)
            }
            tvStats.text = (only?.let { pcLine(it) + "\n" } ?: "") + getString(
                R.string.stats_format,
                conn.count { micOn && it.micSend }, conn.count { speakerOn && it.speakerRecv },
                e.worstLossPct, e.worstJitterMs, e.displayBufferMs, e.rxPackets
            )
            // mic state (board item #3): a call-paused uplink and a
            // watchdog-rebuilt capture are named, not silent.
            tvMicState.text = when {
                !micOn -> getString(R.string.mic_card_desc)
                e.uplinkCallPaused -> getString(R.string.mic_state_call_paused)
                e.captureSilenced -> getString(R.string.mic_state_taken)
                e.captureFaultActive -> "⚠ ${e.captureFaultText ?: getString(R.string.capture_fault_rebuilt)}"
                pcMic != null -> pcMic
                else -> getString(R.string.mic_state_sending)
            }
            tvMicState.setTextColor(when {
                !micOn -> text2
                e.uplinkCallPaused || e.captureSilenced -> warn
                e.captureFaultActive -> error
                pcMic != null -> warn
                else -> accent
            })
            findViewById<TextView>(R.id.tvEchoStatus).text = echoStatusText()
            tvSpkState.text = when {
                !speakerOn -> getString(R.string.speaker_card_desc)
                e.downlinkFocusPaused -> getString(R.string.speaker_state_focus_paused)
                e.playoutFaultActive -> "⚠ ${e.playoutFaultText ?: getString(R.string.playout_fault_default)}"
                pcSpeaker != null -> pcSpeaker
                e.downlinkDucked -> getString(R.string.speaker_state_ducked)
                else -> getString(if (conn.size > 1) R.string.speaker_state_playing_mix else R.string.speaker_state_playing)
            }
            tvSpkState.setTextColor(when {
                !speakerOn -> text2
                e.downlinkFocusPaused -> warn
                e.playoutFaultActive -> error
                pcSpeaker != null -> warn
                e.downlinkDucked -> text2
                else -> sky
            })
            // loop-guard note (defect 5c): visible for a few seconds after a block
            tvLoopGuardNote.visibility = if (e.loopGuardNoteActive) View.VISIBLE else View.GONE
        }

        // re-entry prompt banner (v2.1, mode=每次询问): engine holds the ask
        val ask = e.pendingReturnAsk
        if (ask != null) {
            tvReturnAskText.text = getString(R.string.return_ask_text, ask.name)
            bannerReturnAsk.visibility = View.VISIBLE
        } else if (bannerReturnAsk.visibility == View.VISIBLE) {
            bannerReturnAsk.visibility = View.GONE
        }

        // headset banner (headset inheritance): a headset appeared mid-session
        val hsName = e.pendingHeadsetName
        if (hsName != null) {
            tvHeadsetText.text = if (e.outputDeviceSel == "auto") getString(R.string.headset_detected_auto, hsName)
                else getString(R.string.headset_detected, hsName)
            bannerHeadset.visibility = View.VISIBLE
        } else if (bannerHeadset.visibility == View.VISIBLE) {
            bannerHeadset.visibility = View.GONE
        }

        // settings open: keep the device pickers + actual-route lines live
        if (overlaySettings.visibility == View.VISIBLE) {
            val sig = (e.commDevices().joinToString("|") { "${it.type}:${it.name}" }) +
                "#" + e.outputRouteText + "#" + e.actualInputText() + "#" + e.echoSuppressionEnabled + e.headsetOutputActive
            if (sig != lastDeviceSignature) {
                lastDeviceSignature = sig
                buildDevicePickers()
                refreshSettingsStates()
            }
        }

        // One button to get going; a quieter one at the end of the page to stop.
        val idle = !e.running || e.userPaused
        btnStart.visibility = if (idle) View.VISIBLE else View.GONE
        btnStart.setText(if (e.running) R.string.btn_continue_connect else R.string.action_start_search)
        btnStop.visibility = if (idle) View.GONE else View.VISIBLE
        btnStop.setText(if (conn.isEmpty()) R.string.btn_stop_service else R.string.btn_stop_all)

        // FB-12: a device that just disconnected loses any manual
        // expansion, so it collapses back to a chip on its own (A.2.3).
        val nowConnectedIds = views.filter { it.connected }.mapNotNull { it.deviceId }.toSet()
        val pruned = InteractionPolicy.pruneManualExpanded(manualExpandedIds, prevConnectedIds, nowConnectedIds)
        if (pruned != manualExpandedIds) manualExpandedIds = pruned.toMutableSet()
        prevConnectedIds = nowConnectedIds
        anyConnectedNow = nowConnectedIds.isNotEmpty()

        // device cards (rebuild only on signature change; the FB-12
        // form, pin and connecting state are part of the signature so
        // density changes re-render in the same poll that causes them)
        val sig = views.joinToString("|") { v ->
            "${v.deviceId}/${v.ip}/${v.paired}/${v.online}/${v.connected}/${(v.rttMs / 5).toInt()}/${v.autoConnect}/${v.micSend}/${v.speakerRecv}/${(v.speakerVolume * 20).toInt()}/${v.muted}/${v.autoPaused}/${v.justAutoConnected}/${v.name}/${formOf(v)}/${v.pinned}/${v.connecting}/${v.asking}/${v.pcMic}/${v.pcSpeaker}"
        } + "#flash$flashDeviceId"
        val cardsChanged = sig != lastCardSignature
        if (cardsChanged && now >= listAnimUntilMs && !draggingVolume) {
            lastCardSignature = sig
            rebuildDeviceCards(views, now)
        }
        pollPullRefresh(now, cardsChanged)
        if (e.running && views.isEmpty() && now - searchStartMs > 5000) {
            tvNoDevice.visibility = View.VISIBLE
            tvNoDevice.text = getString(R.string.no_device_text)
        } else {
            tvNoDevice.visibility = View.GONE
        }

        if (overlayDiscover.visibility == View.VISIBLE) refreshDiscoverSheet(views)
        refreshPairAsk(now)
        pollPairingProgress(now)
    }

    /** Why no sound flows although all is well here: the reason lies at the PC. */
    private fun pcSilence(mic: Boolean, state: String): String? = when (state) {
        "" -> null
        "paused" -> getString(R.string.pc_paused)
        "loop" -> getString(R.string.pc_speaker_loop)
        "no_device" -> getString(if (mic) R.string.pc_mic_no_device else R.string.pc_speaker_no_device)
        else -> getString(if (mic) R.string.pc_mic_off else R.string.pc_speaker_off)
    }

    /** Shared by the channel card and Settings. How it is done stands in the connection log. */
    private fun echoStatusText(): String {
        val now = AudioEngine.echoStatus
        return when {
            !AudioEngine.echoSuppressionEnabled -> getString(R.string.echo_off)
            AudioEngine.headsetOutputActive -> getString(R.string.echo_on_headset)
            now.active && now.removedDb >= 6f -> getString(R.string.echo_working, now.removedDb.toInt())
            else -> getString(R.string.echo_on)
        }
    }

    /** Why no PC turns up or answers, once there is a likely reason. */
    private fun troubleText(): String? = when (AudioEngine.currentVerdict) {
        DiscoveryDiag.Verdict.VISIBLE_UNREACHABLE, DiscoveryDiag.Verdict.WRONG_NETWORK,
        DiscoveryDiag.Verdict.SEND_NO_RECEIVE, DiscoveryDiag.Verdict.AUTO_PAUSED -> AudioEngine.statusText
        else -> null
    }

    // ---------------- device cards ----------------

    private fun dp(v: Int): Int = (v * resources.displayMetrics.density).toInt()

    private fun sectionTitle(text: String): TextView {
        val tv = TextView(this)
        tv.text = text
        tv.setTextColor(text1)
        tv.textSize = 16f
        tv.typeface = android.graphics.Typeface.DEFAULT_BOLD
        val lp = LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT)
        lp.topMargin = dp(16)
        tv.layoutParams = lp
        return tv
    }

    /** FB-12 density form for one paired device (plan A.2.2): the pure
     *  rule lives in InteractionPolicy; this only gathers the inputs. */
    private fun formOf(v: AudioEngine.DeviceView): InteractionPolicy.DeviceForm =
        InteractionPolicy.formFor(InteractionPolicy.FormInput(
            connected = v.connected,
            connecting = v.connecting,
            pairingTarget = isPairingTarget(v),
            manualExpanded = v.deviceId != null && manualExpandedIds.contains(v.deviceId)))

    private fun isPairingTarget(v: AudioEngine.DeviceView): Boolean =
        v.deviceId != null && (v.deviceId == awaitingId || (confirmShown && v.deviceId == confirmId))

    private fun confirmSession(): AudioEngine.Session? = confirmId?.let { AudioEngine.sessionOf(it) }

    /** Ask this PC to pair. Both screens then show the same digits to compare. */
    private fun requestPair(ip: String, deviceId: String?) {
        withReadyBridge {
            AudioEngine.pairAndConnect(ip, null)
            awaitPairing(deviceId, R.string.chip_connecting)
        }
        if (overlayStack.current == InteractionPolicy.Overlay.DISCOVER) closeTopOverlay()
    }

    private fun awaitPairing(deviceId: String?, hint: Int) {
        awaitingId = deviceId
        awaitingHint = hint
        lastCardSignature = ""
    }

    private fun cancelPairRequest(v: AudioEngine.DeviceView) {
        AudioEngine.cancelPairing(v.deviceId?.let { AudioEngine.sessionOf(it) }?.ip ?: v.ip)
        awaitingId = null
        lastCardSignature = ""
    }

    /** Someone pressed "pair" for this phone on a PC. */
    private fun refreshPairAsk(now: Long) {
        val ask = AudioEngine.pairAsk ?: return
        AudioEngine.pairAsk = null
        if (now - ask.atMs > 120_000 || pairAskDialog?.isShowing == true || confirmShown || awaitingId != null) return
        pairAskDialog = AlertDialog.Builder(this)
            .setTitle(R.string.pair_ask_title)
            .setMessage(getString(R.string.pair_ask_msg, ask.name))
            .setPositiveButton(R.string.action_pair) { _, _ -> requestPair(ask.ip, AudioEngine.sessions[ask.ip]?.deviceId) }
            .setNegativeButton(R.string.action_ignore, null)
            .open()
    }

    private fun rebuildDeviceCards(views: List<AudioEngine.DeviceView>, now: Long) {
        deviceContainer.removeAllViews()
        val below = views.filter { it !== onlyPc } // that one has the card at the top
        val paired = below.filter { it.paired }
        val fresh = below.filter { !it.paired }
        val expanded = paired.filter { formOf(it) == InteractionPolicy.DeviceForm.CARD }
        val compact = paired.filter { formOf(it) == InteractionPolicy.DeviceForm.CHIP }
            .sortedWith { a, b ->
                InteractionPolicy.COMPACT_ORDER.compare(
                    InteractionPolicy.CompactKey(a.pinned, a.online, a.lastSeenMs),
                    InteractionPolicy.CompactKey(b.pinned, b.online, b.lastSeenMs))
            }
        if (expanded.isNotEmpty()) {
            deviceContainer.addView(sectionTitle(getString(R.string.section_my_pcs)))
            for (v in expanded) deviceContainer.addView(buildPairedCard(v, now))
        }
        if (compact.isNotEmpty()) {
            deviceContainer.addView(sectionTitle(getString(R.string.section_my_pcs_disconnected, compact.size)))
            for (v in compact) deviceContainer.addView(buildPairedChip(v, now))
        }
        if (fresh.isNotEmpty()) {
            deviceContainer.addView(sectionTitle(getString(R.string.section_new_devices)))
            for (v in fresh) deviceContainer.addView(buildUnpairedRow(v))
        }
        // Form transitions (plan A.2.3): a device whose form changed
        // since the last rebuild fades into its new shape over 220 ms;
        // a manual tap additionally animates the height (below).
        val currentIds = paired.mapNotNull { it.deviceId }.toSet()
        lastForms.keys.retainAll(currentIds)
        var anyFormChanged = false
        for (v in paired) {
            val id = v.deviceId ?: continue
            val form = formOf(v)
            val prev = lastForms.put(id, form)
            if (prev != null && prev != form && pendingFormAnim?.first != id) {
                findTaggedDeviceView(id)?.let { view ->
                    view.alpha = 0f
                    view.animate().alpha(1f).setDuration(220)
                        .setInterpolator(overlayInterpolator).start()
                }
                anyFormChanged = true
            }
        }
        if (anyFormChanged) listAnimUntilMs = maxOf(listAnimUntilMs, now + 220)
        pendingFormAnim?.let { (id, fromHeight) ->
            pendingFormAnim = null
            animateFormChange(id, fromHeight, now)
        }
    }

    private fun findTaggedDeviceView(deviceId: String): View? {
        for (i in 0 until deviceContainer.childCount) {
            val child = deviceContainer.getChildAt(i)
            if (child.tag == deviceId) return child
        }
        return null
    }

    /** Height animation for a manual expand/collapse (220 ms, plan
     *  A.2.3): the list rebuild is signature-frozen while it runs so
     *  the animating view is not swapped out mid-flight. */
    private fun animateFormChange(deviceId: String, fromHeight: Int, now: Long) {
        val target = findTaggedDeviceView(deviceId) ?: return
        listAnimUntilMs = maxOf(listAnimUntilMs, now + 220)
        target.post {
            val targetHeight = target.height
            if (targetHeight <= 0 || fromHeight <= 0) return@post
            val lp = target.layoutParams
            lp.height = fromHeight
            target.layoutParams = lp
            val anim = ValueAnimator.ofInt(fromHeight, targetHeight)
            anim.duration = 220
            anim.interpolator = overlayInterpolator
            anim.addUpdateListener { a ->
                lp.height = a.animatedValue as Int
                target.layoutParams = lp
            }
            anim.addListener(object : AnimatorListenerAdapter() {
                override fun onAnimationEnd(a: Animator) {
                    lp.height = ViewGroup.LayoutParams.WRAP_CONTENT
                    target.layoutParams = lp
                }
            })
            anim.start()
        }
    }

    /** FB-12 compact row (plan A.2.2, prototype v3): one 54dp line —
     *  icon tile, name, status dot + text, expand chevron. The whole
     *  row is the tap target: tap expands (or retries a guard-paused
     *  auto-connect), long-press opens the same device menu as cards. */
    private fun buildPairedChip(v: AudioEngine.DeviceView, now: Long): View {
        val row = LinearLayout(this)
        row.orientation = LinearLayout.HORIZONTAL
        row.gravity = Gravity.CENTER_VERTICAL
        row.tag = v.deviceId
        row.setBackgroundResource(R.drawable.bg_card)
        mark(row, v, now)
        val lp = LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, dp(54))
        lp.topMargin = dp(8)
        row.layoutParams = lp
        row.setPadding(dp(10), 0, dp(10), 0)
        if (!v.online) row.alpha = 0.75f

        val icon = TextView(this)
        icon.text = "🖥"
        icon.setBackgroundResource(R.drawable.bg_chip)
        icon.setPadding(dp(7), dp(5), dp(7), dp(5))
        row.addView(icon)

        val nameTv = TextView(this)
        nameTv.text = v.name
        nameTv.setTextColor(text1); nameTv.textSize = 14f
        nameTv.typeface = android.graphics.Typeface.DEFAULT_BOLD
        nameTv.maxLines = 1
        nameTv.ellipsize = android.text.TextUtils.TruncateAt.END
        val nlp = LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT)
        nlp.weight = 1f; nlp.marginStart = dp(10)
        nameTv.layoutParams = nlp
        row.addView(nameTv)

        val dot = View(this)
        dot.layoutParams = LinearLayout.LayoutParams(dp(7), dp(7))
        dot.setBackgroundResource(R.drawable.bg_dot)
        dot.backgroundTintList = Skin.flat(when {
            v.autoPaused -> error
            v.online -> skin.ok
            else -> text3
        })
        row.addView(dot)

        val status = TextView(this)
        status.text = when {
            v.autoPaused -> getString(R.string.badge_auto_failed)
            v.online -> getString(R.string.chip_online)
            else -> getString(R.string.chip_offline) + " · " +
                getString(R.string.last_connected_format, formatLastSeen(v.lastSeenMs))
        }
        status.setTextColor(if (v.autoPaused) error else text2)
        status.textSize = 12f
        status.maxLines = 1
        val slp = LinearLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.WRAP_CONTENT)
        slp.marginStart = dp(6)
        status.layoutParams = slp
        row.addView(status)

        if (v.online && !v.autoPaused) {
            val connect = TextView(this)
            connect.text = getString(R.string.action_connect)
            connect.setTextColor(accent); connect.textSize = 14f
            connect.typeface = android.graphics.Typeface.DEFAULT_BOLD
            connect.gravity = Gravity.CENTER
            connect.setPadding(dp(14), 0, dp(6), 0)
            connect.setOnClickListener { AudioEngine.connectDevice(v.ip); lastCardSignature = "" }
            row.addView(connect, LinearLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.MATCH_PARENT))
        }

        val chevron = TextView(this)
        chevron.text = "▾"
        chevron.setTextColor(text3); chevron.textSize = 14f
        val chlp = LinearLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.WRAP_CONTENT)
        chlp.marginStart = dp(6)
        chevron.layoutParams = chlp
        row.addView(chevron)

        row.setOnClickListener {
            if (v.autoPaused) {
                // Guard-paused: a tap retries directly, never expands.
                AudioEngine.retryAutoConnect(v.ip)
                lastCardSignature = ""
                return@setOnClickListener
            }
            val id = v.deviceId ?: return@setOnClickListener
            pendingFormAnim = id to row.height
            manualExpandedIds = mutableSetOf(id) // exclusive (A.2.3)
            lastCardSignature = ""
        }
        wireDeviceLongPress(row, v)
        return row
    }

    /** Long-press on a card or a chip: LONG_PRESS haptic + a brief
     *  press-scale, then the shared device menu (plan A.1.6). Uses the
     *  system long-press duration — no custom timer (A.4). */
    private fun wireDeviceLongPress(view: View, v: AudioEngine.DeviceView) {
        view.setOnLongClickListener { anchor ->
            anchor.performHapticFeedback(HapticFeedbackConstants.LONG_PRESS)
            anchor.animate().scaleX(0.98f).scaleY(0.98f).setDuration(120)
                .withEndAction { anchor.animate().scaleX(1f).scaleY(1f).setDuration(120).start() }
                .start()
            showDeviceMenu(anchor, v)
            true
        }
    }

    /** A pill in a paler shade of its text. */
    private fun badge(tv: TextView, text: String, color: Int) {
        tv.text = text
        tv.setTextColor(color)
        tv.backgroundTintList = Skin.flat(if (color == text2) getColor(R.color.surface_in) else skin.dim(color))
    }

    private fun badgeView(text: String, color: Int): TextView {
        val tv = TextView(this)
        tv.setBackgroundResource(R.drawable.bg_badge)
        tv.textSize = 12f
        tv.typeface = android.graphics.Typeface.DEFAULT_BOLD
        badge(tv, text, color)
        return tv
    }

    /** A PC that was just paired lights up; a connected one has a bar at its side. */
    private fun mark(card: View, v: AudioEngine.DeviceView, now: Long) {
        val flash = flashing(v, now)
        if (!flash && !v.connected) return
        card.foreground = getDrawable(if (flash) R.drawable.fg_flash else R.drawable.fg_live)
        card.foregroundTintList = Skin.flat(skin.accent)
    }

    private fun flashing(v: AudioEngine.DeviceView, now: Long): Boolean =
        v.deviceId != null && v.deviceId == flashDeviceId && now < flashUntilMs

    /** What the PC runs, where it is and which version it has. */
    private fun pcLine(v: AudioEngine.DeviceView): String =
        "${v.os.ifEmpty { getString(R.string.pc_default_name) }} · ${v.ip}" +
            if (v.pcAppVersion.isNotEmpty()) getString(R.string.card_sub_pc_version_suffix, v.pcAppVersion) else ""

    private fun buildPairedCard(v: AudioEngine.DeviceView, now: Long): View {
        val card = LinearLayout(this)
        card.orientation = LinearLayout.VERTICAL
        card.tag = v.deviceId
        card.setBackgroundResource(if (v.online) R.drawable.bg_card_online else R.drawable.bg_card)
        mark(card, v, now)
        val lp = LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT)
        lp.topMargin = dp(10)
        card.layoutParams = lp

        val dimAlpha = if (v.online) 1.0f else 0.55f

        // header block (dims when offline)
        val header = LinearLayout(this); header.orientation = LinearLayout.VERTICAL; header.alpha = dimAlpha
        val nameRow = LinearLayout(this); nameRow.orientation = LinearLayout.HORIZONTAL; nameRow.gravity = Gravity.CENTER_VERTICAL
        val dot = View(this)
        dot.layoutParams = LinearLayout.LayoutParams(dp(8), dp(8))
        dot.setBackgroundResource(R.drawable.bg_dot)
        dot.backgroundTintList = Skin.flat(if (v.online) skin.ok else text3)
        nameRow.addView(dot)
        val nameTv = TextView(this)
        nameTv.text = "🖥  ${v.name}"
        nameTv.setTextColor(text1); nameTv.textSize = 16f; nameTv.typeface = android.graphics.Typeface.DEFAULT_BOLD
        val nlp = LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT); nlp.weight = 1f; nlp.marginStart = dp(8)
        nameTv.layoutParams = nlp
        nameRow.addView(nameTv)
        when {
            v.versionMismatch -> nameRow.addView(badgeView(getString(R.string.badge_pc_version_mismatch), error))
            v.connected && v.rttMs >= 0 -> {
                val (col, word) = when {
                    v.rttMs < 30 -> skin.okText to getString(R.string.quality_good)
                    v.rttMs <= 80 -> warn to getString(R.string.quality_fair)
                    else -> error to getString(R.string.quality_poor)
                }
                nameRow.addView(badgeView(String.format("%.0f ms · %s", v.rttMs, word), col))
            }
            v.connected -> nameRow.addView(badgeView(getString(R.string.badge_connected), text2))
            v.asking -> nameRow.addView(badgeView(getString(R.string.badge_asking), warn))
            v.autoPaused -> nameRow.addView(badgeView(getString(R.string.badge_auto_failed), error))
            v.connecting -> nameRow.addView(badgeView(getString(R.string.chip_connecting), text2))
            v.online -> nameRow.addView(badgeView(getString(R.string.badge_online_not_connected), text2))
            else -> nameRow.addView(badgeView(getString(R.string.badge_offline), text2))
        }
        // Rename, forget and pin: a long press opens the same menu, but nothing shows that it does.
        val more = TextView(this)
        more.text = "⋮"; more.setTextColor(text2); more.textSize = 20f; more.gravity = Gravity.CENTER
        more.minWidth = dp(40); more.minHeight = dp(40)
        more.contentDescription = getString(R.string.action_more)
        more.setOnClickListener { showDeviceMenu(it, v) }
        nameRow.addView(more)
        header.addView(nameRow)
        val sub = TextView(this)
        sub.text = pcLine(v)
        sub.setTextColor(text2); sub.textSize = 12f; sub.typeface = android.graphics.Typeface.MONOSPACE
        header.addView(sub)
        card.addView(header)
        // FB-12: tapping the header of a manually expanded card folds
        // it back to a chip. A connected card never collapses by hand
        // (plan A.2.2) — the tap explains instead; state-driven cards
        // (connecting / pairing) ignore the tap entirely.
        header.setOnClickListener {
            val id = v.deviceId ?: return@setOnClickListener
            when {
                v.connected -> Toast.makeText(this,
                    R.string.connected_cannot_collapse_toast, Toast.LENGTH_SHORT).show()
                manualExpandedIds.contains(id) -> {
                    pendingFormAnim = id to card.height
                    manualExpandedIds.remove(id)
                    lastCardSignature = ""
                }
            }
        }

        // auto-connect row — NEVER dimmed/disabled, even offline (§3.3 hard rule)
        val autoRow = LinearLayout(this); autoRow.orientation = LinearLayout.HORIZONTAL; autoRow.gravity = Gravity.CENTER_VERTICAL
        val alp = LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT); alp.topMargin = dp(8)
        autoRow.layoutParams = alp
        val autoLabel = TextView(this)
        if (v.justAutoConnected && v.connected) {
            autoLabel.text = getString(R.string.card_auto_connected_just_now)
            autoLabel.setTextColor(accent)
        } else {
            autoLabel.text = getString(R.string.label_auto_connect)
            autoLabel.setTextColor(text1)
        }
        autoLabel.textSize = 13f
        val allp = LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT); allp.weight = 1f
        autoLabel.layoutParams = allp
        autoRow.addView(autoLabel)
        val swAuto = Switch(this)
        swAuto.isChecked = v.autoConnect
        swAuto.isEnabled = true
        swAuto.setOnCheckedChangeListener { _, checked ->
            v.deviceId?.let { AudioEngine.setAutoConnect(it, checked) }
            lastCardSignature = ""
        }
        autoRow.addView(swAuto)
        card.addView(autoRow)

        // channels block (dims + disables offline, values preserved)
        val channels = LinearLayout(this); channels.orientation = LinearLayout.VERTICAL; channels.alpha = dimAlpha
        val divider = View(this)
        divider.layoutParams = LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, 1).apply { topMargin = dp(10); bottomMargin = dp(4) }
        divider.setBackgroundColor(getColor(R.color.stroke))
        channels.addView(divider)

        fun switchRow(label: String, checked: Boolean, role: String?, onChange: (Boolean) -> Unit): LinearLayout {
            val row = LinearLayout(this); row.orientation = LinearLayout.HORIZONTAL; row.gravity = Gravity.CENTER_VERTICAL
            val tv = TextView(this); tv.text = label; tv.setTextColor(text1); tv.textSize = 14f
            val tlp = LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT); tlp.weight = 1f
            tv.layoutParams = tlp
            row.addView(tv)
            val sw = Switch(this)
            sw.tag = role
            sw.isChecked = checked
            sw.isEnabled = v.online
            sw.setOnCheckedChangeListener { _, c -> onChange(c); lastCardSignature = "" }
            row.addView(sw)
            return row
        }
        fun pcNote(reason: String?) {
            if (!v.connected || reason == null) return
            channels.addView(TextView(this).apply { text = reason; setTextColor(warn); textSize = 12f })
        }
        channels.addView(switchRow(getString(R.string.switch_mic_to_this_pc), v.micSend, null) { c ->
            v.deviceId?.let { AudioEngine.setMicSend(it, c) }
        })
        if (v.micSend) pcNote(pcSilence(true, v.pcMic))
        channels.addView(switchRow(getString(R.string.switch_speaker_from_this_pc), v.speakerRecv, "sky") { c ->
            v.deviceId?.let { AudioEngine.setSpeakerRecv(it, c) }
        })
        if (v.speakerRecv) pcNote(pcSilence(false, v.pcSpeaker))

        // per-device volume + mute
        val volRow = LinearLayout(this); volRow.orientation = LinearLayout.HORIZONTAL; volRow.gravity = Gravity.CENTER_VERTICAL
        val vlp = LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT); vlp.topMargin = dp(4)
        volRow.layoutParams = vlp
        val volLabel = TextView(this); volLabel.text = getString(R.string.card_volume_label); volLabel.setTextColor(text2); volLabel.textSize = 13f
        volRow.addView(volLabel)
        val volText = TextView(this)
        val seek = SeekBar(this)
        seek.max = 100
        seek.progress = Protocol.percentForGain(v.speakerVolume)
        seek.isEnabled = v.online && v.speakerRecv
        val slp = LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT); slp.weight = 1f; slp.marginStart = dp(8)
        seek.layoutParams = slp
        seek.setOnSeekBarChangeListener(object : SeekBar.OnSeekBarChangeListener {
            override fun onProgressChanged(sb: SeekBar?, progress: Int, fromUser: Boolean) {
                if (!fromUser) return
                v.deviceId?.let { AudioEngine.setSpeakerVolume(it, Protocol.gainForPercent(progress)) }
                if (!v.muted) volText.text = "$progress%"
            }
            // The card is rebuilt when a value changes, which would take the slider out from under the finger.
            override fun onStartTrackingTouch(sb: SeekBar?) { draggingVolume = true }
            override fun onStopTrackingTouch(sb: SeekBar?) { draggingVolume = false; lastCardSignature = "" }
        })
        volRow.addView(seek)
        volText.text = if (v.muted) getString(R.string.muted_label) else "${Protocol.percentForGain(v.speakerVolume)}%"
        volText.setTextColor(if (v.muted) error else text2); volText.textSize = 12f; volText.typeface = android.graphics.Typeface.MONOSPACE
        volRow.addView(volText)
        val muteBtn = TextView(this)
        muteBtn.text = if (v.muted) "🔇" else "🔊"
        muteBtn.setPadding(dp(10), dp(6), dp(2), dp(6))
        muteBtn.isEnabled = v.online
        muteBtn.setOnClickListener {
            v.deviceId?.let { AudioEngine.setMuted(it, !v.muted) }
            lastCardSignature = ""
        }
        volRow.addView(muteBtn)
        channels.addView(volRow)
        // Master vs trim (§3.4): this slider is a per-PC relative trim;
        // overall loudness is the system media volume (hardware keys).
        val volNote = TextView(this); volNote.text = getString(R.string.card_volume_note); volNote.setTextColor(text3); volNote.textSize = 11f
        channels.addView(volNote)
        card.addView(channels)

        // footer action (§2.3)
        val footer = LinearLayout(this); footer.orientation = LinearLayout.HORIZONTAL; footer.gravity = Gravity.END or Gravity.CENTER_VERTICAL
        val flp = LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT); flp.topMargin = dp(8)
        footer.layoutParams = flp
        footer.alpha = dimAlpha
        when {
            v.connected -> {
                val b = Button(this)
                b.text = getString(R.string.action_stop); b.setTextColor(error); b.setBackgroundResource(R.drawable.btn_secondary)
                b.setOnClickListener { AudioEngine.disconnectDevice(v.ip); lastCardSignature = "" }
                footer.addView(b)
            }
            v.connecting -> {
                val b = Button(this)
                b.text = getString(R.string.action_cancel); b.setTextColor(text1); b.setBackgroundResource(R.drawable.btn_secondary)
                b.setOnClickListener { AudioEngine.disconnectDevice(v.ip); lastCardSignature = "" }
                footer.addView(b)
            }
            v.online -> {
                val b = Button(this)
                b.text = getString(R.string.action_connect); b.setTextColor(accent); b.setBackgroundResource(R.drawable.btn_secondary)
                b.setOnClickListener {
                    if (v.autoPaused) AudioEngine.retryAutoConnect(v.ip) else AudioEngine.connectDevice(v.ip)
                    lastCardSignature = ""
                }
                footer.addView(b)
            }
            else -> {
                val t = TextView(this)
                t.text = getString(R.string.last_connected_format, formatLastSeen(v.lastSeenMs))
                t.setTextColor(text3); t.textSize = 12f; t.typeface = android.graphics.Typeface.MONOSPACE
                footer.addView(t)
            }
        }
        card.addView(footer)

        if (v.autoPaused) {
            card.setOnClickListener { AudioEngine.retryAutoConnect(v.ip); lastCardSignature = "" }
        }
        wireDeviceLongPress(card, v)
        skin.paint(card)
        if (v.muted) { seek.progressTintList = Skin.flat(text3); seek.thumbTintList = Skin.flat(text3) }
        return card
    }

    private fun buildUnpairedRow(v: AudioEngine.DeviceView): View {
        val row = LinearLayout(this)
        row.orientation = LinearLayout.HORIZONTAL
        row.gravity = Gravity.CENTER_VERTICAL
        row.setBackgroundResource(R.drawable.bg_card_dashed)
        row.minimumHeight = dp(64)
        val lp = LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT)
        lp.topMargin = dp(10)
        row.layoutParams = lp
        val waiting = isPairingTarget(v) || v.connecting
        val icon = TextView(this)
        icon.text = "🖥"
        icon.setBackgroundResource(R.drawable.bg_chip)
        icon.setPadding(dp(8), dp(6), dp(8), dp(6))
        row.addView(icon)
        val col = LinearLayout(this); col.orientation = LinearLayout.VERTICAL
        val clp = LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT); clp.weight = 1f; clp.marginStart = dp(10)
        col.layoutParams = clp
        val nameTv = TextView(this); nameTv.text = v.name; nameTv.setTextColor(text1); nameTv.textSize = 14f; nameTv.typeface = android.graphics.Typeface.DEFAULT_BOLD
        col.addView(nameTv)
        val sub = TextView(this); sub.textSize = 12f
        sub.text = if (waiting) getString(if (v.asking) R.string.pair_waiting else awaitingHint) else getString(R.string.device_unpaired_sub, v.os.ifEmpty { getString(R.string.pc_default_name) }, v.ip)
        sub.setTextColor(if (waiting) warn else text2)
        col.addView(sub)
        row.addView(col)
        val pairBtn = Button(this)
        pairBtn.text = getString(if (waiting) R.string.action_cancel else R.string.action_pair)
        pairBtn.setTextColor(text1)
        pairBtn.setBackgroundResource(if (waiting) R.drawable.btn_secondary else R.drawable.btn_outline)
        if (!waiting) pairBtn.tag = "outline"
        pairBtn.setOnClickListener { if (waiting) cancelPairRequest(v) else requestPair(v.ip, v.deviceId) }
        row.addView(pairBtn)
        skin.paint(row)
        if (!waiting) row.setOnClickListener { requestPair(v.ip, v.deviceId) }
        return row
    }

    private fun showDeviceMenu(anchor: View, v: AudioEngine.DeviceView) {
        val menu = PopupMenu(this, anchor)
        menu.menu.add(0, 1, 0, getString(R.string.menu_rename))
        menu.menu.add(0, 2, 0, getString(R.string.menu_pairing_info))
        menu.menu.add(0, 3, 0, getString(R.string.menu_forget))
        menu.menu.add(0, 4, 0, getString(if (v.pinned) R.string.menu_unpin else R.string.menu_pin))
        menu.setOnMenuItemClickListener { item ->
            val id = v.deviceId ?: return@setOnMenuItemClickListener false
            when (item.itemId) {
                1 -> {
                    val et = EditText(this)
                    et.setText(v.name)
                    et.hint = getString(R.string.rename_hint)
                    AlertDialog.Builder(this)
                        .setTitle(getString(R.string.rename_title))
                        .setView(et)
                        .setPositiveButton(getString(R.string.action_save)) { _, _ -> AudioEngine.renameDevice(id, et.text.toString()); lastCardSignature = "" }
                        .setNegativeButton(getString(R.string.action_cancel), null)
                        .open()
                }
                2 -> {
                    AlertDialog.Builder(this)
                        .setTitle(getString(R.string.pairing_info_title))
                        .setMessage(AudioEngine.pairingInfo(id) ?: getString(R.string.pairing_info_none))
                        .setPositiveButton(getString(R.string.action_ok), null)
                        .open()
                }
                3 -> {
                    AlertDialog.Builder(this)
                        .setTitle(getString(R.string.forget_title))
                        .setMessage(getString(R.string.forget_msg))
                        .setPositiveButton(getString(R.string.action_forget)) { _, _ ->
                            AudioEngine.disconnectDevice(v.ip)
                            AudioEngine.forgetDevice(id)
                            manualExpandedIds.remove(id)
                            lastCardSignature = ""
                        }
                        .setNegativeButton(getString(R.string.action_cancel), null)
                        .open()
                }
                4 -> {
                    // Pin/unpin only reorders the compact group (A.2.5).
                    AudioEngine.setPinned(id, !v.pinned)
                    lastCardSignature = ""
                }
            }
            true
        }
        menu.show()
    }

    private fun formatLastSeen(ms: Long): String {
        if (ms <= 0) return getString(R.string.last_seen_never)
        val then = Calendar.getInstance().apply { timeInMillis = ms }
        val nowCal = Calendar.getInstance()
        val hm = SimpleDateFormat("HH:mm", Locale.getDefault()).format(Date(ms))
        val sameDay = then.get(Calendar.YEAR) == nowCal.get(Calendar.YEAR) && then.get(Calendar.DAY_OF_YEAR) == nowCal.get(Calendar.DAY_OF_YEAR)
        val yest = Calendar.getInstance().apply { add(Calendar.DAY_OF_YEAR, -1) }
        val isYest = then.get(Calendar.YEAR) == yest.get(Calendar.YEAR) && then.get(Calendar.DAY_OF_YEAR) == yest.get(Calendar.DAY_OF_YEAR)
        return when {
            sameDay -> getString(R.string.last_seen_today, hm)
            isYest -> getString(R.string.last_seen_yesterday, hm)
            else -> SimpleDateFormat("MM-dd HH:mm", Locale.getDefault()).format(Date(ms))
        }
    }

    // ---------------- pairing overlays ----------------

    private fun openScan() {
        showOverlay(InteractionPolicy.Overlay.SCAN)
        if (checkSelfPermission(Manifest.permission.CAMERA) == PackageManager.PERMISSION_GRANTED) {
            startScanner()
        } else {
            tvScanHint.text = getString(R.string.scan_need_camera_perm_long)
            tvScanHint.setTextColor(getColor(R.color.scan_text))
            requestPermissions(arrayOf(Manifest.permission.CAMERA), REQ_CAMERA)
        }
    }

    private fun startScanner() {
        qrScanner?.stop()
        tvScanHint.text = getString(R.string.scan_hint_aim)
        tvScanHint.setTextColor(getColor(R.color.scan_text))
        val texture = findViewById<android.view.TextureView>(R.id.textureScan)
        qrScanner = QrScanner(
            this, texture,
            onResult = { text -> onQrResult(text) },
            onError = { msg ->
                runOnUiThread {
                    tvScanHint.text = msg
                    tvScanHint.setTextColor(getColor(R.color.scan_error))
                }
            }
        )
        qrScanner?.start()
    }

    private fun closeScan() {
        stopScanner()
        if (overlayStack.current == InteractionPolicy.Overlay.SCAN) overlayStack.clear()
        overlayScan.animate().cancel()
        overlayScan.visibility = View.GONE
        overlayScan.alpha = 1f
        overlayScan.translationX = 0f
        overlayChanged()
    }

    private fun onQrResult(text: String) {
        val o = try { JSONObject(text) } catch (_: Exception) { null }
        val deviceId = o?.optString("deviceId") ?: ""
        val token = o?.optString("token") ?: ""
        val ip = o?.optString("ip") ?: ""
        if (o == null || o.optString("app") != "AirBridge" || deviceId.isEmpty() || token.isEmpty() || ip.isEmpty()) {
            tvScanHint.text = getString(R.string.scan_not_our_qr)
            tvScanHint.setTextColor(getColor(R.color.scan_error))
            qrScanner?.resume()
            return
        }
        closeScan()
        withReadyBridge {
            AudioEngine.pairWithToken(ip, deviceId, o.optString("name"), o.optString("os"), token, o)
            awaitPairing(deviceId, R.string.chip_connecting)
        }
    }

    private fun openCode() {
        closeScan()
        showOverlay(InteractionPolicy.Overlay.CODE)
        tvCodeError.visibility = View.GONE
        etPairCode.text = null
        btnCodeSubmit.isEnabled = false
        btnCodeSubmit.alpha = 0.5f
    }

    private fun submitCode() {
        val code = etPairCode.text.toString().trim()
        if (code.length != 6) return
        withReadyBridge {
            if (overlayStack.current != InteractionPolicy.Overlay.CODE || etPairCode.text.toString().trim() != code) return@withReadyBridge
            pairSubmittedAtMs = System.currentTimeMillis()
            AudioEngine.startCodePairing(code)
            showCodeState(R.string.code_searching, text2)
        }
    }

    private fun showCodeState(message: Int, color: Int) {
        tvCodeError.visibility = View.VISIBLE
        tvCodeError.setTextColor(color)
        tvCodeError.setText(message)
    }

    private fun pollPairingProgress(now: Long) {
        // A PC up to 3.2.0, see confirmVerifying.
        if (confirmVerifying && !confirmVerifyFailed) {
            val sess = confirmSession()
            when (InteractionPolicy.verifyOutcome(
                sessionExists = sess != null,
                connected = sess?.connected == true,
                reResolving = sess?.reResolving == true,
                elapsedMs = now - confirmVerifyStartMs)) {
                InteractionPolicy.VerifyOutcome.OK -> {
                    confirmVerifying = false
                    sess?.let { showPaired(it) }
                    Toast.makeText(this, R.string.pair_confirm_there_too, Toast.LENGTH_LONG).show()
                }
                InteractionPolicy.VerifyOutcome.FAILED -> {
                    confirmVerifyFailed = true
                    findViewById<TextView>(R.id.tvConfirmError).visibility = View.VISIBLE
                    val btnPair = findViewById<Button>(R.id.btnConfirmPair)
                    btnPair.isEnabled = true
                    btnPair.text = getString(R.string.action_retry)
                    if (Build.VERSION.SDK_INT >= 30) {
                        overlayConfirm.performHapticFeedback(HapticFeedbackConstants.REJECT)
                    }
                }
                InteractionPolicy.VerifyOutcome.PENDING -> Unit
            }
            return
        }
        // Read before the digits: the engine sets those first and then ends the search.
        val searching = AudioEngine.codeSearch != null
        val comparing = AudioEngine.comparingSession()
        if (comparing != null) {
            // Other digits belong to a new channel, where nothing is confirmed yet.
            if (!confirmShown || comparing.pendingVerifyCode != confirmCode) showConfirm(comparing)
            return
        }
        // Both have confirmed, or a scanned code has settled it.
        AudioEngine.sessions.values.firstOrNull { it.pairedMs != 0L }?.let { showPaired(it); return }
        if (confirmShown) {
            if (!confirmVerifying) { confirmShown = false; hideAllOverlays() } // refreshUi says why (Session.notice)
            return
        }
        val waitingFor = awaitingId
        if (waitingFor != null) {
            val sess = AudioEngine.sessionOf(waitingFor)
            if (sess?.connected == true) {
                if (AudioEngine.registry.containsKey(waitingFor)) showAlreadyPaired()
            } else if (sess?.wantConnect != true) awaitPairing(null, awaitingHint) // turned down, or nobody answered
        }
        if (pairSubmittedAtMs > 0) {
            if (!searching && AudioEngine.codeSearchFound) showAlreadyPaired()
            else if (!searching || now - pairSubmittedAtMs > 18000) {
                pairSubmittedAtMs = 0L
                AudioEngine.cancelCodePairing()
                showCodeState(R.string.code_invalid_error, error)
            }
        }
    }

    /** The PC answered, and it knew this phone already: there is no code to compare. */
    private fun showAlreadyPaired() {
        awaitPairing(null, awaitingHint)
        pairSubmittedAtMs = 0L
        hideAllOverlays()
        tvBannerAutoText.text = getString(R.string.already_paired_banner)
        bannerIps = emptyList()
        bannerAuto.visibility = View.VISIBLE
        bannerShownAtMs = System.currentTimeMillis()
    }

    /** A new pairing is done: back to the home page, where a banner says so and its card lights up. */
    private fun showPaired(s: AudioEngine.Session) {
        s.pairedMs = 0L
        confirmShown = false
        awaitPairing(null, awaitingHint)
        pairSubmittedAtMs = 0L
        hideAllOverlays()
        flashDeviceId = s.deviceId
        flashUntilMs = System.currentTimeMillis() + 1000
        val auto = AudioEngine.registry[s.deviceId ?: ""]?.autoConnect == true
        tvBannerAutoText.text = getString(R.string.paired_banner, s.name, getString(if (auto) R.string.auto_on_word else R.string.auto_off_word))
        bannerIps = emptyList()
        bannerAuto.visibility = View.VISIBLE
        bannerShownAtMs = System.currentTimeMillis()
        lastCardSignature = ""
        if (Build.VERSION.SDK_INT >= 30) {
            findViewById<View>(android.R.id.content)
                .performHapticFeedback(HapticFeedbackConstants.CONFIRM)
        }
    }

    private fun showConfirm(s: AudioEngine.Session) {
        confirmCode = s.pendingVerifyCode ?: return
        confirmId = s.deviceId
        awaitingId = null
        pairSubmittedAtMs = 0L
        confirmVerifying = false
        confirmVerifyFailed = false
        findViewById<TextView>(R.id.tvConfirmName).text = "🖥  ${s.name}"
        findViewById<TextView>(R.id.tvConfirmSub).text = "${s.os.ifEmpty { getString(R.string.pc_default_name) }} · ${s.ip}"
        findViewById<TextView>(R.id.tvConfirmVerify).text = confirmCode.chunked(3).joinToString(" ") // as on the PC
        paintConfirm(s.agreedHere)
        if (confirmShown) return // only the digits are new
        confirmShown = true
        findViewById<Switch>(R.id.swAutoConfirm).isChecked = true
        showOverlay(InteractionPolicy.Overlay.CONFIRM)
    }

    /** [agreed]: confirmed here, and now it is the PC's turn. */
    private fun paintConfirm(agreed: Boolean) {
        findViewById<TextView>(R.id.tvConfirmTitle).setText(if (agreed) R.string.confirm_title_pc else R.string.confirm_title)
        findViewById<TextView>(R.id.tvConfirmHint).setText(if (agreed) R.string.confirm_hint_pc else R.string.confirm_hint)
        findViewById<TextView>(R.id.tvConfirmError).visibility = View.GONE
        findViewById<TextView>(R.id.btnConfirmCancel).setText(if (agreed) R.string.action_cancel else R.string.action_different)
        findViewById<Switch>(R.id.swAutoConfirm).isEnabled = !agreed
        val btn = findViewById<Button>(R.id.btnConfirmPair)
        btn.setText(if (agreed) R.string.confirm_waiting else R.string.action_same)
        btn.isEnabled = !agreed
        btn.alpha = if (agreed) 0.5f else 1f
    }

    private fun wirePairingOverlays() {
        findViewById<TextView>(R.id.btnScanBack).setOnClickListener { closeTopOverlay() }
        findViewById<TextView>(R.id.btnScanToCode).setOnClickListener { openCode() }
        findViewById<TextView>(R.id.btnTorch).setOnClickListener { v ->
            val on = !(qrScanner?.torchOn ?: false)
            qrScanner?.setTorch(on)
            (v as TextView).setTextColor(getColor(if (on) R.color.scan_text else R.color.scan_text2))
            v.setTypeface(null, if (on) android.graphics.Typeface.BOLD else android.graphics.Typeface.NORMAL)
        }
        findViewById<TextView>(R.id.btnCodeBack).setOnClickListener { closeTopOverlay() }
        findViewById<TextView>(R.id.btnCodeToScan).setOnClickListener { openScan() }
        etPairCode.addTextChangedListener(object : TextWatcher {
            override fun afterTextChanged(s: Editable?) {
                val full = (s?.length ?: 0) == 6
                btnCodeSubmit.isEnabled = full
                btnCodeSubmit.alpha = if (full) 1.0f else 0.5f
                if (full) submitCode()
            }
            override fun beforeTextChanged(s: CharSequence?, a: Int, b: Int, c: Int) {}
            override fun onTextChanged(s: CharSequence?, a: Int, b: Int, c: Int) {}
        })
        btnCodeSubmit.setOnClickListener { submitCode() }
        findViewById<Button>(R.id.btnConfirmPair).setOnClickListener { clicked ->
            val btn = clicked as Button
            val sess = confirmSession()
            val errorBar = findViewById<TextView>(R.id.tvConfirmError)
            if (confirmVerifying) {
                if (!confirmVerifyFailed) return@setOnClickListener // already verifying
                // Retry after a failed verification: the registration
                // already landed — re-drive the connection and watch
                // the session prove itself again.
                sess?.let { AudioEngine.connectDevice(it.ip) }
                confirmVerifyFailed = false
                confirmVerifyStartMs = System.currentTimeMillis()
                errorBar.visibility = View.GONE
                btn.isEnabled = false
                btn.text = getString(R.string.confirm_verifying)
                return@setOnClickListener
            }
            val auto = findViewById<Switch>(R.id.swAutoConfirm).isChecked
            val olderPc = sess?.pendingPairToken != null
            if (sess == null || !AudioEngine.confirmPairing(sess, confirmCode, auto)) {
                // The digits are gone (the PC hung up): say so instead of closing as if it had worked.
                errorBar.visibility = View.VISIBLE
                if (Build.VERSION.SDK_INT >= 30) {
                    overlayConfirm.performHapticFeedback(HapticFeedbackConstants.REJECT)
                }
                return@setOnClickListener
            }
            if (!olderPc) { paintConfirm(true); return@setOnClickListener }
            confirmVerifying = true
            confirmVerifyStartMs = System.currentTimeMillis()
            confirmVerifyFailed = false
            errorBar.visibility = View.GONE
            btn.isEnabled = false
            btn.text = getString(R.string.confirm_verifying)
        }
        findViewById<TextView>(R.id.btnConfirmCancel).setOnClickListener {
            // Same path as Back on this overlay (plan A.1.3): cancels
            // the pairing unless registration already landed.
            closeTopOverlay()
        }
    }

    // ---------------- settings (v2.1) ----------------

    private fun openSettings() {
        showOverlay(InteractionPolicy.Overlay.SETTINGS)
        refreshSettingsStates()
    }

    private fun refreshSettingsStates() {
        val pm = getSystemService(Context.POWER_SERVICE) as android.os.PowerManager
        val whitelisted = pm.isIgnoringBatteryOptimizations(packageName)
        findViewById<TextView>(R.id.tvBatteryState).text =
            if (whitelisted) getString(R.string.battery_ok)
            else getString(R.string.battery_warn)
        findViewById<TextView>(R.id.tvEchoLayers).text = echoStatusText()
        // actual (confirmed) audio devices — not just the selection
        val e = AudioEngine
        val fb = e.routeFallbackNote
        findViewById<TextView>(R.id.tvOutputRouteState).text =
            getString(R.string.output_state_format, e.outputRouteText) +
                (if (fb != null) " · $fb" else "")
        findViewById<TextView>(R.id.tvInputDeviceState).text = getString(R.string.input_state_format, e.actualInputText())
    }

    /** Build the output/input device radio lists from the LIVE device set. */
    private fun buildDevicePickers() {
        val p = AppSettings.prefs(this)
        val outSel = p.getString(AppSettings.KEY_OUTPUT_DEVICE, "auto") ?: "auto"
        val rgOut = findViewById<android.widget.RadioGroup>(R.id.rgOutputRoute)
        rgOut.setOnCheckedChangeListener(null)
        rgOut.removeAllViews()
        addDeviceRadio(rgOut, "auto", getString(R.string.output_auto_label), outSel == "auto")
        for (d in AudioEngine.commDevices()) {
            val key = "type:${d.type}|${d.name}"
            addDeviceRadio(rgOut, key, d.name, outSel == key)
        }
        rgOut.setOnCheckedChangeListener { group, checkedId ->
            val key = group.findViewById<android.widget.RadioButton>(checkedId)?.tag as? String ?: return@setOnCheckedChangeListener
            p.edit().putString(AppSettings.KEY_OUTPUT_DEVICE, key).apply()
            AudioEngine.reloadSettings()
            lastDeviceSignature = "" // force a state refresh next tick
        }
        val inSel = p.getString(AppSettings.KEY_INPUT_DEVICE, "auto") ?: "auto"
        val rgIn = findViewById<android.widget.RadioGroup>(R.id.rgInputDevices)
        rgIn.setOnCheckedChangeListener(null)
        rgIn.removeAllViews()
        addDeviceRadio(rgIn, "auto", getString(R.string.input_auto_label), inSel == "auto")
        addDeviceRadio(rgIn, "builtin", getString(R.string.device_phone_mic), inSel == "builtin")
        for (d in AudioEngine.inputDevices()) {
            val key = "type:${d.type}|${d.name}"
            addDeviceRadio(rgIn, key, getString(R.string.input_device_mic_suffix, d.name), inSel == key)
        }
        rgIn.setOnCheckedChangeListener { group, checkedId ->
            val key = group.findViewById<android.widget.RadioButton>(checkedId)?.tag as? String ?: return@setOnCheckedChangeListener
            p.edit().putString(AppSettings.KEY_INPUT_DEVICE, key).apply()
            AudioEngine.reloadSettings()
            lastDeviceSignature = ""
        }
    }

    private fun addDeviceRadio(group: android.widget.RadioGroup, key: String, label: String, checked: Boolean) {
        val rb = android.widget.RadioButton(this)
        rb.text = label
        rb.tag = key
        rb.setTextColor(text1)
        rb.textSize = 13f
        rb.isChecked = checked
        skin.paint(rb)
        group.addView(rb)
    }

    private fun wireSettingsUi() {
        findViewById<TextView>(R.id.btnSettingsBack).setOnClickListener { closeTopOverlay() }
        wireAppearance()
        val p = AppSettings.prefs(this)
        // language radios (board item #2): "" = follow system / zh / en
        val rgLang = findViewById<android.widget.RadioGroup>(R.id.rgLanguage)
        when (AppSettings.language(this)) {
            "zh" -> findViewById<android.widget.RadioButton>(R.id.rbLanguageZh).isChecked = true
            "en" -> findViewById<android.widget.RadioButton>(R.id.rbLanguageEn).isChecked = true
            else -> findViewById<android.widget.RadioButton>(R.id.rbLanguageSystem).isChecked = true
        }
        rgLang.setOnCheckedChangeListener { _, checkedId ->
            val lang = when (checkedId) {
                R.id.rbLanguageZh -> "zh"
                R.id.rbLanguageEn -> "en"
                else -> ""
            }
            if (lang != AppSettings.language(this)) {
                AppLocale.apply(this, lang)
                // 33+: the framework recreates on the locale change.
                // Below 33 the attachBaseContext wrap needs a recreate.
                if (android.os.Build.VERSION.SDK_INT < 33) recreate()
            }
        }
        // reconnect mode radios
        val rg = findViewById<android.widget.RadioGroup>(R.id.rgReconnect)
        val ask = findViewById<android.widget.RadioButton>(R.id.rbReconnectAsk)
        val auto = findViewById<android.widget.RadioButton>(R.id.rbReconnectAuto)
        val never = findViewById<android.widget.RadioButton>(R.id.rbReconnectNever)
        when (p.getInt(AppSettings.KEY_RECONNECT_MODE, AudioEngine.RECONNECT_ASK)) {
            AudioEngine.RECONNECT_AUTO -> auto.isChecked = true
            AudioEngine.RECONNECT_NEVER -> never.isChecked = true
            else -> ask.isChecked = true
        }
        rg.setOnCheckedChangeListener { _, checkedId ->
            val mode = when (checkedId) {
                R.id.rbReconnectAuto -> AudioEngine.RECONNECT_AUTO
                R.id.rbReconnectNever -> AudioEngine.RECONNECT_NEVER
                else -> AudioEngine.RECONNECT_ASK
            }
            p.edit().putInt(AppSettings.KEY_RECONNECT_MODE, mode).apply()
            AudioEngine.reloadSettings()
        }
        // background service toggle
        val swBg = findViewById<Switch>(R.id.swBgService)
        swBg.isChecked = p.getBoolean(AppSettings.KEY_BG_SERVICE, true)
        swBg.setOnCheckedChangeListener { _, checked ->
            p.edit().putBoolean(AppSettings.KEY_BG_SERVICE, checked).apply()
            when {
                checked && !usingService && AudioEngine.running -> {
                    usingService = true
                    startBridgeService()
                    Toast.makeText(this, getString(R.string.bg_on_toast), Toast.LENGTH_SHORT).show()
                }
                !checked && usingService -> {
                    BridgeService.stopEngineOnDestroy = false
                    stopService(Intent(this, BridgeService::class.java))
                    usingService = false
                    Toast.makeText(this, getString(R.string.bg_off_toast), Toast.LENGTH_LONG).show()
                }
            }
        }
        // battery optimisation guide
        findViewById<Button>(R.id.btnBatteryGuide).setOnClickListener {
            try {
                startActivity(
                    Intent(
                        android.provider.Settings.ACTION_REQUEST_IGNORE_BATTERY_OPTIMIZATIONS,
                        android.net.Uri.parse("package:$packageName")
                    )
                )
            } catch (_: Exception) {
                try { startActivity(Intent(android.provider.Settings.ACTION_IGNORE_BATTERY_OPTIMIZATION_SETTINGS)) } catch (_: Exception) {}
            }
        }
        // echo toggle (settings copy; channel-card copy stays in sync via setEchoEnabled)
        val swEchoS = findViewById<Switch>(R.id.swEchoSettings)
        swEchoS.isChecked = p.getBoolean(AppSettings.KEY_ECHO, true)
        swEchoS.setOnCheckedChangeListener { _, checked -> setEchoEnabled(checked) }
        // notifications toggle
        val swNotif = findViewById<Switch>(R.id.swNotifications)
        swNotif.isChecked = p.getBoolean(AppSettings.KEY_NOTIFICATIONS, true)
        swNotif.setOnCheckedChangeListener { _, checked ->
            p.edit().putBoolean(AppSettings.KEY_NOTIFICATIONS, checked).apply()
            AudioEngine.reloadSettings()
        }
        // mic mode radios (语音通话/高清拾音/自动; session-boundary effect)
        val rgMode = findViewById<android.widget.RadioGroup>(R.id.rgMicMode)
        when (p.getInt(AppSettings.KEY_MIC_MODE, 0)) {
            1 -> findViewById<android.widget.RadioButton>(R.id.rbMicModeHd).isChecked = true
            2 -> findViewById<android.widget.RadioButton>(R.id.rbMicModeAuto).isChecked = true
            else -> findViewById<android.widget.RadioButton>(R.id.rbMicModeComm).isChecked = true
        }
        rgMode.setOnCheckedChangeListener { _, checkedId ->
            val mode = when (checkedId) {
                R.id.rbMicModeHd -> 1
                R.id.rbMicModeAuto -> 2
                else -> 0
            }
            p.edit().putInt(AppSettings.KEY_MIC_MODE, mode).apply()
            AudioEngine.reloadSettings()
            Toast.makeText(this, getString(R.string.mic_mode_effective_toast), Toast.LENGTH_SHORT).show()
        }
        // mic sensitivity radios (defect 3)
        val rgSens = findViewById<android.widget.RadioGroup>(R.id.rgMicSens)
        if (p.getInt(AppSettings.KEY_MIC_SENSITIVITY, 0) == 1) {
            findViewById<android.widget.RadioButton>(R.id.rbMicHigh).isChecked = true
        } else {
            findViewById<android.widget.RadioButton>(R.id.rbMicStd).isChecked = true
        }
        rgSens.setOnCheckedChangeListener { _, checkedId ->
            p.edit().putInt(AppSettings.KEY_MIC_SENSITIVITY, if (checkedId == R.id.rbMicHigh) 1 else 0).apply()
            AudioEngine.reloadSettings()
        }
        // noise-suppression radios (defect 3): default 轻柔
        val rgNs = findViewById<android.widget.RadioGroup>(R.id.rgNsMode)
        if (p.getInt(AppSettings.KEY_NS_MODE, 1) == 0) {
            findViewById<android.widget.RadioButton>(R.id.rbNsStd).isChecked = true
        } else {
            findViewById<android.widget.RadioButton>(R.id.rbNsSoft).isChecked = true
        }
        rgNs.setOnCheckedChangeListener { _, checkedId ->
            p.edit().putInt(AppSettings.KEY_NS_MODE, if (checkedId == R.id.rbNsStd) 0 else 1).apply()
            AudioEngine.reloadSettings()
        }
        // cross-subnet discovery extras (v2.2.3 FB-6): free-form subnet
        // list, parsed by the engine's SubnetSweep on every reload.
        val etSubnets = findViewById<EditText>(R.id.etExtraSubnets)
        etSubnets.setText(p.getString(AppSettings.KEY_EXTRA_SUBNETS, "") ?: "")
        findViewById<Button>(R.id.btnSaveSubnets).setOnClickListener {
            p.edit().putString(AppSettings.KEY_EXTRA_SUBNETS, etSubnets.text.toString().trim()).apply()
            AudioEngine.reloadSettings()
            Toast.makeText(this, getString(R.string.extra_subnets_saved_toast), Toast.LENGTH_SHORT).show()
        }
        // device pickers (headset inheritance)
        buildDevicePickers()
        // headset banner actions
        findViewById<TextView>(R.id.btnHeadsetSwitch).setOnClickListener { AudioEngine.acceptHeadsetOffer() }
        findViewById<TextView>(R.id.btnHeadsetDismiss).setOnClickListener { AudioEngine.dismissHeadsetOffer() }
    }

    // ---------------- settings: colours ----------------

    private fun wireAppearance() {
        val modes = mapOf(R.id.rbAppearanceSystem to "", R.id.rbAppearanceLight to "light", R.id.rbAppearanceDark to "dark")
        val group = findViewById<android.widget.RadioGroup>(R.id.rgAppearance)
        val now = AppSettings.appearance(this)
        group.check(modes.entries.firstOrNull { it.value == now }?.key ?: R.id.rbAppearanceSystem)
        group.setOnCheckedChangeListener { _, id ->
            AppSettings.prefs(this).edit().putString(AppSettings.KEY_APPEARANCE, modes[id] ?: "").apply()
            // From Android 12 the system restarts this screen itself when the colours change.
            if (Build.VERSION.SDK_INT >= 31) Skin.tellSystem(this) else recreate()
        }
        showAccents()
    }

    /** The phone's own colour, the presets, and any other: one row of dots. */
    private fun showAccents() {
        val row = findViewById<LinearLayout>(R.id.rowAccent)
        val note = findViewById<TextView>(R.id.tvAccentNote)
        val now = AppSettings.accent(this)
        row.removeAllViews()
        fun add(color: Int?, name: String, used: Boolean, letter: String = "", tapped: () -> Unit) {
            val dot = Swatch(this, color, letter)
            dot.isSelected = used
            dot.contentDescription = name
            dot.setOnClickListener { tapped() }
            row.addView(dot, LinearLayout.LayoutParams(0, dp(48), 1f))
            if (used) note.text = if (now == "system") getString(R.string.accent_phone_note) else name
        }
        add(Skin.colorOf(this, "system"), getString(R.string.accent_phone), now == "system", "A") { setAccent("system") }
        val names = resources.getStringArray(R.array.accent_names)
        Skin.PRESETS.forEachIndexed { i, c -> add(Skin.colorOf(this, c), names[i], now == c) { setAccent(c) } }
        val own = now != "system" && now !in Skin.PRESETS
        add(if (own) Skin.colorOf(this, now) else null, getString(R.string.accent_own), own) { pickAccent() }
    }

    private fun setAccent(value: String) {
        AppSettings.prefs(this).edit().putString(AppSettings.KEY_ACCENT, value).apply()
        skin = Skin(this)
        skin.paint(findViewById(android.R.id.content))
        showAccents()
        lastCardSignature = ""; lastDiscoverSignature = ""
        refreshUi()
    }

    /** Drag along all colours, or type the code of one, for instance the one used on the PC. */
    private fun pickAccent() {
        val sample = Button(this).apply { setBackgroundResource(R.drawable.btn_primary); tag = "fill"; setText(R.string.accent_sample); isClickable = false }
        val bar = HueBar(this)
        val code = EditText(this).apply {
            hint = "#RRGGBB"
            inputType = android.text.InputType.TYPE_CLASS_TEXT or android.text.InputType.TYPE_TEXT_FLAG_CAP_CHARACTERS or
                android.text.InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS
            filters = arrayOf(android.text.InputFilter.LengthFilter(7))
            typeface = android.graphics.Typeface.MONOSPACE
        }
        val hint = TextView(this).apply { setText(R.string.accent_own_hint); setTextColor(text2); textSize = 12f }
        val box = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL; setPadding(dp(24), dp(16), dp(24), 0) }
        for ((v, h) in listOf(sample to dp(48), bar to dp(56), code to ViewGroup.LayoutParams.WRAP_CONTENT, hint to ViewGroup.LayoutParams.WRAP_CONTENT))
            box.addView(v, LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, h))
        val dialog = AlertDialog.Builder(this).setTitle(R.string.accent_own).setView(box)
            .setPositiveButton(R.string.action_ok) { _, _ -> setAccent(Skin.codeOf(code.text.toString()) ?: AppSettings.accent(this)) }
            .setNegativeButton(R.string.action_cancel, null)
            .open()
        var dragging = false
        code.addTextChangedListener(object : TextWatcher {
            override fun afterTextChanged(s: Editable) {
                val value = Skin.codeOf(s.toString())
                dialog.getButton(AlertDialog.BUTTON_POSITIVE).isEnabled = value != null
                if (value == null) return
                Skin(this@MainActivity, value).paint(sample)
                if (!dragging) bar.color = Color.parseColor(value)
            }
            override fun beforeTextChanged(s: CharSequence?, a: Int, b: Int, c: Int) {}
            override fun onTextChanged(s: CharSequence?, a: Int, b: Int, c: Int) {}
        })
        bar.setOnSeekBarChangeListener(object : SeekBar.OnSeekBarChangeListener {
            override fun onProgressChanged(sb: SeekBar?, progress: Int, fromUser: Boolean) {
                if (fromUser) { dragging = true; code.setText(Skin.codeOf(bar.color)); dragging = false }
            }
            override fun onStartTrackingTouch(sb: SeekBar?) {}
            override fun onStopTrackingTouch(sb: SeekBar?) {}
        })
        code.setText(Skin.codeOf(Skin.colorOf(this, AppSettings.accent(this))))
    }

    // ---------------- nearby discovery sheet (v2.1, PRIMARY pairing entry) ----------------

    private fun openDiscover() {
        closeScan()
        showOverlay(InteractionPolicy.Overlay.DISCOVER)
        lastDiscoverSignature = ""
        withReadyBridge { }
    }

    private fun wireDiscoverUi() {
        findViewById<View>(R.id.btnConnectionLog).setOnClickListener {
            val report = AudioEngine.connectionReport()
            AlertDialog.Builder(this)
                .setTitle(R.string.connection_log)
                .setMessage(report)
                .setNegativeButton(android.R.string.cancel, null)
                .setPositiveButton(android.R.string.copy) { _, _ ->
                    val cm = getSystemService(Context.CLIPBOARD_SERVICE) as android.content.ClipboardManager
                    cm.setPrimaryClip(android.content.ClipData.newPlainText("LisTalkCam", report))
                    Toast.makeText(this, R.string.connection_log_copied, Toast.LENGTH_SHORT).show()
                }.open()
        }
        findViewById<TextView>(R.id.btnDiscoverBack).setOnClickListener { closeTopOverlay() }
        findViewById<TextView>(R.id.btnDiscoverScan).setOnClickListener { openScan() }
        findViewById<TextView>(R.id.btnDiscoverCode).setOnClickListener { openCode() }
        findViewById<TextView>(R.id.btnDiscoverManual).setOnClickListener { closeTopOverlay(); showManualIpDialog() }
    }

    private fun refreshDiscoverSheet(views: List<AudioEngine.DeviceView>) {
        val e = AudioEngine
        val nearby = e.nearbyDevices()
        tvDiscoverStatus.text = troubleText() ?: getString(if (nearby.isEmpty()) R.string.discover_searching else R.string.discover_found)
        tvDiscoverEmpty.visibility = if (nearby.isEmpty()) View.VISIBLE else View.GONE
        val sig = nearby.joinToString("|") { n ->
            "${n.key}/${n.deviceId}/${n.ip}/${n.sources}/${views.firstOrNull { v -> v.deviceId == n.deviceId || v.ip == n.ip }?.connected}"
        }
        if (sig == lastDiscoverSignature) return
        lastDiscoverSignature = sig
        discoverContainer.removeAllViews()
        for (n in nearby) {
            discoverContainer.addView(buildNearbyRow(n, views))
        }
    }

    private fun buildNearbyRow(n: AudioEngine.NearbyDevice, views: List<AudioEngine.DeviceView>): View {
        val view = views.firstOrNull { v -> (n.deviceId != null && v.deviceId == n.deviceId) || v.ip == n.ip }
        val paired = view?.paired == true || (n.deviceId != null && AudioEngine.registry.containsKey(n.deviceId))
        val connected = view?.connected == true
        val name = view?.name ?: n.name.ifEmpty { n.deviceId ?: getString(R.string.unknown_pc) }
        val row = LinearLayout(this)
        row.orientation = LinearLayout.HORIZONTAL
        row.gravity = Gravity.CENTER_VERTICAL
        row.setBackgroundResource(if (paired) R.drawable.bg_card_online else R.drawable.bg_card_dashed)
        val lp = LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT)
        lp.topMargin = dp(10)
        row.layoutParams = lp
        row.setPadding(dp(12), dp(10), dp(12), dp(10))
        val col = LinearLayout(this); col.orientation = LinearLayout.VERTICAL
        val clp = LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT); clp.weight = 1f
        col.layoutParams = clp
        val nameTv = TextView(this); nameTv.text = "🖥  $name"; nameTv.setTextColor(text1); nameTv.textSize = 15f; nameTv.typeface = android.graphics.Typeface.DEFAULT_BOLD
        col.addView(nameTv)
        val sub = TextView(this)
        sub.text = buildString {
            append(view?.os?.ifEmpty { null } ?: n.os.ifEmpty { getString(R.string.pc_default_name) })
            append(" · ").append(n.ip)
            if (paired) append(getString(R.string.nearby_paired_suffix))
        }
        sub.setTextColor(text2); sub.textSize = 12f
        col.addView(sub)
        row.addView(col)
        if (connected) { row.addView(badgeView(getString(R.string.badge_connected), skin.okText)); return row }
        val btn = Button(this)
        btn.setText(if (paired) R.string.action_connect else R.string.action_pair)
        btn.setBackgroundResource(R.drawable.btn_outline)
        btn.tag = "outline"
        btn.setOnClickListener {
            if (paired) { AudioEngine.connectDevice(n.ip); closeTopOverlay() } else requestPair(n.ip, n.deviceId)
        }
        row.addView(btn)
        skin.paint(row)
        return row
    }

    companion object {
        // Said once while the app runs, not again after the screen was rebuilt in other colours.
        private var updateChecked = false
        private val shownVersionWarnings = HashSet<String>()
        private var lastShownAutoEventAt = 0L

        private const val REQ_AUDIO = 42
        private const val REQ_CAMERA = 43
        private const val REQ_CAMERA_RELAY = 45
        private const val WANTED_UPDATE = "wanted_update"
    }
}
