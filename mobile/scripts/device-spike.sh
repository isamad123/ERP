#!/usr/bin/env bash
# Runs on an emulator or a connected phone (S1.65a item 1 and 5): installs the package, starts the app cold three times and records the start time,
# runs the four spike checks through the screen and fails unless the screen reports every one as passed, then records memory and the package size.
# Usage: device-spike.sh <apk> <report folder>
set -euo pipefail
apk="$1"; out="$2"; app=com.miworx.erpplatform.mobile
mkdir -p "$out"
# S1.65b: keep the device log whatever happens (the first emulator run stopped at the first start with nothing to show why)
trap 'adb logcat -d -b crash > "$out/crash.txt" 2>&1 || true; adb logcat -d > "$out/logcat.txt" 2>&1 || true; adb exec-out screencap -p > "$out/last-screen.png" 2>/dev/null || true' EXIT
adb logcat -c || true
adb install -r "$apk" > /dev/null
adb shell pm grant "$app" android.permission.CAMERA
stat -c '%s' "$apk" > "$out/package-bytes.txt"
adb shell getprop ro.build.version.sdk > "$out/api-level.txt"
adb shell getprop ro.product.model > "$out/model.txt"

: > "$out/cold-start-ms.txt"
for i in 1 2 3; do
  adb shell am force-stop "$app"
  # a start that never draws its first screen fails the run within two minutes instead of waiting for the job's limit
  timeout 120 adb shell am start -W -n "$app/.MainActivity" | tee -a "$out/am-start.txt" | sed -n 's/^TotalTime: //p' >> "$out/cold-start-ms.txt"
  sleep 4
done

tap() { # taps the control whose accessibility label contains $1
  adb shell uiautomator dump /sdcard/ui.xml > /dev/null
  adb pull /sdcard/ui.xml "$out/ui.xml" > /dev/null
  python3 - "$1" "$out/ui.xml" <<'PY' | xargs -r adb shell input tap
import re, sys
text = open(sys.argv[2], encoding="utf-8").read()
for node in re.finditer(r'<node [^>]*content-desc="([^"]*)"[^>]*bounds="\[(\d+),(\d+)\]\[(\d+),(\d+)\]"', text):
    if sys.argv[1] in node.group(1):
        x1, y1, x2, y2 = map(int, node.groups()[1:])
        print((x1 + x2) // 2, (y1 + y2) // 2); break
PY
}
adb shell am force-stop "$app"
adb shell am start -n "$app/.MainActivity" > /dev/null
sleep 5
tap "Technology check" # S1.65b: the spike screen opens from the setup screen
sleep 3
tap "Run the checks"
sleep 8
adb shell uiautomator dump /sdcard/ui.xml > /dev/null
adb pull /sdcard/ui.xml "$out/ui-after.xml" > /dev/null
adb exec-out screencap -p > "$out/after-checks.png"
# a small screen shows only the first results: scroll to the end and read the screen again (the dump holds only what is on screen)
adb shell input swipe 200 700 200 100 400
sleep 2
adb shell uiautomator dump /sdcard/ui.xml > /dev/null
adb pull /sdcard/ui.xml "$out/ui-after-scrolled.xml" > /dev/null
adb exec-out screencap -p > "$out/after-checks-scrolled.png"
adb shell dumpsys meminfo "$app" | sed -n '1,40p' > "$out/meminfo.txt"

fail=0
for expected in "Written and read back with the key" "stored in the device's secure store" "The camera is available" "background task was registered"; do
  if ! cat "$out/ui-after.xml" "$out/ui-after-scrolled.xml" | grep -q "$expected"; then echo "NOT PASSED: $expected"; fail=1; fi
done
exit $fail
