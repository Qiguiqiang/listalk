import com.qi.phoneaudiobridge.AppInfo
import com.qi.phoneaudiobridge.UpdateChecker
import org.json.JSONObject
import java.io.File

/** What the phone makes of the published update files, and of damaged ones. No network. */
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
