#!/usr/bin/env bash
# What a person should look at on a machine with several installations (CR-229, R-3215). As root. Exit code 0 = nothing to do.
#
#   deploy/server/check.sh                                   prints every line
#   deploy/server/check.sh --schedule 04:30 --mail prod      every day at that time (UTC); sends an e-mail through the relay of that installation, to its ERP_OPERATOR_EMAIL, when something is
#                                                            wrong, and on Mondays always: no e-mail on a Monday means that this check itself does not work
#   deploy/server/check.sh --watch yes --schedule yes --mail prod    every 15 minutes: only the continuous copies (continuous.sh); an e-mail when one is late, again after a day, and when it is over
set -uo pipefail; umask 022
SELF="$(realpath "$0")"; . "$(cd "$(dirname "$0")/.." && pwd)/instances.sh"
SCHEDULE="" MAIL="" WATCH=no
while [ $# -gt 0 ]; do [ $# -ge 2 ] || exit 1; case "$1" in --schedule) SCHEDULE="$2" ;; --mail) MAIL="$2" ;; --watch) WATCH="$2" ;; *) echo "unknown option $1" >&2; exit 1 ;; esac; shift 2; done
[ "$(id -u)" = 0 ] || { echo "run it as root" >&2; exit 1; }
if [ "$WATCH" = yes ] && [ -n "$SCHEDULE" ]; then
  [ "$MAIL" != - ] && instance_exists "$MAIL" || { echo "--mail names an installation" >&2; exit 1; }
  if [ "$SCHEDULE" = off ]; then systemctl disable -q --now erp-watch.timer; echo "nobody watches the continuous copies any more"; exit 0; fi
  printf '%s\n' "[Unit]" "Description=ERP: watch over the continuous copies" "[Service]" "Type=oneshot" "TimeoutStartSec=5min" "SuccessExitStatus=1" \
    "ExecStart=/bin/bash -c 'exec \"\$(dirname \"\$(sed -n s/^WorkingDirectory=//p $INSTANCE_UNITS/erp-api-$MAIL.service)\")/deploy/server/check.sh\" --watch yes --mail $MAIL'" > "$INSTANCE_UNITS/erp-watch.service"
  printf '%s\n' "[Unit]" "Description=ERP: watch over the continuous copies" "[Timer]" "OnCalendar=*:7/15" "[Install]" "WantedBy=timers.target" > "$INSTANCE_UNITS/erp-watch.timer"
  systemctl daemon-reload; systemctl enable -q --now erp-watch.timer; echo "the continuous copies are watched every 15 minutes; the e-mails go through the relay of $MAIL"; exit 0
fi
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
minutes() { if [ -f "$1" ]; then echo $(( ($(date +%s) - $(cat "$1")) / 60 )); else echo 999999; fi; }
copied() { if [ -f "/var/lib/erp-backup/$1.copy" ]; then echo "holds everything until $(date -u -d "@$(cat "/var/lib/erp-backup/$1.copy")" '+%F %H:%M') UTC"; else echo "is not complete yet"; fi; }
asked_for() { [ -n "$(. "/etc/erp/$1/backup.env" 2>/dev/null; printf '%s' "${RESTIC_REPOSITORY_CONTINUOUS:-}")" ]; } # a place for the continuous copy is filled in
customers() { # does a customer work there?
  [ "$(PGHOST="/run/erp-$1-db" PGPORT="$(instance_cp_field "$1" Port)" PGUSER=postgres PGCONNECT_TIMEOUT=10 instance_as "erp-$1-db" timeout 30 psql -d "$(instance_cp_field "$1" Database)" -qAtXc "select count(*) > 0 from cp.tenants where status = 'active'" 2>/dev/null)" = t ]; }
continuous() { [ -d "/var/lib/erp-backup/$1.continuous" ]; }
send() { # subject; the text is $OUT
  (set -a; . "/etc/erp/$MAIL/erp.env"; set +a; python3 -I - "$OUT" "$1" <<'P'
import os, smtplib, socket, ssl, sys
from email.message import EmailMessage
e = os.environ
m = EmailMessage()
m["From"], m["To"] = e["ERP_MAIL_FROM"], e["ERP_OPERATOR_EMAIL"]
m["Subject"] = f"ERP server {socket.gethostname()}: {sys.argv[2]}"
m.set_content(open(sys.argv[1]).read())
kind, where = e.get("ERP_SMTP_SECURITY", "starttls"), (e["ERP_SMTP_HOST"], int(e.get("ERP_SMTP_PORT") or 587))
with (smtplib.SMTP_SSL(*where, timeout=30, context=ssl.create_default_context()) if kind == "ssl" else smtplib.SMTP(*where, timeout=30)) as s:
    if kind == "starttls": s.starttls(context=ssl.create_default_context())
    if e.get("ERP_SMTP_USERNAME"): s.login(e["ERP_SMTP_USERNAME"], e["ERP_SMTP_PASSWORD"])
    s.send_message(m)
P
  ) || { echo "the e-mail could not be sent" >&2; exit 2; }
}

if [ "$WATCH" = yes ]; then
  for I in $(instance_list); do
    [ "$I" != - ] && continuous "$I" && [ "$(systemctl is-enabled "erp-api-$I" 2>/dev/null)" != disabled ] || continue
    note="/var/lib/erp-backup/$I.alarm"; : > "$OUT"
    if [ ! -e "/var/lib/erp-backup/$I.copy" ] && [ ! -e "$note" ] && [ "$(minutes "/var/lib/erp-backup/$I.continuous/started")" -le 360 ]; then good "$I: the first continuous copy is under way"
    elif [ "$(minutes "/var/lib/erp-backup/$I.copy")" -le 30 ]; then
      good "$I: the continuous copy $(copied "$I")"
      if [ -e "$note" ]; then echo "The continuous copy of $I works again." >> "$OUT"; [ -z "$MAIL" ] || send "the continuous copy of $I works again" && rm -f "$note"; fi
    else
      bad "$I: the continuous copy $(copied "$I"); it should be younger than 30 minutes"
      if [ "$(minutes "$note")" -ge 1440 ]; then
        { echo; echo "If this machine were lost now, the work since then would be lost. People can go on working meanwhile."
          [ ! -s "/var/lib/erp-backup/$I.continuous/broken" ] || echo "Log was thrown away: $(head -c 200 "/var/lib/erp-backup/$I.continuous/broken")."
          echo "The last lines:"
          journalctl -q -n 12 --no-pager -o cat -u "erp-copy-$I" -u "erp-base-$I" 2>/dev/null; echo; echo "What to do: docs/runbooks/single-server-ubuntu.md, step 8a."; } >> "$OUT"
        [ -z "$MAIL" ] || send "the continuous copy of $I has stopped" && date +%s > "$note"
      fi
    fi
  done
  [ "$wrong" = 0 ]; exit
fi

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
  if continuous "$I"; then
    rule "$I: the continuous copy $(copied "$I")" [ "$(minutes "/var/lib/erp-backup/$I.copy")" -le 30 ]
    rule "$I: a base copy was made in the last two days" [ "$(tail -1 "/var/lib/erp-backup/$I.continuous/bases" 2>/dev/null | awk -v now="$(date +%s)" '{print int((now - $2) / 86400)}' | grep . || echo 9999)" -le 1 ]
    rule "$I: the place of the continuous copy was cleaned in the last nine days" [ "$(days "/var/lib/erp-backup/$I.continuous/cleaned")" -le 8 ]
    rule "$I: the last trial with the continuous copy: $(age "/var/lib/erp-backup/$I.trial-continuous")" [ "$(days "/var/lib/erp-backup/$I.trial-continuous")" -le 40 ]
    rule "$I: somebody is told when the continuous copy stops (check.sh --watch yes --schedule yes)" systemctl is-active -q erp-watch.timer
  elif [ "$(cat "/etc/erp/$I/size" 2>/dev/null)" = production ] && { asked_for "$I" || customers "$I"; }; then
    bad "$I: no continuous copy: up to a day of work can be lost. Before the first real customer works here it must run (continuous.sh; go-live list, G6)"
  elif [ "$(cat "/etc/erp/$I/size" 2>/dev/null)" = production ]; then echo "  note  $I: no continuous copy; it must run before the first real customer works here (continuous.sh; go-live list, G6)" | tee -a "$OUT"; fi
  rule "$I: the last trial restore: $(age "/var/lib/erp-backup/$I.trial")" [ "$(days "/var/lib/erp-backup/$I.trial")" -le 40 ]
  rule "$I: the vault holds today's settings and keys (settings-copy.sh, then restore.sh --trial yes --vault-copy)" [ "$(cat "/etc/erp/$I/vault" 2>/dev/null)" = "$(instance_vault_print "$I")" ]
  if [ -f "/etc/erp/$I/proxy.env" ]; then
    rule "$I: the addresses are looked after every 15 minutes, last $(minutes /var/lib/erp-proxy/last) minute(s) ago (journalctl -u erp-proxy)" \
      [ "$(systemctl is-active erp-proxy.timer) $(systemctl show -p Result --value erp-proxy.service) $([ "$(minutes /var/lib/erp-proxy/last)" -le 60 ] && echo lately)" = "active success lately" ]
    while IFS='|' read -r host why; do bad "$I: no https for $host: $why"; done < <(cat "/var/lib/erp-proxy/$I.missing" 2>/dev/null)
  else bad "$I has no address yet: proxy.sh"; fi
  for cert in $(sed -n 's/^ *ssl_certificate \(.*\);/\1/p' "/etc/nginx/sites-available/erp-$I.conf" 2>/dev/null); do
    rule "$I: the certificate $(basename "$(dirname "$cert")") is valid until $(openssl x509 -enddate -noout -in "$cert" | cut -d= -f2)" valid "$cert"
  done
done
echo "$wrong thing(s) to look at" | tee -a "$OUT"
if [ -n "$MAIL" ] && { [ "$wrong" -gt 0 ] || [ "$(date -u +%u)" = 1 ]; }; then
  if [ "$wrong" = 0 ]; then send "everything in order"; else send "$wrong thing(s) to look at"; fi
fi
[ "$wrong" = 0 ]
