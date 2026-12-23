#!/usr/bin/env bash
# JDK 17, Kotlin compiler, .NET 8; no camera, network discovery, microphone or FFmpeg.
set -euo pipefail
root="$(cd "$(dirname "$0")/../.." && pwd)"; cd "$root"
out="$(mktemp -d)"; trap 'rm -rf "$out"' EXIT
export XDG_DATA_HOME="$out/data"
p=tools/camera-check/CameraCheck.csproj
dotnet build "$p" -p:NuGetAudit=false
dll=tools/camera-check/bin/Debug/net8.0/CameraCheck.dll
dotnet "$dll" --make-jpeg "$out/chart.jpg"
kotlinc app/src/main/java/com/qi/phoneaudiobridge/{Protocol,VideoPackets}.kt \
  tools/camera-check/KotlinFragments.kt -include-runtime -d "$out/fragments.jar"
java -jar "$out/fragments.jar" "$out/chart.jpg" "$out/frames.bin"
dotnet "$dll" "$out/frames.bin"
