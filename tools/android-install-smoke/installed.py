"""Android 14 *disposable emulator only*: check the actual Android package manager.
No root, user file reads, microphone/camera access, private keys or production devices.
"""
import argparse
from pathlib import Path
import hashlib
import json
import os
import re
import subprocess
import time

OLD="com.qi.phoneaudiobridge"
NEW="com.qiguiqiang.listalk"
MAIN=OLD+".MainActivity"
PERM="android.permission.POST_NOTIFICATIONS"
OLD_SHA="e32890ac2af0385edb442b7982d975a812f4cc3714532a164ac42f3586aad779"
PUBLIC_SHA="4bfa544b3278c5c5f456d842fead1cf7262790b9e1f0f3191387376ed8bec2be"
CLOUD_SHA="45e716e2373c5a539b92feaaff35b0bd77c1c2bbb055b51bcc9a7e85f6962616"
OLD_CERT="37e75d5cfdda006960ddab8ed150c5920a27d725e433ffaf1cedbe2021a02a69"
NEW_CERT="e0bb6e7649d5737ff7af91af8f7c39d5ecc0fe9f2e62f91570f5ab323637759c"

def require(v,why):
    if not v: raise RuntimeError(why)

def sh(*args):
    proc=subprocess.run(list(map(str,args)),stdout=subprocess.PIPE,stderr=subprocess.STDOUT,text=True,timeout=120)
    if proc.returncode: raise RuntimeError(f"{args[0]} exited {proc.returncode}: {proc.stdout[-2000:]}")
    return proc.stdout.strip()

def adb(*args):
    return sh(Path(os.environ["ANDROID_HOME"])/"platform-tools/adb","-s","emulator-5554",*args)

def field(dump,name):
    m=re.search(r"(?m)^\s*"+re.escape(name)+r"=(\S[^\n]*)$",dump)
    require(m is not None, f"missing Android 14 dumpsys field: {name}")
    return m[1].strip()

def preflight(root):
    bt=Path(os.environ["ANDROID_HOME"])/"build-tools/34.0.0"
    for filename,digest,pkg,code,version,cert in (
        ("old.apk",OLD_SHA,OLD,"232","2.3.2",OLD_CERT),
        ("public.apk",PUBLIC_SHA,NEW,"300","3.0.0",NEW_CERT),
        ("cloud.apk",CLOUD_SHA,NEW,"301","3.0.1",NEW_CERT)):
        f=root/filename
        require(hashlib.sha256(f.read_bytes()).hexdigest()==digest,f"{filename}: file SHA-256")
        meta=sh(bt/"aapt","dump","badging",f)
        require(f"package: name='{pkg}' versionCode='{code}' versionName='{version}'" in meta, f"{filename}: package/version")
        verified=sh(bt/"apksigner","verify","--print-certs",f)
        require(re.findall(r"(?m)^Signer #\d+ certificate SHA-256 digest:\s*([0-9a-f]{64})\s*$",verified)==[cert],
                f"{filename}: signer identity")
        print(f"Verified {filename}: {pkg} {version}/{code}, SHA-256 {digest}",flush=True)

def metadata(pkg,expected_sha,expected_version):
    d=adb("shell","dumpsys","package",pkg)
    require(f"[{pkg}.fileprovider]:" in d, f"OS provider authority not registered for {pkg}")
    version=field(d,"versionName")
    code=int(field(d,"versionCode").split()[0])
    require(version==expected_version and code=={"2.3.2":232,"3.0.0":300,"3.0.1":301}[expected_version],
            "unexpected installed versionName or versionCode")
    path=adb("shell","pm","path",pkg)
    require(path.startswith("package:/data/app/") and path.endswith("/base.apk") and "\n" not in path,"not a single installed base APK")
    actual=adb("shell","sha256sum",path.removeprefix("package:")).split()[0]
    require(actual==expected_sha,"Android installed base APK hash inconsistent with checked input")
    uid=field(d,"appId")
    require(uid.isdecimal(),"Android 14 appId is not an integer")
    data=field(d,"dataDir")
    require(data in {"/data/user/0/"+pkg,"/data/data/"+pkg},"unexpected package data directory")
    return {"package":pkg,"uid":uid,"dataDir":data,"authority":pkg+".fileprovider",
            "firstInstallTime":field(d,"firstInstallTime"),"lastUpdateTime":field(d,"lastUpdateTime"),
            "notifyGranted":bool(re.search(r"(?m)^\s*android\.permission\.POST_NOTIFICATIONS: granted=true\b",d)),
            "version":version,"versionCode":code,"installedSha256":actual}

def start(pkg):
    # A system permission controller may cover the resumed Activity. Check the
    # ActivityManager launch result and a still-running app process, not a screenshot.
    component=f"{pkg}/{MAIN}"
    out=adb("shell","am","start","-W","--user","0","-n",component)
    require("Status: ok" in out and "Error:" not in out and "Activity:" in out,f"activity start failed for {pkg}: {out}")
    time.sleep(2)
    pid=adb("shell","pidof",pkg)
    require(bool(re.fullmatch(r"[0-9]+(?: [0-9]+)*",pid)),f"{pkg} exited after launching")
    print("Started "+component+"; Android reports live process.",flush=True)

def install(path,replace=False):
    args=["install","--no-streaming"]
    if replace:args.append("-r")
    out=adb(*args,path)
    require("Success" in out,f"Android package manager did not report install success: {out}")

def run(root):
    require(os.environ.get("ANDROID_SERIAL")=="emulator-5554","refuse an unspecified ADB device")
    require("1" in [adb("shell","getprop",p) for p in ("ro.boot.qemu","ro.kernel.qemu")] and
            adb("shell","getprop","ro.build.version.sdk")=="34","not the disposable Android 14 emulator")
    # An accidentally reused debug AVD should fail rather than erase an install.
    installed=set(adb("shell","pm","list","packages","--user","0").splitlines())
    require(not {"package:"+OLD,"package:"+NEW}.intersection(installed),"not a fresh install state")
    adb("shell","svc","wifi","disable");adb("shell","svc","data","disable")
    install(root/"old.apk")
    start(OLD)
    # Harmless OS-owned state to distinguish the two installs and detect resets.
    adb("shell","pm","grant","--user","0",OLD,PERM)
    adb("shell","am","force-stop","--user","0",OLD)
    old_before=metadata(OLD,OLD_SHA,"2.3.2")
    require(old_before["notifyGranted"],"old package test marker absent")
    install(root/"public.apk")
    new_before=metadata(NEW,PUBLIC_SHA,"3.0.0")
    require(not new_before["notifyGranted"],"new package unexpectedly inherited the old notification grant")
    require(old_before["uid"]!=new_before["uid"] and old_before["dataDir"]!=new_before["dataDir"],
            "packages are not distinct Android sandboxes")
    require(metadata(OLD,OLD_SHA,"2.3.2")==old_before,"installing v3 changed old package identity or state")
    start(NEW)
    adb("shell","pm","grant","--user","0",NEW,PERM)
    before=metadata(NEW,PUBLIC_SHA,"3.0.0")
    require(before["notifyGranted"],"new package test marker absent")
    adb("shell","am","force-stop","--user","0",NEW)
    time.sleep(2)  # PackageManager's formatted timestamps have one-second precision.
    install(root/"cloud.apk",replace=True)
    after=metadata(NEW,CLOUD_SHA,"3.0.1")
    require(after["versionCode"]>before["versionCode"],"not a real versionCode increase")
    for key in ("uid","dataDir","authority","firstInstallTime","notifyGranted"):
        require(before[key]==after[key],f"same-signer upgrade reset v3 {key}")
    require(before["lastUpdateTime"]<after["lastUpdateTime"],"replace did not advance lastUpdateTime")
    require(metadata(OLD,OLD_SHA,"2.3.2")==old_before,"replacing v3 changed the old app")
    start(NEW);adb("shell","am","force-stop","--user","0",NEW);start(OLD)
    return {"status":"passed","os":"Android 14 AOSP x86_64, API 34, fresh emulator",
            "oldAfterForceStop":old_before,"v3FirstInstall":before,"v3AfterIncreasingUpgrade":after,
            "limit":"Signed versionCode 300 to 301 via adb install -r on a clean emulator. Notification grant is an OS marker, not proof of preserved pairing data. No live update offer, installer UI, physical LAN/Windows/audio or OEM handset was tested; 3.0.1 is not published."}

if __name__=="__main__":
    p=argparse.ArgumentParser(description=__doc__);p.add_argument("inputs",type=Path)
    p.add_argument("--manifest-only",action="store_true");p.add_argument("--report",type=Path);a=p.parse_args()
    preflight(a.inputs)
    if not a.manifest_only:
        result=json.dumps(run(a.inputs),indent=2)
        if a.report:a.report.write_text(result+"\n")
        print(result)
