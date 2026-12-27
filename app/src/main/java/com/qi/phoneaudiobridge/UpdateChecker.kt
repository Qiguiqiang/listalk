package com.qi.phoneaudiobridge

import android.content.ContentProvider
import android.content.ContentValues
import android.content.Context
import android.content.Intent
import android.content.pm.PackageInfo
import android.content.pm.PackageManager
import android.database.Cursor
import android.net.Uri
import android.os.Build
import android.os.ParcelFileDescriptor
import org.json.JSONException
import org.json.JSONObject
import java.io.File
import java.io.FileNotFoundException
import java.io.FileOutputStream
import java.io.IOException
import java.net.HttpURLConnection
import java.net.URL
import java.security.MessageDigest

/**
 * Looks for a newer version. The phone and the PC are published together under one version number
 * and read the same small file: `{"version", "androidSha256", "notes": {"zh", "en"}}`.
 *
 * If it names a newer version the notes are shown; after a tap the package is downloaded, checked
 * and handed to the system installer. Only the version, the checksum and the notes come from the
 * file. The address is put together here, so the file cannot point anywhere else.
 */
object UpdateChecker {
    const val APP_VERSION = AppInfo.VERSION
    const val MANIFEST_URL = "https://raw.githubusercontent.com/Qiguiqiang/listalk/main/update-v3.json"
    /** The same file from GitHub's API, for when the first address is busy or cannot be reached. */
    const val SPARE_URL = "https://api.github.com/repos/Qiguiqiang/listalk/contents/update-v3.json"

    fun packageUrl(version: String) =
        "https://github.com/Qiguiqiang/listalk/releases/download/v$version/LisTalkCam-$version-Android.apk"

    /** What can go wrong, in words. This file also runs without Android resources
     *  (tools/test_update_feed.sh), so MainActivity puts the translated texts in. */
    class Strings(val http: (Int) -> String, val invalid: String, val network: String)

    @Volatile var strings = Strings({ "Server returned HTTP $it" }, "Unexpected answer", "Network unreachable")

    data class UpdateInfo(val version: String, val sha256: String, val notesZh: String, val notesEn: String)

    /** What a check came to: exactly one of the two is set. */
    class Report(val info: UpdateInfo?, val error: String?)

    fun parseManifest(json: String): UpdateInfo? {
        val root = try { JSONObject(json) } catch (_: JSONException) { return null }
        val version = root.optString("version")
        val sha = root.optString("androidSha256")
        if (!Regex("[0-9]{1,4}(\\.[0-9]{1,4}){2}").matches(version) || !Regex("[A-Fa-f0-9]{64}").matches(sha)) return null
        val notes = root.optJSONObject("notes") ?: JSONObject()
        return UpdateInfo(version, sha, notes.optString("zh"), notes.optString("en"))
    }

    /** Numeric dotted-version compare: is [remote] strictly newer than [local]? */
    fun isNewer(remote: String, local: String = APP_VERSION): Boolean {
        fun parts(v: String) = v.trim().split(".").map { it.toIntOrNull() ?: 0 }
        val r = parts(remote); val l = parts(local)
        for (i in 0 until maxOf(r.size, l.size)) {
            val rv = r.getOrElse(i) { 0 }; val lv = l.getOrElse(i) { 0 }
            if (rv != lv) return rv > lv
        }
        return false
    }

    /** Never throws and never ends without an answer: the file from the first address that has it, or else what the
     *  first one said. */
    fun check(urls: List<String> = listOf(MANIFEST_URL, SPARE_URL, MANIFEST_URL)): Report {
        var failed: Report? = null
        for (url in urls) {
            val report = ask(url)
            if (report.info != null) return report
            if (failed == null) failed = report
        }
        return failed!!
    }

    private fun ask(url: String): Report {
        var conn: HttpURLConnection? = null
        return try {
            conn = open(url, 8000)
            conn.setRequestProperty("Accept", "application/vnd.github.raw+json") // else the API wraps the file up
            val code = conn.responseCode
            if (code !in 200..299) return Report(null, strings.http(code))
            parseManifest(conn.inputStream.bufferedReader(Charsets.UTF_8).readText())
                ?.let { Report(it, null) } ?: Report(null, strings.invalid)
        } catch (e: Exception) {
            android.util.Log.w("LisTalkCam", "update check failed: $e")
            Report(null, strings.network)
        } finally {
            conn?.disconnect()
        }
    }

    private fun open(url: String, timeoutMs: Int) = (URL(url).openConnection() as HttpURLConnection).apply {
        connectTimeout = timeoutMs
        readTimeout = timeoutMs
        instanceFollowRedirects = true
        setRequestProperty("User-Agent", "LisTalkCam-Android/$APP_VERSION")
    }

    /** Goes on where the connection broke off, and gives up when four connections in a row have brought nothing.
     *  [progress] hears how many bytes there are, and of how many (0 if the server does not say). */
    fun download(url: String, dest: File, stopped: () -> Boolean, pauseMs: Long = 1000, progress: (Long, Long) -> Unit): Boolean {
        var inVain = 0
        while (inVain < 4) {
            var conn: HttpURLConnection? = null
            inVain++
            try {
                var at = dest.length()
                conn = open(url, 15000)
                if (at > 0) conn.setRequestProperty("Range", "bytes=$at-")
                val code = conn.responseCode
                if (code == 404) return false
                if (code !in 200..299) throw IOException("HTTP $code")
                val goesOn = code == 206
                if (!goesOn) at = 0
                val size = conn.contentLengthLong.let { if (it < 0) 0 else at + it }
                FileOutputStream(dest, goesOn).use { file ->
                    conn.inputStream.use { input ->
                        val buf = ByteArray(32 * 1024)
                        while (!stopped()) {
                            val n = input.read(buf)
                            if (n < 0) break
                            file.write(buf, 0, n)
                            at += n
                            if (goesOn) inVain = 0
                            progress(at, size)
                        }
                    }
                }
                if (!stopped() && at > 0 && (at == size || size == 0L)) return true
            } catch (_: Exception) {
                // the next try goes on from here
            } finally {
                conn?.disconnect()
            }
            if (stopped()) return false
            Thread.sleep(pauseMs)
        }
        return false
    }

    fun sha256Hex(file: File): String {
        val md = MessageDigest.getInstance("SHA-256")
        file.inputStream().use { input ->
            val buf = ByteArray(64 * 1024)
            while (true) {
                val n = input.read(buf)
                if (n <= 0) break
                md.update(buf, 0, n)
            }
        }
        return md.digest().joinToString("") { "%02x".format(it) }
    }

    /** A package is handed to the installer only if it is the published file, byte for byte. */
    fun verify(file: File, expectedSha256: String): Boolean =
        file.exists() && sha256Hex(file).equals(expectedSha256, ignoreCase = true)

    // The installer refuses a different signer by itself, but a package with a different app ID
    // would be offered as a new installation.
    @Suppress("DEPRECATION")
    fun isUpgradeOfThisApp(context: Context, apk: File, expectedVersion: String): Boolean = try {
        val pm = context.packageManager
        val flags = if (Build.VERSION.SDK_INT >= 28) PackageManager.GET_SIGNING_CERTIFICATES else PackageManager.GET_SIGNATURES
        val me = pm.getPackageInfo(context.packageName, flags)
        val next = pm.getPackageArchiveInfo(apk.absolutePath, flags)
        fun code(i: PackageInfo): Long = if (Build.VERSION.SDK_INT >= 28) i.longVersionCode else i.versionCode.toLong()
        fun signer(i: PackageInfo) = (if (Build.VERSION.SDK_INT >= 28) i.signingInfo?.apkContentsSigners else i.signatures)?.singleOrNull()
        val currentSigner = signer(me)
        next != null && next.packageName == me.packageName && next.versionName == expectedVersion &&
            code(next) > code(me) && currentSigner != null && currentSigner == signer(next)
    } catch (_: Exception) { false }
}

/** Hands a verified APK to the system installer via our own provider URI. */
object UpdateInstaller {
    @Volatile var sharedFile: File? = null

    fun installIntent(apk: File): Intent {
        sharedFile = apk
        val uri = Uri.parse("content://${AppInfo.ID}.fileprovider/${apk.name}")
        return Intent(Intent.ACTION_VIEW).apply {
            setDataAndType(uri, "application/vnd.android.package-archive")
            addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
            addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
        }
    }
}

/**
 * Serves exactly the one file registered in [UpdateInstaller.sharedFile] to the installer. It
 * stands in for AndroidX FileProvider, which this project does without.
 */
class TinyFileProvider : ContentProvider() {
    override fun onCreate(): Boolean = true

    override fun openFile(uri: Uri, mode: String): ParcelFileDescriptor? {
        val f = UpdateInstaller.sharedFile
        if (f == null || !f.exists() || uri.lastPathSegment != f.name) throw FileNotFoundException(uri.toString())
        return ParcelFileDescriptor.open(f, ParcelFileDescriptor.MODE_READ_ONLY)
    }

    override fun getType(uri: Uri): String = "application/vnd.android.package-archive"
    override fun query(uri: Uri, projection: Array<out String>?, selection: String?, selectionArgs: Array<out String>?, sortOrder: String?): Cursor? = null
    override fun insert(uri: Uri, values: ContentValues?): Uri? = null
    override fun delete(uri: Uri, selection: String?, selectionArgs: Array<out String>?): Int = 0
    override fun update(uri: Uri, values: ContentValues?, selection: String?, selectionArgs: Array<out String>?): Int = 0
}
