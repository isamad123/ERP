#!/usr/bin/env bash
# Runs on an emulator or a connected phone (S1.65a item 1 and 5): installs the package, starts the app cold three times and records the start time,
# runs the four spike checks through the screen and fails unless the screen reports every one as passed, then records memory and the package size.
# S1.76b: then reads the app's private folder as root and fails when the database, a file or a session value could be read without its key.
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

# S1.76b (MSEC-02, MSEC-03): what is really on the phone. The emulator's google_apis image lets adb act as root, which a phone in the shops does not: the app's private folder
# is read as a thief with a rooted phone would read it. The check above left the database of the probe there, written with a key and closed.
fail=0
adb shell am force-stop "$app"
if adb root > /dev/null 2>&1 && sleep 3 && adb wait-for-device && [ "$(adb shell id -u | tr -d '\r')" = "0" ]; then
  data="/data/data/$app"
  adb shell "ls -lnR $data" > "$out/app-data.txt"
  adb exec-out "cat $data/files/SQLite/spike.db" > "$out/spike.db" || true
  if [ ! -s "$out/spike.db" ]; then echo "NOT PASSED: the probe's database was not found"; fail=1
  elif head -c 15 "$out/spike.db" | grep -aq "SQLite format 3"; then echo "NOT PASSED: the database file is readable without its key"; fail=1
  elif grep -aqiE "create table|probe" "$out/spike.db"; then echo "NOT PASSED: the database file holds readable text"; fail=1
  else echo "database file: no readable header, table or text"; fi
  awk '$1 ~ /^-......(r|.w)/' "$out/app-data.txt" > "$out/open-files.txt"
  if [ -s "$out/open-files.txt" ]; then echo "NOT PASSED: a file of the app can be read or written by others"; fail=1; else echo "app files: none open to others"; fi
  adb shell "cat $data/shared_prefs/*.xml 2>/dev/null" > "$out/shared-prefs.txt" || true
  if grep -aqE "eyJ[A-Za-z0-9_-]+\.|erp\.session\.[a-z.]*\">[^{]" "$out/shared-prefs.txt"; then echo "NOT PASSED: a session value stands in plain preferences"; fail=1; else echo "preferences: no session value"; fi
else
  echo "NOT PASSED: adb could not act as root on this image, the files were not inspected"; fail=1
fi
adb shell dumpsys package "$app" | grep -E "flags=|ALLOW_BACKUP|DEBUGGABLE" > "$out/package-flags.txt" || true
if grep -qE "ALLOW_BACKUP|DEBUGGABLE" "$out/package-flags.txt"; then echo "NOT PASSED: the package allows backup or debugging"; fail=1; fi

for expected in "Written and read back with the key" "stored in the device's secure store" "The camera is available" "background task was registered"; do
  if ! cat "$out/ui-after.xml" "$out/ui-after-scrolled.xml" | grep -q "$expected"; then echo "NOT PASSED: $expected"; fail=1; fi
done
exit $fail
