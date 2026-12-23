#!/usr/bin/env bash
# Only runs on a fresh, ephemeral, GitHub-hosted Linux VM; never attach a real handset.
set -eu -o pipefail
: "${ANDROID_HOME:?}" "${RUNNER_TEMP:?}"
[[ "${GITHUB_ACTIONS:-}" == true && "${SMOKE_RUNNER_KIND:-}" == github-hosted ]] || {
  echo "Requires an ephemeral GitHub-hosted runner; refusing to touch a connected device." >&2; exit 1; }
inputs="$1"; evidence="$2"; mkdir -p "$evidence"
export ANDROID_AVD_HOME="$RUNNER_TEMP/listalk-avds" ANDROID_SERIAL=emulator-5554
mkdir -p "$ANDROID_AVD_HOME"
image="system-images;android-34;default;x86_64"
avdmanager="$ANDROID_HOME/cmdline-tools/latest/bin/avdmanager"
emulator="$ANDROID_HOME/emulator/emulator"; adb="$ANDROID_HOME/platform-tools/adb"
[[ -c /dev/kvm ]] || { echo "/dev/kvm is missing (no Android runtime test was run)" >&2; exit 1; }
if [[ ! -r /dev/kvm || ! -w /dev/kvm ]]; then
  # Restrict the KVM permission to this runner's user, rather than granting all users access.
  if command -v setfacl >/dev/null; then sudo setfacl -m "u:$(id -un):rw" /dev/kvm
  else sudo chgrp "$(id -gn)" /dev/kvm; sudo chmod g+rw /dev/kvm; fi
fi
"$emulator" -accel-check | tee "$evidence/hypervisor.txt"
"$emulator" -version > "$evidence/emulator-version.txt"
"$adb" start-server
[[ -z "$("$adb" devices | awk 'NR > 1 && NF {print $1}')" ]] || {
  echo "Refusing a runner with a pre-existing Android device." >&2; exit 1; }
printf 'no\n' | "$avdmanager" create avd -n listalk-clean-api34 -k "$image" --device pixel_2
"$emulator" -avd listalk-clean-api34 -port 5554 -no-window -no-audio -no-boot-anim -no-snapshot \
  -memory 2048 -cores 2 -accel on -gpu software -camera-back none -camera-front none >"$evidence/emulator.log" 2>&1 &
emu_pid=$!
cleanup(){
  rc=$?
  if [[ $rc -ne 0 ]]; then
    timeout 7 "$adb" -s "$ANDROID_SERIAL" logcat -b crash -d -t 100 >"$evidence/guest-crash.log" 2>&1 || :
    tail -n 30 "$evidence/emulator.log" || :
  fi
  timeout 5 "$adb" -s "$ANDROID_SERIAL" emu kill >/dev/null 2>&1 || :
  kill "$emu_pid" 2>/dev/null || :
}
trap cleanup EXIT
deadline=$((SECONDS+420))
until [[ "$(timeout 5 "$adb" -s "$ANDROID_SERIAL" shell getprop sys.boot_completed 2>/dev/null | tr -d '\r')" == 1 ]]; do
  if ! kill -0 "$emu_pid" 2>/dev/null || (( SECONDS >= deadline )); then echo 'Emulator failed to boot in time' >&2; exit 1; fi
  sleep 2
done
"$adb" -s "$ANDROID_SERIAL" shell input keyevent KEYCODE_WAKEUP
"$adb" -s "$ANDROID_SERIAL" shell wm dismiss-keyguard
python3 tools/android-install-smoke/installed.py "$inputs" --report "$evidence/install-smoke.json"
