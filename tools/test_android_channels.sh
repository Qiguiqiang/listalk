#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
KOTLINC="${KOTLINC:-$(command -v kotlinc)}"
STDLIB="$(cd "$(dirname "$KOTLINC")/../lib" && pwd)/kotlin-stdlib.jar"
TMP="$(mktemp -d)"; trap 'rm -rf "$TMP"' EXIT
AJ="$ANDROID_HOME/platforms/android-34/android.jar"
for channel in legacy v3; do
    "$KOTLINC" -jvm-target 17 -no-reflect -d "$TMP/$channel.jar" -cp "tools/json-20231013.jar:$AJ" \
        app/src/"$channel"/ReleaseChannel.kt app/src/main/java/com/qi/phoneaudiobridge/UpdateChecker.kt tools/TestAndroidUpdateChannel.kt
    "$JAVA_HOME/bin/java" -cp "$TMP/$channel.jar:tools/json-20231013.jar:$STDLIB:$AJ" TestAndroidUpdateChannelKt "$channel"
done
