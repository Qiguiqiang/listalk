import com.qi.phoneaudiobridge.*
import org.json.JSONObject
import java.io.File

/** Runs twice, once for each actual compiled release channel. Does not access a signer. */
fun main(args: Array<String>) {
    val v3 = args.single() == "v3"
    check(v3 == ReleaseChannel.IS_V3)
    val legacy = File("update.json").readText()
    val live = File("update-v3.json").readText()
    val empty = JSONObject(live).put("state","unpublished").apply { remove("androidV3") }.toString()
    // Always exercise a later version, not the current candidate.
    val base = ReleaseChannel.APP_VERSION
    val version = "${base.substringBeforeLast('.')}.${base.substringAfterLast('.').toInt() + 1}"
    val entry=JSONObject().put("version",version).put("url",
        "https://github.com/Qiguiqiang/listalk/releases/download/android-v$version/LisTalk-Android-v$version.apk")
        .put("sha256","b".repeat(64)).put("notes","fixture only")
    val future=JSONObject(empty).put("state","published").put("androidV3",entry)
    check(UpdateChecker.DEFAULT_UPDATE_MANIFEST_URL.endsWith(if(v3) "/update-v3.json" else "/update.json"))
    check((UpdateChecker.parseManifest(legacy)!=null)==!v3)
    // What users get right now: readable by v3 only, whether or not something is published.
    if (JSONObject(live).optString("state") == "published") check((UpdateChecker.parseManifest(live)!=null)==v3 && !UpdateChecker.isUnpublished(live))
    else check(UpdateChecker.parseManifest(live)==null)
    check(UpdateChecker.parseManifest(empty)==null && UpdateChecker.isUnpublished(empty)==v3)
    check((UpdateChecker.parseManifest(future.toString())!=null)==v3)
    if(v3) {
        check(UpdateChecker.isNewer(version))
        check(!UpdateChecker.isNewer(ReleaseChannel.APP_VERSION))
        future.put("packageName","com.qi.phoneaudiobridge")
        check(UpdateChecker.parseManifest(future.toString())==null)
        future.put("packageName",ReleaseChannel.APP_ID);entry.put("url","https://wrong.invalid/file.apk")
        check(UpdateChecker.parseManifest(future.toString())==null)
    } else {
        check(!UpdateChecker.isNewer(UpdateChecker.parseManifest(legacy)!!.version))
    }
    println("PASS ${args.single()}: distinct package/feed, unpublished bootstrap, old/new manifest isolation")
}
