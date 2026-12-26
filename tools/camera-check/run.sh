#!/usr/bin/env bash
# JDK 17, Kotlin compiler, .NET 10; no camera, network discovery, microphone or FFmpeg.
set -euo pipefail
root="$(cd "$(dirname "$0")/../.." && pwd)"; cd "$root"
out="$(mktemp -d)"; trap 'rm -rf "$out"' EXIT
export XDG_DATA_HOME="$out/data"
p=tools/camera-check/CameraCheck.csproj
dotnet build "$p" -p:NuGetAudit=false
dll=tools/camera-check/bin/Debug/net10.0/CameraCheck.dll
dotnet "$dll" --make-jpeg "$out/chart.jpg"
kotlinc app/src/main/java/com/qi/phoneaudiobridge/{Protocol,VideoPackets}.kt \
  tools/camera-check/KotlinFragments.kt -include-runtime -d "$out/fragments.jar"
java -jar "$out/fragments.jar" "$out/chart.jpg" "$out/frames.bin"
dotnet "$dll" "$out/frames.bin"
# the phone's encrypted channel (SecureChannel.kt) against this engine
kotlinc app/src/main/java/com/qi/phoneaudiobridge/{Protocol,SecureChannel}.kt tools/TestPythonPeer.kt \
  -cp tools/json-20231013.jar -include-runtime -d "$out/peer.jar"
sep=:; case "$(uname -s)" in MINGW*|MSYS*) sep=';';; esac
dotnet "$dll" --kotlin-peer java -cp "$out/peer.jar${sep}tools/json-20231013.jar" TestPythonPeerKt
