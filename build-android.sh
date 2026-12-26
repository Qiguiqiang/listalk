#!/usr/bin/env bash
# Builds the Android app without Gradle: aapt2, kotlinc (Android and kotlin-stdlib only), d8,
# zipalign. Leaves two files in build-manual/:
#   LisTalkCam-<version>-Android-unsigned.apk  what the release workflow signs
#   LisTalkCam-<version>-Android-debug.apk     signed with a local test key, to try on your own phone
# Needs JDK 17, the Kotlin 1.9.24 compiler and the Android SDK (platform 34, build tools 34.0.0).
set -euo pipefail
cd "$(dirname "$0")"

export JAVA_HOME="${JAVA_HOME:-$HOME/tools/jdk17}"
export PATH="$JAVA_HOME/bin:$PATH"
SDK="${ANDROID_HOME:-$HOME/android-sdk}"
BT="$SDK/build-tools/34.0.0"
ANDROID_JAR="$SDK/platforms/android-34/android.jar"
KOTLINC="${KOTLINC:-$HOME/tools/kotlinc/bin/kotlinc}"
VERSION="$(tr -d '[:space:]' < VERSION)"
[[ "$VERSION" =~ ^([0-9]+)\.([0-9]+)\.([0-9]+)$ ]] || { echo "VERSION must read x.y.z" >&2; exit 1; }
CODE=$((BASH_REMATCH[1] * 10000 + BASH_REMATCH[2] * 100 + BASH_REMATCH[3]))
WORK=build-manual/work
NAME="build-manual/LisTalkCam-$VERSION-Android"

rm -rf "$WORK"
mkdir -p "$WORK/gen" "$WORK/dex" "$WORK/javac-out"

echo "== 1/5 resources =="
"$BT/aapt2" compile --dir app/src/main/res -o "$WORK/res.zip"
"$BT/aapt2" link -o "$WORK/base.apk" -I "$ANDROID_JAR" \
    --manifest app/src/main/AndroidManifest.xml --custom-package com.qi.phoneaudiobridge \
    --version-name "$VERSION" --version-code "$CODE" \
    --java "$WORK/gen" --min-sdk-version 26 --target-sdk-version 34 \
    "$WORK/res.zip"
bash tools/app_info.sh "$VERSION" > "$WORK/gen/AppInfo.kt"

echo "== 2/5 Kotlin =="
find app/src/main/java "$WORK/gen" -name '*.kt' > "$WORK/sources.txt"
"$KOTLINC" -cp "$ANDROID_JAR:app/libs/zxing-core-3.5.3.jar" -jvm-target 17 -no-reflect \
    -d "$WORK/app.jar" @"$WORK/sources.txt" $(find "$WORK/gen" -name '*.java')

echo "== 3/5 R classes =="
"$JAVA_HOME/bin/javac" -encoding UTF-8 -source 8 -target 8 -nowarn \
    -cp "$WORK/app.jar:$ANDROID_JAR" -d "$WORK/javac-out" $(find "$WORK/gen" -name '*.java')
"$JAVA_HOME/bin/jar" cf "$WORK/java-gen.jar" -C "$WORK/javac-out" .

echo "== 4/5 dex =="
STDLIB="$(cd "$(dirname "$KOTLINC")/../lib" && pwd)/kotlin-stdlib.jar"
"$BT/d8" --min-api 26 --lib "$ANDROID_JAR" --output "$WORK/dex" \
    "$WORK/app.jar" "$WORK/java-gen.jar" "$STDLIB" app/libs/zxing-core-3.5.3.jar

echo "== 5/5 package =="
cp "$WORK/base.apk" "$WORK/unaligned.apk"
(cd "$WORK/dex" && zip -q ../unaligned.apk classes.dex)
"$BT/zipalign" -f -p 4 "$WORK/unaligned.apk" "$NAME-unsigned.apk"
"$BT/zipalign" -c 4 "$NAME-unsigned.apk"
if [[ ! -f build-manual/debug.keystore ]]; then
    "$JAVA_HOME/bin/keytool" -genkeypair -keystore build-manual/debug.keystore \
        -storepass android -keypass android -alias androiddebugkey \
        -keyalg RSA -keysize 2048 -validity 10000 -dname "CN=LisTalkCam local test"
fi
"$BT/apksigner" sign --ks build-manual/debug.keystore --ks-pass pass:android --key-pass pass:android \
    --v4-signing-enabled false --out "$NAME-debug.apk" "$NAME-unsigned.apk"
echo "DONE: $NAME-unsigned.apk $NAME-debug.apk"
