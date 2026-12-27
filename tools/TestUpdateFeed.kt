import com.qi.phoneaudiobridge.AppInfo
import com.qi.phoneaudiobridge.UpdateChecker
import com.sun.net.httpserver.HttpServer
import org.json.JSONObject
import java.io.File
import java.net.InetSocketAddress

/** What the phone makes of the published update files, and of damaged ones, and how it downloads. No network. */
fun main() {
    val sha = "b".repeat(64)
    fun feed(version: String, sha256: String = sha) = JSONObject().put("version", version).put("androidSha256", sha256)
        .put("notes", JSONObject().put("zh", "新").put("en", "new")).put("url", "https://wrong.invalid/x.apk").toString()

    check(UpdateChecker.APP_VERSION == File("VERSION").readText().trim())
    check(UpdateChecker.parseManifest(feed("99.0.1")) == UpdateChecker.UpdateInfo("99.0.1", sha, "新", "new"))
    for (version in listOf("", "3", "3.2", "3.2.0-beta", "v3.2.0", "3.2.0/../x", "3.2.0\n"))
        check(UpdateChecker.parseManifest(feed(version)) == null) { "accepted version '$version'" }
    for (damaged in listOf("", "{}", "[]", "<html></html>", feed("99.0.1", "abc")))
        check(UpdateChecker.parseManifest(damaged) == null) { "accepted '$damaged'" }
    println("PASS a damaged file or an address inside it leads nowhere")

    check(UpdateChecker.packageUrl("99.0.1") ==
        "https://github.com/Qiguiqiang/listalk/releases/download/v99.0.1/LisTalkCam-99.0.1-Android.apk")
    println("PASS the phone's package is in the same release as the PC's")

    check(UpdateChecker.isNewer("99.0.0") && UpdateChecker.isNewer("3.10.0", "3.9.9"))
    check(!UpdateChecker.isNewer(AppInfo.VERSION) && !UpdateChecker.isNewer("3.1.9", "3.2.0"))
    println("PASS versions compare as numbers")

    // Every connection breaks off after 20 000 bytes.
    val data = ByteArray(300_000) { (it * 31 + it / 251).toByte() }
    val asked = ArrayList<String?>()
    val server = HttpServer.create(InetSocketAddress("127.0.0.1", 0), 0)
    server.createContext("/app.apk") { x ->
        val range = x.requestHeaders.getFirst("Range")
        asked += range
        val from = range?.removeSurrounding("bytes=", "-")?.toInt() ?: 0
        x.sendResponseHeaders(if (range != null) 206 else 200, (data.size - from).toLong())
        x.responseBody.write(data, from, minOf(data.size - from, 20_000))
        x.responseBody.flush()
        x.close()
    }
    var silent = 0
    server.createContext("/silent.apk") { x -> silent++; x.sendResponseHeaders(200, 1000); x.close() }
    fun page(path: String, code: Int, body: ByteArray) = server.createContext(path) { x ->
        x.sendResponseHeaders(code, body.size.toLong())
        x.responseBody.write(body)
        x.close()
    }
    page("/busy", 503, "<html></html>".toByteArray())
    page("/refused", 403, "{}".toByteArray())
    page("/file", 200, feed("99.0.0").toByteArray())
    server.start()
    val file = File.createTempFile("update", ".apk")
    try {
        val url = "http://127.0.0.1:${server.address.port}"
        val heard = ArrayList<Pair<Long, Long>>()
        check(UpdateChecker.download("$url/app.apk", file, { false }, 1) { done, size -> heard += done to size })
        check(file.readBytes().contentEquals(data) && asked == listOf(null) + (1..14).map { "bytes=${it * 20_000}-" }) { "asked for $asked" }
        check(heard.last() == 300_000L to 300_000L && heard == heard.sortedBy { it.first } && heard.all { it.second == 300_000L })
        file.delete()
        check(!UpdateChecker.download("$url/app.apk", file, { heard.size > 0 }, 1) { _, _ -> }) { "went on after it was stopped" }
        file.delete()
        check(!UpdateChecker.download("$url/missing.apk", file, { false }, 60_000) { _, _ -> }) { "found a file that is not there" }
        check(!UpdateChecker.download("$url/silent.apk", file, { false }, 1) { _, _ -> } && silent == 4) { "asked $silent times" }
        println("PASS a broken download goes on where it was, one that brings nothing or was stopped does not")

        check(UpdateChecker.check(listOf("$url/busy", "$url/file", "$url/missing")).info?.version == "99.0.0")
        check(UpdateChecker.check(listOf("$url/busy", "$url/refused")).let { it.info == null && it.error!!.contains("503") })
        check(UpdateChecker.SPARE_URL != UpdateChecker.MANIFEST_URL && UpdateChecker.SPARE_URL.endsWith("/update-v3.json"))
        println("PASS when the first address is busy, the second one has the file")
    } finally {
        server.stop(0) // or this would never end
        file.delete()
    }

    // 2.x reads update.json. It has another app ID and signer and cannot be updated to this one.
    check(UpdateChecker.parseManifest(File("update.json").readText()) == null)
    val live = JSONObject(File("update-v3.json").readText())
    val now = UpdateChecker.parseManifest(live.toString())
    check(now != null && now.notesZh.isNotEmpty() && now.notesEn.isNotEmpty())
    // Without it the PC can only open the download page. Before 3.4.0 it did nothing else.
    check(!UpdateChecker.isNewer(now!!.version, "3.3.0") || Regex("[0-9a-f]{64}").matches(live.optString("windowsSha256")))
    // 3.0 and 3.1 read this part, and show its notes only if the address looks the way it did then.
    val old = live.getJSONObject("androidV3")
    check(live["channel"] == "listalk-android-v3" && live["packageName"] == AppInfo.ID && live["state"] == "published")
    check(old["version"] == now.version && old["sha256"] == now.sha256 && old.getString("notes").isNotEmpty() && old["url"] ==
        "https://github.com/Qiguiqiang/listalk/releases/download/android-v${now.version}/LisTalk-Android-v${now.version}.apk")
    println("PASS the published file can be read by this version and by 3.0 and 3.1, the one for 2.x is left alone")
}
