package com.qi.phoneaudiobridge

import android.app.UiModeManager
import android.content.Context
import android.content.res.ColorStateList
import android.content.res.Configuration
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.LinearGradient
import android.graphics.Paint
import android.graphics.Shader
import android.os.Build
import android.view.ContextThemeWrapper
import android.view.View
import android.view.ViewGroup
import android.widget.ImageView
import android.widget.RadioButton
import android.widget.SeekBar
import android.widget.Switch
import android.widget.TextView
import kotlin.math.abs
import kotlin.math.max
import kotlin.math.min

/**
 * The colours that follow the theme colour: our green, the phone's own, or any other. Skin.cs
 * does the same on the PC; keep the two in step. All other colours are resources, light in values
 * and dark in values-night.
 */
class Skin(private val context: Context, setting: String = AppSettings.accent(context)) {
    /** Areas: buttons, switches, meters. */
    val accent: Int
    /** Letters, which need more contrast. */
    val accentText: Int
    val onAccent: Int
    val accentDim: Int
    /** The speaker: blue, unless that is what the theme colour is. */
    val sky: Int
    val skyText: Int
    /** "This works", whatever the theme colour: a red dot would say the opposite. */
    val ok: Int
    val okText: Int

    private val surface = context.getColor(R.color.surface)
    private val text2 = context.getColor(R.color.text2)
    private val trackOff = context.getColor(R.color.track_off)
    private val knobOff = context.getColor(R.color.knob_off)

    init {
        val chosen = colorOf(context, setting)
        accent = fit(chosen, 3.0)
        accentText = fit(chosen, 4.8)
        onAccent = if (contrast(Color.WHITE, accent) > 3.1) Color.WHITE else mix(accent, Color.BLACK, .88)
        accentDim = dim(accent)
        val second = if (hueGap(accent, SKY) < 35) VIOLET else SKY
        sky = fit(second, 3.0)
        skyText = fit(second, 4.8)
        ok = fit(GREEN, 3.0)
        okText = fit(GREEN, 4.8)
    }

    /** The background of a badge or banner in this colour. */
    fun dim(color: Int): Int = mix(surface, color, if (isDark(context)) .17 else .12)

    /** Colours a layout. What a view uses the theme colour for stands in its android:tag. */
    fun paint(v: View) {
        when {
            v is Switch -> paint(v, if (v.tag == "sky") sky else accent)
            v is RadioButton -> v.buttonTintList = checked(accent, text2)
            v is SeekBar -> flat(sky).let { v.progressTintList = it; v.thumbTintList = it }
            v.tag == "dim" -> v.backgroundTintList = flat(accentDim)
            v.tag == "accent" -> (v as TextView).setTextColor(accentText)
            v.tag == "outline" -> { v.backgroundTintList = flat(accent); (v as TextView).setTextColor(accentText) }
            v.tag == "fill" -> { v.backgroundTintList = flat(accent); (v as TextView).setTextColor(onAccent) }
            v.tag == "icon" -> { v.backgroundTintList = flat(accentDim); (v as ImageView).imageTintList = flat(accentText) }
            v.tag == "icon-sky" -> { v.backgroundTintList = flat(dim(sky)); (v as ImageView).imageTintList = flat(skyText) }
        }
        if (v is ViewGroup) for (i in 0 until v.childCount) paint(v.getChildAt(i))
    }

    fun paint(sw: Switch, on: Int) {
        sw.trackTintList = checked(on, trackOff)
        sw.thumbTintList = checked(Color.WHITE, knobOff)
    }

    private fun checked(on: Int, off: Int) = ColorStateList(
        arrayOf(intArrayOf(-android.R.attr.state_enabled), intArrayOf(android.R.attr.state_checked), intArrayOf()),
        intArrayOf(mix(off, surface, .5), on, off))

    /** Any colour can be picked, so it is moved towards white or black until it stands out enough here. */
    private fun fit(color: Int, ratio: Double): Int {
        val to = if (Color.luminance(surface) < .18) Color.WHITE else Color.BLACK
        for (i in 0 until 25) mix(color, to, i * .04).let { if (contrast(it, surface) >= ratio) return it }
        return to
    }

    companion object {
        val GREEN = Color.parseColor("#2CE8A5")
        private val SKY = Color.parseColor("#45C7F2")
        private val VIOLET = Color.parseColor("#A98BFF")
        /** Offered next to "follow phone" and a colour of one's own; the same as on the PC. */
        val PRESETS = listOf("", "#29C5F6", "#4C8DFF", "#9B7BFF", "#FF6FAE", "#FF9A3D")

        fun flat(color: Int): ColorStateList = ColorStateList.valueOf(color)

        fun isDark(context: Context): Boolean =
            context.resources.configuration.uiMode and Configuration.UI_MODE_NIGHT_MASK == Configuration.UI_MODE_NIGHT_YES

        /** What the setting stands for: "" is our green, "system" the phone's own colour. */
        fun colorOf(context: Context, setting: String): Int = when (setting) {
            "" -> GREEN
            "system" -> phoneAccent(context)
            else -> try { Color.parseColor(setting) } catch (_: IllegalArgumentException) { GREEN }
        }

        /** "#RRGGBB" as it is stored, or null when that is not what was typed. */
        fun codeOf(typed: String): String? =
            ("#" + typed.trim().trimStart('#').uppercase()).takeIf { it.matches(Regex("#[0-9A-F]{6}")) }
        fun codeOf(color: Int): String = String.format("#%06X", color and 0xFFFFFF)

        /** Since Android 12 it is made from the wallpaper; before that each brand has its own. */
        private fun phoneAccent(context: Context): Int {
            val dark = isDark(context)
            if (Build.VERSION.SDK_INT >= 31)
                return context.getColor(if (dark) android.R.color.system_accent1_200 else android.R.color.system_accent1_600)
            val a = ContextThemeWrapper(context, if (dark) android.R.style.Theme_DeviceDefault else android.R.style.Theme_DeviceDefault_Light)
                .obtainStyledAttributes(intArrayOf(android.R.attr.colorAccent))
            return a.getColor(0, GREEN).also { a.recycle() }
        }

        /** For Activity.attachBaseContext: dark or light as chosen here, null to follow the phone. */
        fun nightOverride(context: Context): Configuration? {
            val night = when (AppSettings.appearance(context)) {
                "dark" -> Configuration.UI_MODE_NIGHT_YES
                "light" -> Configuration.UI_MODE_NIGHT_NO
                else -> return null
            }
            val type = context.resources.configuration.uiMode and Configuration.UI_MODE_TYPE_MASK
            return Configuration().apply { uiMode = type or night }
        }

        /** Android 12 can also be told, so that the screen shown while the app starts matches. */
        fun tellSystem(context: Context) {
            if (Build.VERSION.SDK_INT < 31) return
            context.getSystemService(UiModeManager::class.java)?.setApplicationNightMode(when (AppSettings.appearance(context)) {
                "dark" -> UiModeManager.MODE_NIGHT_YES
                "light" -> UiModeManager.MODE_NIGHT_NO
                else -> UiModeManager.MODE_NIGHT_AUTO
            })
        }

        /** A colour on the bar in [HueBar]. */
        fun hue(degrees: Float): Int = Color.HSVToColor(floatArrayOf(degrees % 360, .72f, 1f))
        val RAINBOW = IntArray(13) { hue(it * 30f) }

        private fun mix(a: Int, b: Int, t: Double): Int {
            fun c(x: Int, y: Int) = Math.round(x + (y - x) * t).toInt()
            return Color.rgb(c(Color.red(a), Color.red(b)), c(Color.green(a), Color.green(b)), c(Color.blue(a), Color.blue(b)))
        }

        /** WCAG contrast ratio, 1 to 21. */
        private fun contrast(a: Int, b: Int): Double {
            val x = Color.luminance(a); val y = Color.luminance(b)
            return (max(x, y) + .05) / (min(x, y) + .05)
        }

        private fun hueGap(a: Int, b: Int): Float {
            val x = FloatArray(3); val y = FloatArray(3)
            Color.colorToHSV(a, x); Color.colorToHSV(b, y)
            val d = abs(x[0] - y[0])
            return if (x[1] < .2f) 360f else min(d, 360 - d)
        }
    }
}

/** One choice of theme colour: a dot, with a ring around it when it is the one in use. */
class Swatch(context: Context, private val color: Int?, private val letter: String = "") : View(context) {
    private val p = Paint(Paint.ANTI_ALIAS_FLAG)
    private val d = resources.displayMetrics.density

    init {
        isFocusable = true
        accessibilityDelegate = object : AccessibilityDelegate() {
            override fun onInitializeAccessibilityNodeInfo(host: View, info: android.view.accessibility.AccessibilityNodeInfo) {
                super.onInitializeAccessibilityNodeInfo(host, info)
                info.className = RadioButton::class.java.name
                info.isCheckable = true; info.isChecked = isSelected
            }
        }
    }

    override fun onDraw(canvas: Canvas) {
        val x = width / 2f; val y = height / 2f
        val r = min(min(x, y) - 4 * d, 13 * d)
        p.style = Paint.Style.FILL
        p.shader = if (color == null) LinearGradient(x - r, 0f, x + r, 0f, Skin.RAINBOW, null, Shader.TileMode.CLAMP) else null
        p.color = color ?: Color.WHITE
        canvas.drawCircle(x, y, r, p)
        p.shader = null
        if (letter.isNotEmpty()) {
            p.color = if (Color.luminance(p.color) > .4) Color.BLACK else Color.WHITE
            p.textSize = r; p.textAlign = Paint.Align.CENTER; p.isFakeBoldText = true
            canvas.drawText(letter, x, y - (p.ascent() + p.descent()) / 2, p)
        }
        if (!isSelected && !isFocused) return
        p.style = Paint.Style.STROKE
        p.strokeWidth = 2 * d
        p.color = context.getColor(if (isSelected) R.color.text1 else R.color.stroke_hi)
        canvas.drawCircle(x, y, r + 3 * d, p)
    }
}

/** All hues in a row; drag to choose one. */
class HueBar(context: Context) : SeekBar(context) {
    init {
        max = 359
        val d = resources.displayMetrics.density
        progressDrawable = android.graphics.drawable.ShapeDrawable(android.graphics.drawable.shapes.RoundRectShape(FloatArray(8) { 8 * d }, null, null)).apply {
            intrinsicHeight = (16 * d).toInt()
            shaderFactory = object : android.graphics.drawable.ShapeDrawable.ShaderFactory() {
                override fun resize(w: Int, h: Int): Shader = LinearGradient(0f, 0f, w.toFloat(), 0f, Skin.RAINBOW, null, Shader.TileMode.CLAMP)
            }
        }
        if (Build.VERSION.SDK_INT >= 29) { maxHeight = (16 * d).toInt(); minHeight = maxHeight }
        thumbTintList = Skin.flat(context.getColor(R.color.text1))
        splitTrack = false
    }

    var color: Int
        get() = Skin.hue(progress.toFloat())
        set(c) { progress = FloatArray(3).also { Color.colorToHSV(c, it) }[0].toInt() }
}
