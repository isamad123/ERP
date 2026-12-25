#!/usr/bin/env bash
# The native cases of the offline matrix on an emulator (S1.76a Build item 4; FR-HRM-OFF-02, OFF-03, OFF-12, OFF-16): the queue and a file survive a kill in the middle of a send and a restart of the phone,
# nothing readable lies in the app's files, a wrong key is refused, a clock that was wrong during a failed try does not hold the queue back, erasing leaves no file. The steps are in
# apps/app/tests/device.ts; this script does what the app cannot. The image must allow `adb root` (google_apis images do). Usage: device-offline.sh <test apk> <report folder>
set -euo pipefail
apk="$1"; out="$2"; app=com.miworx.erpplatform.mobile
mkdir -p "$out"; results="$out/results.txt"; : > "$results"
trap 'adb logcat -d > "$out/logcat.txt" 2>&1 || true' EXIT
fail=0; starts=0

ready() { # the phone has started and takes commands as root
  adb wait-for-device
  timeout 300 bash -c 'until [ "$(adb shell getprop sys.boot_completed 2>/dev/null | tr -d "\r")" = 1 ]; do sleep 2; done'
  adb root > /dev/null; adb wait-for-device
}
say() { echo "$1" | tee -a "$results"; case "$1" in FAILED*) fail=1 ;; esac; }
step() { # step <name> <what it proves>: one cold start of the app, one line of its log
  starts=$((starts + 1))
  adb shell am force-stop "$app"
  adb shell am start -W -a android.intent.action.VIEW -d "erpmobile://device-test/$1/$starts" -n "$app/.MainActivity" > /dev/null
  local line=""
  for _ in $(seq 1 60); do line="$(adb logcat -d | grep -o "DEVICE-TEST $starts {.*}" | tail -1 || true)"; [ -n "$line" ] && break; sleep 1; done
  case "$line" in *'"ok":true'*) say "passed: $2 ($1)" ;; *) say "FAILED: $2 ($1): ${line:-no answer in 60 seconds}" ;; esac
}
clock() { # moves the phone's clock by seconds, and makes sure it moved
  local to=$(( $(adb shell date +%s | tr -d '\r') + $1 ))
  adb shell date "@$to" > /dev/null
  local now; now="$(adb shell date +%s | tr -d '\r')"
  if [ $((now - to)) -gt 60 ] || [ $((to - now)) -gt 60 ]; then say "FAILED: the phone's clock did not move by $1 seconds"; fi
}

ready
adb install -r "$apk" > /dev/null
adb shell settings put global auto_time 0
adb shell getprop ro.build.version.sdk > "$out/api-level.txt"

step capture "three actions and a file are kept while the first is being sent"
step reopened "after the app was killed in the middle of a send, everything is there"

files="$(adb shell "find /data/data/$app -type f" | tr -d '\r')"
echo "$files" > "$out/files.txt"
db="$(echo "$files" | grep 'device-test\.db$' || true)"
if [ -z "$db" ]; then say "FAILED: the database file was not found"; else
  if adb shell "head -c 15 $db" | grep -q "SQLite format 3"; then say "FAILED: the database file is a plain SQLite file"; else say "passed: the database file is not a plain SQLite file"; fi
fi
# A file with the words in plain sight goes in first: a search that does not find it proves nothing.
adb shell "echo PLAINTEXT-MARKER-7391 > /data/data/$app/files/control.txt"
found="$(adb shell "grep -rl 'PLAINTEXT-MARKER-7391' /data/data/$app" | tr -d '\r' || true)"
adb shell "rm /data/data/$app/files/control.txt"
if ! echo "$found" | grep -q 'control\.txt$'; then say "FAILED: the search does not see plain words, so it proves nothing"
elif echo "$found" | grep -v 'control\.txt$' | grep .; then say "FAILED: the person's words are readable in the files above"
else say "passed: none of the person's words are readable in the app's files (a control file with them was found)"; fi
step wrong_key "the file is refused with another key and opens with its own"

adb reboot; ready
step reopened "after the phone was restarted, everything is there"

clock 86400
step clock_wrong "a try fails while the clock is a day ahead"
clock -86400
step clock_repaired "with the clock right again the actions go by themselves, in order"

step erase "erasing removes the key"
if adb shell "ls /data/data/$app/files/SQLite" 2>/dev/null | grep -q 'device-test'; then say "FAILED: the database file is still there after erasing"; else say "passed: erasing removes the database file"; fi
exit $fail
