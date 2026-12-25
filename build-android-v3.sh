#!/usr/bin/env bash
# V3 never falls back to a debug signature. Signing is a separate offline step.
set -euo pipefail
cd "$(dirname "$0")"
export JAVA_OPTS="${JAVA_OPTS:--Xms128m -Xmx1536m}"
export LISTALK_ANDROID_CHANNEL=v3 LISTALK_UNSIGNED_CANDIDATE=1
exec bash build-android.sh
