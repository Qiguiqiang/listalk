package com.qi.phoneaudiobridge

import android.annotation.SuppressLint
import android.content.Context
import android.graphics.ImageFormat
import android.hardware.camera2.*
import android.media.ImageReader
import android.os.Handler
import android.os.HandlerThread
import android.os.SystemClock
import org.json.JSONObject
import java.util.concurrent.atomic.AtomicBoolean
import kotlin.math.abs

/** Camera2 JPEG surfaces give both platforms an OS/library decoder, without a separate
 * ffmpeg installation. Preview quality is negotiated independently of the audio stream. */
class ConsentCamera(private val context: Context, private val listener: CameraRelay.Listener) {
    private val stopped = AtomicBoolean()
    private val thread = HandlerThread("listalk-camera").apply { start() }
    private val handler = Handler(thread.looper)
    private var device: CameraDevice? = null
    private var session: CameraCaptureSession? = null
    private var reader: ImageReader? = null
    private var lastImageMs = 0L

    @SuppressLint("MissingPermission")
    fun start() {
        handler.post {
            if (stopped.get()) return@post
            try {
                val mgr = context.getSystemService(Context.CAMERA_SERVICE) as CameraManager
                val candidates = mgr.cameraIdList.map { it to mgr.getCameraCharacteristics(it) }
                    .sortedBy { if (it.second.get(CameraCharacteristics.LENS_FACING) == CameraCharacteristics.LENS_FACING_BACK) 0 else 1 }
                val candidate = candidates.firstNotNullOfOrNull { (id, ch) ->
                    val size = ch.get(CameraCharacteristics.SCALER_STREAM_CONFIGURATION_MAP)
                        ?.getOutputSizes(ImageFormat.JPEG)?.filter { it.width in 160..1280 && it.height in 120..960 }
                        ?.minByOrNull { abs(it.width-640) + abs(it.height-480) }
                    size?.let { Triple(id, ch, it) }
                } ?: error("No compatible JPEG camera output")
                val (id, ch, size) = candidate
                val front = ch.get(CameraCharacteristics.LENS_FACING) == CameraCharacteristics.LENS_FACING_FRONT
                val r = ImageReader.newInstance(size.width, size.height, ImageFormat.JPEG, 2)
                reader = r
                @Suppress("DEPRECATION")
                val displayQuarterTurns=(context.getSystemService(Context.WINDOW_SERVICE) as android.view.WindowManager).defaultDisplay.rotation
                val sensor=ch.get(CameraCharacteristics.SENSOR_ORIENTATION) ?: 0
                val degrees=(sensor+(if(front) 1 else -1)*displayQuarterTurns*90+360)%360
                val config = JSONObject().put("codec","mjpeg").put("width",size.width).put("height",size.height)
                    .put("fps",12).put("rotation",degrees)
                    .put("mirrored",front).put("lensFacing", if(front) "front" else "back")
                    .put("streamId",java.util.UUID.randomUUID().toString())
                var configured = false
                r.setOnImageAvailableListener({ input ->
                    val image = try { input.acquireLatestImage() } catch (_: Exception) { null }
                    if (image != null) image.use {
                        val now = SystemClock.elapsedRealtime()
                        if (!stopped.get() && now - lastImageMs >= 80) {
                            val b = image.planes[0].buffer
                            if (b.remaining() in 1..250_000) {
                                if (!configured) { configured=true; listener.onConfig(config, byteArrayOf()) }
                                lastImageMs=now
                                val jpeg=ByteArray(b.remaining()); b.get(jpeg)
                                listener.onEncodedFrame(jpeg,true,System.nanoTime()/1000)
                            }
                        }
                    }
                },handler)
                mgr.openCamera(id,object:CameraDevice.StateCallback(){
                    override fun onOpened(cam: CameraDevice) {
                        if (stopped.get()) { cam.close(); return }
                        device=cam
                        try {
                            @Suppress("DEPRECATION")
                            cam.createCaptureSession(listOf(r.surface),object:CameraCaptureSession.StateCallback(){
                                override fun onConfigured(cs:CameraCaptureSession) {
                                    if(stopped.get()){cs.close(); return}
                                    session=cs
                                    try {
                                        val req=cam.createCaptureRequest(CameraDevice.TEMPLATE_PREVIEW)
                                        req.addTarget(r.surface); req.set(CaptureRequest.JPEG_QUALITY,65.toByte())
                                        cs.setRepeatingRequest(req.build(),null,handler)
                                    } catch(e:Exception){fail("capture: ${e.message}")}
                                }
                                override fun onConfigureFailed(cs:CameraCaptureSession){ cs.close(); fail("camera output unavailable") }
                            },handler)
                        } catch(e:Exception){ fail("session: ${e.message}") }
                    }
                    override fun onDisconnected(cam:CameraDevice){ cam.close(); fail("camera disconnected") }
                    override fun onError(cam:CameraDevice, err:Int){ cam.close(); fail("camera error $err") }
                },handler)
            } catch(e:Exception){ fail("camera: ${e.message}") }
        }
    }
    private fun fail(reason:String){ if(!stopped.get()){ stop(); listener.onError(reason) } }
    fun stop(){
        if (!stopped.compareAndSet(false,true)) return
        handler.post {
            try{session?.close()}catch(_:Exception){}; session=null
            try{device?.close()}catch(_:Exception){}; device=null
            try{reader?.close()}catch(_:Exception){}; reader=null
            thread.quitSafely()
        }
    }
}
