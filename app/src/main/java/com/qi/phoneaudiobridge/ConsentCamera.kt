package com.qi.phoneaudiobridge

import android.annotation.SuppressLint
import android.content.Context
import android.graphics.ImageFormat
import android.graphics.Rect
import android.graphics.YuvImage
import android.hardware.camera2.CameraAccessException
import android.hardware.camera2.CameraCaptureSession
import android.hardware.camera2.CameraCharacteristics
import android.hardware.camera2.CameraDevice
import android.hardware.camera2.CameraManager
import android.media.Image
import android.media.ImageReader
import android.os.Handler
import android.os.HandlerThread
import android.util.Log
import android.util.Size
import android.view.OrientationEventListener
import org.json.JSONObject
import java.io.ByteArrayOutputStream
import java.util.UUID
import java.util.concurrent.atomic.AtomicBoolean
import kotlin.math.abs

/**
 * Camera capture for sharing with a PC. Every frame is a complete JPEG, so a
 * lost packet costs one picture and neither end needs a video codec.
 *
 * Frames are captured as YUV and compressed here. The camera's own JPEG
 * output is meant for stills: it runs at a few frames per second on many
 * phones, and phones of media performance class 12 or higher offer apps no
 * JPEG below 1080p at all. Pixels are sent as the sensor delivers them; the
 * config says how far to turn them, and is sent again when the phone is turned.
 */
class ConsentCamera(
    private val context: Context,
    private val front: Boolean,
    private val hd: Boolean,
    private val listener: Listener,
) {
    interface Listener {
        /** The body of VIDEO_CONFIG. Always comes before the first picture it describes. */
        fun onConfig(config: JSONObject)
        /** Whether another picture can leave now; if not, this one is not even compressed. */
        fun ready(): Boolean
        /** One JPEG and when it was taken, on the clock of [Protocol.nowUs]. */
        fun onFrame(jpeg: ByteArray, captureUs: Long)
        fun onError(reason: String)
    }

    private val stopped = AtomicBoolean()
    private val thread = HandlerThread("listalk-camera").apply { start() }
    private val handler = Handler(thread.looper)
    private var device: CameraDevice? = null
    private var session: CameraCaptureSession? = null
    private var reader: ImageReader? = null
    private var tilt: OrientationEventListener? = null

    /** Bytes one frame may take. The engine lowers it when the network is
     * struggling, because audio goes first. */
    @Volatile var frameBudget = FRAME_BUDGET

    private var full = Size(0, 0) // the largest picture sent
    private var fullStep = 1      // the camera delivers that one this many times larger
    private var size = Size(0, 0) // of the picture sent now
    private var step = 0          // and its step
    private var sensorTurn = 0
    private var lensIsFront = false
    @Volatile private var phoneTurn = 0
    private var sentTurn = -1
    private var quality = GOOD_QUALITY
    private var half = false // half the width and height
    private var nv21 = ByteArray(0)
    private var rowY = ByteArray(0)
    private var rowU = ByteArray(0)
    private var rowV = ByteArray(0)
    private val jpeg = ByteArrayOutputStream(FRAME_BUDGET * 2)

    fun start() {
        handler.post {
            if (stopped.get()) return@post
            try {
                open()
            } catch (e: CameraAccessException) {
                val busy = e.reason == CameraAccessException.CAMERA_IN_USE ||
                    e.reason == CameraAccessException.MAX_CAMERAS_IN_USE
                fail(if (busy) IN_USE else ERROR, e.message)
            } catch (e: Exception) {
                fail(ERROR, e.message)
            }
        }
    }

    @SuppressLint("MissingPermission") // approveCamera checked it
    private fun open() {
        val mgr = context.getSystemService(Context.CAMERA_SERVICE) as CameraManager
        val wanted = if (front) CameraCharacteristics.LENS_FACING_FRONT else CameraCharacteristics.LENS_FACING_BACK
        val cameras = mgr.cameraIdList.map { it to mgr.getCameraCharacteristics(it) }
        val (id, info) = cameras.firstOrNull { it.second.get(CameraCharacteristics.LENS_FACING) == wanted }
            ?: cameras.firstOrNull() ?: return fail(NONE, "no camera")
        val offered = info.get(CameraCharacteristics.SCALER_STREAM_CONFIGURATION_MAP)
            ?.getOutputSizes(ImageFormat.YUV_420_888) ?: emptyArray()
        val capture = pickSize(offered, hd) ?: return fail(ERROR, "no usable size in ${offered.joinToString()}")
        fullStep = stepFor(capture)
        full = sentSize(capture)
        lensIsFront = info.get(CameraCharacteristics.LENS_FACING) == CameraCharacteristics.LENS_FACING_FRONT
        sensorTurn = info.get(CameraCharacteristics.SENSOR_ORIENTATION) ?: 0
        followTilt()
        val r = ImageReader.newInstance(capture.width, capture.height, ImageFormat.YUV_420_888, 3)
        reader = r
        r.setOnImageAvailableListener({ onFrame(it) }, handler)
        mgr.openCamera(id, object : CameraDevice.StateCallback() {
            override fun onOpened(cam: CameraDevice) {
                if (stopped.get()) { cam.close(); return }
                device = cam
                try {
                    @Suppress("DEPRECATION")
                    cam.createCaptureSession(listOf(r.surface), object : CameraCaptureSession.StateCallback() {
                        override fun onConfigured(cs: CameraCaptureSession) {
                            if (stopped.get()) { cs.close(); return }
                            session = cs
                            try {
                                val req = cam.createCaptureRequest(CameraDevice.TEMPLATE_PREVIEW)
                                req.addTarget(r.surface)
                                cs.setRepeatingRequest(req.build(), null, handler)
                            } catch (e: Exception) { fail(ERROR, e.message) }
                        }
                        override fun onConfigureFailed(cs: CameraCaptureSession) { cs.close(); fail(ERROR, "session rejected") }
                    }, handler)
                } catch (e: Exception) { fail(ERROR, e.message) }
            }
            // Another app with a higher claim took the camera.
            override fun onDisconnected(cam: CameraDevice) { cam.close(); fail(IN_USE, "disconnected") }
            override fun onError(cam: CameraDevice, err: Int) {
                cam.close()
                fail(if (err == ERROR_CAMERA_IN_USE || err == ERROR_MAX_CAMERAS_IN_USE) IN_USE else ERROR, "device error $err")
            }
        }, handler)
    }

    /** Which way up the phone is held, from gravity rather than the screen:
     * a phone on a stand should send an upright picture even with
     * auto-rotate switched off. Lying flat keeps the last answer. */
    private fun followTilt() {
        @Suppress("DEPRECATION")
        val screen = (context.getSystemService(Context.WINDOW_SERVICE) as android.view.WindowManager).defaultDisplay.rotation
        phoneTurn = (360 - screen * 90) % 360
        tilt = object : OrientationEventListener(context) {
            override fun onOrientationChanged(degrees: Int) {
                if (degrees == ORIENTATION_UNKNOWN) return
                // 60 rather than 45: held near the diagonal it must not flip back and forth.
                val off = abs(degrees - phoneTurn).let { minOf(it, 360 - it) }
                if (off > 60) phoneTurn = (degrees + 45) / 90 * 90 % 360
            }
        }.also { if (it.canDetectOrientation()) it.enable() }
    }

    private fun onFrame(source: ImageReader) {
        val image = try { source.acquireLatestImage() } catch (_: Exception) { null } ?: return
        image.use {
            if (stopped.get() || !listener.ready()) return
            fit()
            announce()
            pack(it)
            jpeg.reset()
            YuvImage(nv21, ImageFormat.NV21, size.width, size.height, null)
                .compressToJpeg(Rect(0, 0, size.width, size.height), quality, jpeg)
            val bytes = jpeg.size()
            adapt(bytes)
            // The PC refuses anything larger; the next frame is already smaller.
            if (bytes > MAX_FRAME) return
            listener.onFrame(jpeg.toByteArray(), Protocol.nowUs())
        }
    }

    /** Keeps the pictures within [frameBudget] by their quality. Where that would leave only blocks, a
     * smaller picture shows more. Only the large one is ever halved: 360 lines are little enough. */
    private fun adapt(bytes: Int) {
        if (bytes > frameBudget) {
            if (half || quality > POOR_QUALITY || full.height < 480) quality = maxOf(MIN_QUALITY, quality - 6)
            else { half = true; quality = GOOD_QUALITY }
        } else if (bytes < frameBudget * 3 / 4) {
            if (quality < MAX_QUALITY) quality = minOf(MAX_QUALITY, quality + 2)
            else if (half && bytes * 3 < frameBudget) { half = false; quality = GOOD_QUALITY } // it fits again, with room to spare
        }
    }

    /** Takes up a change of [half]. */
    private fun fit() {
        val by = if (half) 2 else 1
        if (step == fullStep * by) return
        step = fullStep * by
        size = Size(full.width / by / 2 * 2, full.height / by / 2 * 2)
        nv21 = ByteArray(size.width * size.height * 3 / 2)
        sentTurn = -1 // the PC has to hear about it like about a turn
    }

    private fun announce() {
        val turn = (sensorTurn + (if (lensIsFront) -phoneTurn else phoneTurn) + 360) % 360
        if (turn == sentTurn) return
        sentTurn = turn
        listener.onConfig(JSONObject().put("codec", "mjpeg")
            .put("width", size.width).put("height", size.height).put("fps", 30)
            .put("rotation", turn)
            // Camera2 frames are never mirrored, and what the other side of a
            // call sees must not be either: writing has to stay readable.
            .put("mirrored", false).put("lensFacing", if (lensIsFront) "front" else "back")
            .put("streamId", UUID.randomUUID().toString()))
    }

    /** YUV_420_888 rows may be padded and its chroma planar or interleaved; NV21 is
     * neither. Takes every [step]-th pixel when the camera has no size that fits. */
    private fun pack(image: Image) {
        val w = size.width; val h = size.height
        val y = image.planes[0]
        val spanY = (w - 1) * step + 1
        if (rowY.size < spanY) rowY = ByteArray(spanY)
        for (row in 0 until h) {
            y.buffer.position(row * step * y.rowStride)
            if (step == 1) { y.buffer.get(nv21, row * w, w); continue }
            y.buffer.get(rowY, 0, spanY)
            for (x in 0 until w) nv21[row * w + x] = rowY[x * step]
        }
        val u = image.planes[1]; val v = image.planes[2]
        val next = u.pixelStride * step
        val span = (w / 2 - 1) * next + 1
        if (rowU.size < span) { rowU = ByteArray(span); rowV = ByteArray(span) }
        var out = w * h
        for (row in 0 until h / 2) {
            u.buffer.position(row * step * u.rowStride); u.buffer.get(rowU, 0, span)
            v.buffer.position(row * step * v.rowStride); v.buffer.get(rowV, 0, span)
            var i = 0
            while (i < span) {
                nv21[out++] = rowV[i]
                nv21[out++] = rowU[i]
                i += next
            }
        }
    }

    private fun fail(code: String, detail: String?) {
        if (stopped.get()) return
        Log.w("ConsentCamera", "$code: $detail")
        stop()
        // An unexpected failure names its cause, so a screenshot from the PC is enough to find it.
        listener.onError(if (code == ERROR && detail != null) "$code: $detail" else code)
    }

    /** [then] runs once the camera is released, so another one can be opened. */
    fun stop(then: (() -> Unit)? = null) {
        if (!stopped.compareAndSet(false, true)) return
        handler.post {
            tilt?.disable(); tilt = null
            try { session?.close() } catch (_: Exception) {}; session = null
            try { device?.close() } catch (_: Exception) {}; device = null
            try { reader?.close() } catch (_: Exception) {}; reader = null
            then?.invoke()
            thread.quitSafely()
        }
    }

    companion object {
        /** Failure codes: shown on the phone and sent to the PC, each in its own language. */
        const val NONE = "no_camera"
        const val IN_USE = "camera_in_use"
        const val ERROR = "camera_error"

        const val FRAME_BUDGET = 90_000
        private const val MAX_FRAME = 250_000
        private const val MIN_QUALITY = 35
        private const val POOR_QUALITY = 45
        private const val GOOD_QUALITY = 70
        private const val MAX_QUALITY = 85

        // What the PC accepts.
        private const val MAX_WIDTH = 1280
        private const val MAX_HEIGHT = 960

        fun stepFor(s: Size): Int =
            maxOf((s.width + MAX_WIDTH - 1) / MAX_WIDTH, (s.height + MAX_HEIGHT - 1) / MAX_HEIGHT)

        /** Even sides, as 4:2:0 chroma needs. */
        fun sentSize(s: Size): Size = stepFor(s).let { Size(s.width / it / 2 * 2, s.height / it / 2 * 2) }

        /** 16:9 fills a meeting window. A size that has to be thinned out is the last choice. */
        fun pickSize(sizes: Array<Size>, hd: Boolean): Size? {
            val height = if (hd) 720 else 360
            return sizes.filter { it.width >= 160 && it.height >= 120 }.minByOrNull {
                abs(sentSize(it).height - height) + (if (it.width * 9 == it.height * 16) 0 else 150) + (stepFor(it) - 1) * 1000
            }
        }
    }
}
