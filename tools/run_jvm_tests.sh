#!/usr/bin/env bash
# JVM harness: compiles the SHIPPED pure-Kotlin sources (Protocol.kt +
# EchoCanceller.kt — no Android imports) together with tools/TestMain.kt
# and runs the header round-trip, the tokenHash/verifyCode derivations and
# the echo-cancellation measurement (synthetic speech + delayed /
# attenuated playback echo, ERLE printed in dB).
set -euo pipefail
cd "$(dirname "$0")/.."
if [[ -z "${JAVA_HOME:-}" && -x "$HOME/tools/jdk17/bin/java" ]]; then
    export JAVA_HOME="$HOME/tools/jdk17"
fi
JAVA="${JAVA_HOME:+$JAVA_HOME/bin/}java"
if [[ -z "${KOTLINC:-}" ]]; then
    if [[ -x "$HOME/tools/kotlinc/bin/kotlinc" ]]; then
        KOTLINC="$HOME/tools/kotlinc/bin/kotlinc"
    else
        KOTLINC="$(command -v kotlinc || true)"
    fi
fi
if [[ -z "$KOTLINC" ]]; then
    echo "Kotlin compiler not found; set KOTLINC or put kotlinc on PATH" >&2
    exit 1
fi
KOTLIN_STDLIB="${KOTLIN_STDLIB:-$(cd "$(dirname "$KOTLINC")/../lib" && pwd)/kotlin-stdlib.jar}"
export PATH="${JAVA_HOME:+$JAVA_HOME/bin:}$PATH"
"$KOTLINC" -jvm-target 17 -no-reflect -d tools/jvm-test.jar \
    app/src/main/java/com/qi/phoneaudiobridge/Protocol.kt \
    app/src/main/java/com/qi/phoneaudiobridge/LoopGuard.kt \
    app/src/main/java/com/qi/phoneaudiobridge/PlayoutWatchdog.kt \
    app/src/main/java/com/qi/phoneaudiobridge/SessionRecovery.kt \
    tools/TestMain.kt
"$JAVA" -cp "tools/jvm-test.jar:$KOTLIN_STDLIB" TestMainKt
# echo removal: how much of the phone's own loudspeaker is left in what it
# sends, and how a voice comes through meanwhile
"$KOTLINC" -jvm-target 17 -no-reflect -d tools/echo-test.jar \
    app/src/main/java/com/qi/phoneaudiobridge/{EchoCanceller,EchoProcessor,MicLevel,RateStep}.kt tools/TestEcho.kt
"$JAVA" -cp "tools/echo-test.jar:$KOTLIN_STDLIB" TestEchoKt
# mesh-recovery core tests (v2.2 defect A)
"$KOTLINC" -jvm-target 17 -no-reflect -d tools/recovery-test.jar \
    app/src/main/java/com/qi/phoneaudiobridge/SessionRecovery.kt \
    tools/TestRecovery.kt
"$JAVA" -cp "tools/recovery-test.jar:$KOTLIN_STDLIB" TestRecoveryKt
# cross-subnet sweep core tests (v2.2.3 FB-6)
"$KOTLINC" -jvm-target 17 -no-reflect -d tools/sweep-test.jar \
    app/src/main/java/com/qi/phoneaudiobridge/SubnetSweep.kt \
    tools/TestSweep.kt
"$JAVA" -cp "tools/sweep-test.jar:$KOTLIN_STDLIB" TestSweepKt
# discovery diagnostics core tests (hardening §5.4): per-channel counters,
# paired-probe schedule, plain-language verdict selection.
"$KOTLINC" -jvm-target 17 -no-reflect -d tools/diag-test.jar \
    app/src/main/java/com/qi/phoneaudiobridge/DiscoveryDiag.kt \
    tools/TestDiag.kt
"$JAVA" -cp "tools/diag-test.jar:$KOTLIN_STDLIB" TestDiagKt
# PC-side loop detector scenarios (v2.2.3 FB-8): the Kotlin port of
# LoopDetector.cs (tools/PcLoopDetector.kt) driven through music+AEC
# residual, a genuine electric loop, and the probe-resume failsafe.
"$KOTLINC" -jvm-target 17 -no-reflect -d tools/looppc-test.jar \
    app/src/main/java/com/qi/phoneaudiobridge/EchoCanceller.kt \
    app/src/main/java/com/qi/phoneaudiobridge/EchoProcessor.kt \
    tools/PcLoopDetector.kt \
    tools/TestLoopPc.kt
"$JAVA" -cp "tools/looppc-test.jar:$KOTLIN_STDLIB" TestLoopPcKt
# volume mapping + SET_VOLUME packet tests: TYPE_SET_VOLUME allocation and
# the percent<->gain mapping both ends convert volume through.
"$KOTLINC" -jvm-target 17 -no-reflect -d tools/volume-test.jar \
    app/src/main/java/com/qi/phoneaudiobridge/Protocol.kt \
    tools/TestVolume.kt
"$JAVA" -cp "tools/volume-test.jar:$KOTLIN_STDLIB" TestVolumeKt
# video packet layer (wave 4, plan §B.2): types 12-15, the 10-byte
# fragmentation subheader, packetize/depacketize round-trip and the
# reassembler's in-order / 200 ms-loss / keyframe-needed behaviour.
"$KOTLINC" -jvm-target 17 -no-reflect -d tools/video-test.jar \
    app/src/main/java/com/qi/phoneaudiobridge/Protocol.kt \
    app/src/main/java/com/qi/phoneaudiobridge/VideoPackets.kt \
    tools/TestVideo.kt
"$JAVA" -cp "tools/video-test.jar:$KOTLIN_STDLIB" TestVideoKt
# the camera over weak networks: how many pictures arrive, and whether the sound still does
"$KOTLINC" -jvm-target 17 -no-reflect -d tools/pace-test.jar \
    app/src/main/java/com/qi/phoneaudiobridge/{Protocol,VideoPackets,VideoPace}.kt tools/TestPace.kt
"$JAVA" -cp "tools/pace-test.jar:$KOTLIN_STDLIB" TestPaceKt
# a network that has stopped taking anything must not hold up the thread that notices it
"$KOTLINC" -jvm-target 17 -no-reflect -d tools/sendwatch-test.jar \
    app/src/main/java/com/qi/phoneaudiobridge/SendWatch.kt tools/TestSendWatch.kt
"$JAVA" -cp "tools/sendwatch-test.jar:$KOTLIN_STDLIB" TestSendWatchKt
# interaction policy (wave 3, plan Part A): the overlay stack behind the
# three back channels, FB-12 density form rules + disconnect pruning +
# compact ordering, pull-to-refresh eligibility, and the pairing-confirm
# verification watch (B-05).
"$KOTLINC" -jvm-target 17 -no-reflect -d tools/interaction-test.jar \
    app/src/main/java/com/qi/phoneaudiobridge/InteractionPolicy.kt \
    tools/TestInteraction.kt
"$JAVA" -cp "tools/interaction-test.jar:$KOTLIN_STDLIB" TestInteractionKt
# focus policy + capture watchdog (board item #3): per-direction pause
# decoupling — the uplink is gated ONLY by a real call state, media
# focus moves only the downlink, a permanent focus loss schedules
# bounded re-requests instead of latching — plus the capture rebuild
# decisions for silenced / read-erroring recorders.
"$KOTLINC" -jvm-target 17 -no-reflect -d tools/focus-test.jar \
    app/src/main/java/com/qi/phoneaudiobridge/FocusPolicy.kt \
    app/src/main/java/com/qi/phoneaudiobridge/CaptureWatchdog.kt \
    tools/TestFocus.kt
"$JAVA" -cp "tools/focus-test.jar:$KOTLIN_STDLIB" TestFocusKt
# Do not gate a manual retry on yesterday's beacon; preserve independent
# network handles and the local diagnostic history across app restarts.
"$KOTLINC" -jvm-target 17 -no-reflect -d tools/lan-test.jar \
    app/src/main/java/com/qi/phoneaudiobridge/{Protocol,SessionRecovery,ConnectionTrace}.kt tools/TestLanHandshake.kt
"$JAVA" -cp "tools/lan-test.jar:$KOTLIN_STDLIB" TestLanHandshakeKt
# Product interaction/transport boundary tests, without hardware or UI simulation.
"$KOTLINC" -jvm-target 17 -no-reflect -d tools/android-product-test.jar \
    app/src/main/java/com/qi/phoneaudiobridge/{AudioPlayoutQueue,BridgeStartGate,FocusPolicy}.kt tools/TestAndroidProduct.kt
"$JAVA" -cp "tools/android-product-test.jar:$KOTLIN_STDLIB" TestAndroidProductKt
