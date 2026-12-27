package com.qi.phoneaudiobridge

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.os.Build
import android.os.IBinder

/**
 * Foreground service keeping the audio bridge alive with the screen off.
 * v2.1: the persistent notification carries 暂停/断开 action buttons (and
 * 继续 while paused), and this service also receives the 连接/忽略 actions
 * from the re-entry prompt notification posted by the engine.
 */
class BridgeService : Service() {

    override fun onBind(intent: Intent?): IBinder? = null

    /** Per-app language (board item #2): notification strings resolve
     * through this service's context — wrap it like the activity's. */
    override fun attachBaseContext(newBase: Context) {
        super.attachBaseContext(AppLocale.wrap(newBase))
    }

    override fun onCreate() {
        super.onCreate()
        isRunning = true
        AudioEngine.attachContext(applicationContext)
    }

    /** Resolve in the language selected right now: this service's own base
     * context keeps the language it was created with. */
    private fun text(id: Int): String = AppLocale.text(this, id)

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        when (intent?.action) {
            ACTION_PAUSE -> {
                AudioEngine.pauseAll()
                showForeground()
                return START_STICKY
            }
            ACTION_RESUME -> {
                AudioEngine.resumeAll()
                showForeground()
                return START_STICKY
            }
            ACTION_DISCONNECT -> {
                AudioEngine.stop(byUser = true)
                stopForeground(STOP_FOREGROUND_REMOVE)
                stopSelf()
                return START_NOT_STICKY
            }
            ACTION_RETURN_CONNECT -> {
                AudioEngine.acceptReturnAsk()
                cancelAskNotification()
                return START_STICKY
            }
            ACTION_RETURN_IGNORE -> {
                AudioEngine.dismissReturnAsk()
                cancelAskNotification()
                return START_STICKY
            }
            ACTION_CAMERA_OFF -> {
                AudioEngine.endCameraShare() // which asks for ACTION_REFRESH_FG
                return START_STICKY
            }
            ACTION_REFRESH_FG -> {
                // camera relay started/stopped (wave 4): re-post the
                // foreground notification with the FGS type set that
                // matches current engine state (Android 14 camera type).
                showForeground()
                return START_STICKY
            }
        }
        showForeground()
        AudioEngine.start(applicationContext)
        return START_STICKY
    }

    private fun cancelAskNotification() {
        try { getSystemService(NotificationManager::class.java)?.cancel(3) } catch (_: Exception) {}
    }

    private fun actionIntent(action: String, requestCode: Int): PendingIntent {
        val i = Intent(this, BridgeService::class.java).setAction(action)
        return PendingIntent.getService(
            this, requestCode, i,
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        )
    }

    private fun buildNotification(): Notification {
        val openIntent = PendingIntent.getActivity(
            this, 0, Intent(this, MainActivity::class.java),
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        )
        val paused = AudioEngine.userPaused
        // Per-direction pause state (board item #3): a call-paused
        // uplink or a focus-paused downlink is named in the text
        // instead of the notification silently claiming all is well.
        // The engine asks for a re-post (ACTION_REFRESH_FG) whenever
        // either state flips.
        val camera = AudioEngine.cameraRelayActive
        val b = Notification.Builder(this, CHANNEL_ID)
            .setContentTitle(if (paused) text(R.string.notif_title_paused) else text(R.string.notif_title_running))
            .setContentText(
                when {
                    paused -> text(R.string.notif_text_paused)
                    camera -> AppLocale.text(this, R.string.notif_text_camera, AudioEngine.cameraPcName)
                    AudioEngine.uplinkCallPaused -> text(R.string.notif_text_call_paused)
                    AudioEngine.downlinkFocusPaused -> text(R.string.notif_text_focus_paused)
                    else -> text(R.string.notif_text_running)
                }
            )
            .setSmallIcon(android.R.drawable.stat_sys_speakerphone)
            .setContentIntent(openIntent)
            .setOngoing(true)
        if (camera) b.addAction(Notification.Action.Builder(null, text(R.string.notif_action_camera_off), actionIntent(ACTION_CAMERA_OFF, 14)).build())
        if (paused) {
            b.addAction(Notification.Action.Builder(null, text(R.string.notif_action_resume), actionIntent(ACTION_RESUME, 12)).build())
        } else {
            b.addAction(Notification.Action.Builder(null, text(R.string.notif_action_pause), actionIntent(ACTION_PAUSE, 11)).build())
        }
        b.addAction(Notification.Action.Builder(null, text(R.string.notif_action_disconnect), actionIntent(ACTION_DISCONNECT, 13)).build())
        return b.build()
    }

    private fun showForeground() {
        // Same id means rename only, so the channel name follows a language switch too.
        getSystemService(NotificationManager::class.java)?.createNotificationChannel(
            NotificationChannel(CHANNEL_ID, text(R.string.notif_channel_name), NotificationManager.IMPORTANCE_LOW)
        )
        val notification = buildNotification()
        if (Build.VERSION.SDK_INT >= 29) {
            var types = ServiceInfo.FOREGROUND_SERVICE_TYPE_MICROPHONE
            // From Android 11 (API 30) on, the camera goes on out of sight
            // only while the service carries the camera type. Only added
            // when the CAMERA permission is actually granted — declaring
            // a type without its permission throws.
            if (Build.VERSION.SDK_INT >= 30 && AudioEngine.cameraRelayActive &&
                checkSelfPermission(android.Manifest.permission.CAMERA) ==
                android.content.pm.PackageManager.PERMISSION_GRANTED) {
                types = types or ServiceInfo.FOREGROUND_SERVICE_TYPE_CAMERA
            }
            startForeground(NOTIF_ID, notification, types)
        } else {
            startForeground(NOTIF_ID, notification)
        }
    }

    override fun onDestroy() {
        isRunning = false
        // When the user switches 后台运行 off in Settings, the Activity sets
        // stopEngineOnDestroy=false first so the engine survives the switch
        // to Activity-bound mode instead of being killed with the service.
        if (stopEngineOnDestroy) AudioEngine.stop()
        stopEngineOnDestroy = true
        super.onDestroy()
    }

    companion object {
        @Volatile var stopEngineOnDestroy = true
        /** True while the service instance exists (onCreate..onDestroy);
         * the engine uses it to ask for a foreground-type refresh only
         * when there is a service to refresh. */
        @Volatile var isRunning = false
        private const val CHANNEL_ID = "phone_audio_bridge"
        private const val NOTIF_ID = 1
        const val ACTION_PAUSE = AppInfo.ID + ".action.PAUSE"
        const val ACTION_RESUME = AppInfo.ID + ".action.RESUME"
        const val ACTION_DISCONNECT = AppInfo.ID + ".action.DISCONNECT"
        const val ACTION_RETURN_CONNECT = AppInfo.ID + ".action.RETURN_CONNECT"
        const val ACTION_RETURN_IGNORE = AppInfo.ID + ".action.RETURN_IGNORE"
        const val ACTION_REFRESH_FG = AppInfo.ID + ".action.REFRESH_FG"
        const val ACTION_CAMERA_OFF = AppInfo.ID + ".action.CAMERA_OFF"
    }
}
