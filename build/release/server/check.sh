#!/usr/bin/env bash
# What a person should look at on a machine with several installations (CR-229, R-3215). As root. Exit code 0 = nothing to do.
#
#   deploy/server/check.sh                                   prints every line
#   deploy/server/check.sh --schedule 04:30 --mail prod      every day at that time (UTC); sends an e-mail through the relay of that installation, to its ERP_OPERATOR_EMAIL, when something is
#                                                            wrong, and on Mondays always: no e-mail on a Monday means that this check itself does not work
set -uo pipefail; umask 022
SELF="$(realpath "$0")"; . "$(cd "$(dirname "$0")/.." && pwd)/instances.sh"
SCHEDULE="" MAIL=""
while [ $# -gt 0 ]; do [ $# -ge 2 ] || exit 1; case "$1" in --schedule) SCHEDULE="$2" ;; --mail) MAIL="$2" ;; *) echo "unknown option $1" >&2; exit 1 ;; esac; shift 2; done
[ "$(id -u)" = 0 ] || { echo "run it as root" >&2; exit 1; }
if [ -n "$SCHEDULE" ]; then
  [[ "$SCHEDULE" =~ ^([01][0-9]|2[0-3]):[0-5][0-9]$ ]] && instance_exists "$MAIL" || { echo "--schedule is a time like 04:30, --mail an installation" >&2; exit 1; }
  printf '%s\n' "[Unit]" "Description=ERP: daily check of this machine" "[Service]" "Type=oneshot" "SuccessExitStatus=1" \
    "ExecStart=/bin/bash -c 'exec \"\$(dirname \"\$(sed -n s/^WorkingDirectory=//p $INSTANCE_UNITS/erp-api-$MAIL.service)\")/deploy/server/check.sh\" --mail $MAIL'" > "$INSTANCE_UNITS/erp-check.service"
  printf '%s\n' "[Unit]" "Description=ERP: daily check of this machine" "[Timer]" "OnCalendar=*-*-* $SCHEDULE:00 UTC" "Persistent=true" "[Install]" "WantedBy=timers.target" > "$INSTANCE_UNITS/erp-check.timer"
  systemctl daemon-reload; systemctl enable -q --now erp-check.timer; echo "this machine is checked every day at $SCHEDULE UTC"; exit 0
fi
OUT="$(mktemp)"; trap 'rm -f "$OUT"' EXIT
wrong=0
good() { echo "  ok    $*" | tee -a "$OUT"; }
bad() { echo "  LOOK  $*" | tee -a "$OUT"; wrong=$((wrong + 1)); }
rule() { local what="$1"; shift; if "$@"; then good "$what"; else bad "$what"; fi; } # text, test
disk() { local used; used="$(df --output=pcent "$1" | tail -1 | tr -dc 0-9)"; rule "disk $1: $used% used, $(df -h --output=avail "$1" | tail -1 | tr -d ' ') free" [ "$used" -lt "$2" ]; }
shut_off() { nft list table inet erp_instances > /dev/null 2>&1; }
valid() { openssl x509 -checkend 1209600 -noout -in "$1" > /dev/null; } # two weeks
days() { if [ -f "$1" ]; then echo $(( ($(date +%s) - $(cat "$1")) / 86400 )); else echo 9999; fi; }
age() { if [ -f "$1" ]; then echo "$(days "$1") day(s) ago"; else echo "never"; fi; }

disk / 80
rule "memory: $(awk '/MemAvailable/ {print int($2 / 1024)}' /proc/meminfo) MB available" [ "$(awk '/MemAvailable/ {print int($2 / 1024)}' /proc/meminfo)" -gt 600 ]
[ ! -e /var/run/reboot-required ] || bad "an update of Ubuntu waits for a restart of the machine: choose an evening (both installations stand still for some minutes)"
if systemctl cat clamav-daemon > /dev/null 2>&1; then
  rule "ClamAV answers (without it uploaded files wait and cannot be opened)" [ "$(printf 'zPING\0' | timeout 5 bash -c 'exec 3<> /dev/tcp/127.0.0.1/3310; cat >&3; head -c 4 <&3' 2>/dev/null)" = PONG ]
  rule "virus signatures are younger than 4 days" [ -n "$(find /var/lib/clamav -name 'daily.c[lv]d' -mtime -4 2>/dev/null)" ]
fi
if [[ "$(instance_list)" == *[a-z]* ]]; then
  rule "the installations are shut off from each other (systemctl restart erp-instances-firewall)" shut_off
fi
for I in $(instance_list); do
  [ "$I" != - ] || continue
  if [ "$(systemctl is-enabled "erp-api-$I" 2>/dev/null)" = disabled ]; then
    if [ "$(cat "/etc/erp/$I/size" 2>/dev/null)" = test ]; then good "$I is switched off on purpose"; else bad "$I, the production, is switched off and will not start again by itself"; fi
    continue
  fi
  for unit in "postgresql@16-$I" "erp-api-$I" "erp-worker-$I"; do rule "$unit runs" systemctl is-active -q "$unit"; done
  url="$(instance_value "$I" ASPNETCORE_URLS)"; rule "$I answers" curl -fsS -m 10 -o /dev/null "${url%%;*}/health"
  ! mountpoint -q "/srv/erp-$I" || disk "/srv/erp-$I" 85
  events="/sys/fs/cgroup/erp_$I.slice/memory.events"; [ ! -f "$events" ] || rule "$I: nothing was stopped for lack of memory since its start" [ "$(awk '$1 == "oom_kill" {print $2}' "$events")" = 0 ]
  rule "$I: the last backup: $(age "/var/lib/erp-backup/$I.last")" [ "$(days "/var/lib/erp-backup/$I.last")" -le 1 ]
  rule "$I: the last trial restore: $(age "/var/lib/erp-backup/$I.trial")" [ "$(days "/var/lib/erp-backup/$I.trial")" -le 40 ]
  rule "$I: the vault holds today's settings and keys (settings-copy.sh, then restore.sh --trial yes --vault-copy)" [ "$(cat "/etc/erp/$I/vault" 2>/dev/null)" = "$(instance_vault_print "$I")" ]
  if [ -f "/etc/erp/$I/proxy.env" ]; then
    rule "$I: the addresses are looked after every 15 minutes (journalctl -u erp-proxy)" [ "$(systemctl is-active erp-proxy.timer) $(systemctl show -p Result --value erp-proxy.service)" = "active success" ]
    while IFS='|' read -r host why; do bad "$I: no https for $host: $why"; done < <(cat "/var/lib/erp-proxy/$I.missing" 2>/dev/null)
  else bad "$I has no address yet: proxy.sh"; fi
  for cert in $(sed -n 's/^ *ssl_certificate \(.*\);/\1/p' "/etc/nginx/sites-available/erp-$I.conf" 2>/dev/null); do
    rule "$I: the certificate $(basename "$(dirname "$cert")") is valid until $(openssl x509 -enddate -noout -in "$cert" | cut -d= -f2)" valid "$cert"
  done
done
echo "$wrong thing(s) to look at" | tee -a "$OUT"
if [ -n "$MAIL" ] && { [ "$wrong" -gt 0 ] || [ "$(date -u +%u)" = 1 ]; }; then
  (set -a; . "/etc/erp/$MAIL/erp.env"; set +a; python3 -I - "$OUT" "$wrong" <<'P'
import os, smtplib, socket, ssl, sys
from email.message import EmailMessage
e = os.environ
m = EmailMessage()
m["From"], m["To"] = e["ERP_MAIL_FROM"], e["ERP_OPERATOR_EMAIL"]
m["Subject"] = f"ERP server {socket.gethostname()}: " + ("everything in order" if sys.argv[2] == "0" else f"{sys.argv[2]} thing(s) to look at")
m.set_content(open(sys.argv[1]).read())
kind, where = e.get("ERP_SMTP_SECURITY", "starttls"), (e["ERP_SMTP_HOST"], int(e.get("ERP_SMTP_PORT") or 587))
with (smtplib.SMTP_SSL(*where, timeout=30, context=ssl.create_default_context()) if kind == "ssl" else smtplib.SMTP(*where, timeout=30)) as s:
    if kind == "starttls": s.starttls(context=ssl.create_default_context())
    if e.get("ERP_SMTP_USERNAME"): s.login(e["ERP_SMTP_USERNAME"], e["ERP_SMTP_PASSWORD"])
    s.send_message(m)
P
  ) || { echo "the e-mail could not be sent" >&2; exit 2; }
fi
[ "$wrong" = 0 ]
