package com.qi.phoneaudiobridge

import android.app.LocaleManager
import android.content.Context
import android.content.res.Configuration
import android.content.res.Resources
import android.os.Build
import android.os.LocaleList
import java.util.Locale

/**
 * Per-app language (board item #2): the persisted AppSettings.KEY_LANGUAGE
 * ("" = follow system / "zh" / "en") applied through the platform's own
 * mechanisms — no AndroidX in this project:
 * - API 33+: the framework per-app locale service (LocaleManager).
 *   setApplicationLocales persists the choice system-side and recreates
 *   running activities; contexts pick it up automatically.
 * - API 26–32: attachBaseContext wrap — MainActivity / BridgeService
 *   wrap their base context with a Configuration carrying the chosen
 *   locale; changing the setting persists it and the caller recreates
 *   the activity so the wrap takes effect.
 */
object AppLocale {

    /** Wrap a base context for the persisted language. On 33+ the system does that
     * too, but it forgets when the app is installed anew over kept data. Safe to call before attachBaseContext completes: reads
     * SharedPreferences off [base]. */
    fun wrap(base: Context): Context {
        val chosen = AppSettings.language(base)
        val phone = Resources.getSystem().configuration.locales[0].language
        // There is one Chinese text. Readers of traditional Chinese get that rather than English.
        val lang = chosen.ifEmpty { if (phone == "zh") "zh" else return base }
        // Only the language: whatever is set here no longer follows the phone (rotation, dark mode).
        val config = Configuration()
        config.setLocale(Locale.forLanguageTag(lang))
        return base.createConfigurationContext(config)
    }

    /** The choice made in here counts; tell the system again if it has lost it (33+). */
    fun remind(context: Context) {
        if (Build.VERSION.SDK_INT < 33) return
        val lm = context.getSystemService(LocaleManager::class.java) ?: return
        val want = AppSettings.language(context)
        val has = lm.applicationLocales
        if ((if (has.isEmpty) "" else has[0].language) != want)
            lm.applicationLocales = if (want.isEmpty()) LocaleList.getEmptyLocaleList() else LocaleList.forLanguageTags(want)
    }

    /** Persist + apply a new language choice. On 33+ the framework
     * recreates activities itself; below 33 the caller must recreate
     * the activity (the wrap in attachBaseContext does the rest). */
    fun apply(context: Context, lang: String) {
        AppSettings.setLanguage(context, lang)
        if (Build.VERSION.SDK_INT >= 33) {
            val lm = context.getSystemService(LocaleManager::class.java)
            lm?.applicationLocales =
                if (lang.isEmpty()) LocaleList.getEmptyLocaleList()
                else LocaleList.forLanguageTags(lang)
        }
    }

    /** Resolve a string in the language selected right now. Long-lived
     * objects use this instead of holding on to a finished string. */
    fun text(context: Context, resId: Int, arg: Any? = null): String {
        val c = wrap(context.applicationContext ?: context)
        return if (arg == null) c.getString(resId) else c.getString(resId, arg)
    }
}
