#!/usr/bin/env bash
# The phone's update check against the published update files. Needs JAVA_HOME, ANDROID_HOME and kotlinc.
set -euo pipefail
cd "$(dirname "$0")/.."
KOTLINC="${KOTLINC:-$(command -v kotlinc)}"
STDLIB="$(cd "$(dirname "$KOTLINC")/../lib" && pwd)/kotlin-stdlib.jar"
TMP="$(mktemp -d)"; trap 'rm -rf "$TMP"' EXIT
CP="tools/json-20231013.jar:$ANDROID_HOME/platforms/android-34/android.jar"
bash tools/app_info.sh "$(tr -d '[:space:]' < VERSION)" > "$TMP/AppInfo.kt"
"$KOTLINC" -jvm-target 17 -no-reflect -d "$TMP/test.jar" -cp "$CP" \
    "$TMP/AppInfo.kt" app/src/main/java/com/qi/phoneaudiobridge/UpdateChecker.kt tools/TestUpdateFeed.kt
"$JAVA_HOME/bin/java" -cp "$TMP/test.jar:$STDLIB:$CP" TestUpdateFeedKt
