#!/usr/bin/env bash
# Takes a TEST installation off this machine for good (CR-229, R-3323; docs/runbooks/single-server-ubuntu.md, step 13). As root, from the release folder of another installation.
#
#   deploy/server/remove.sh --instance test --yes-delete test [--without-backup yes]
#
# Deletes its databases, files, keys, programs, users, address and certificates. What stays: its backups at the other place, and the settings in the vault. Refuses the production, and refuses while
# the last backup is older than a day. To switch it off for some time, see the runbook: nothing is deleted then.
set -euo pipefail; umask 022
HERE="$(cd "$(dirname "$0")/.." && pwd)"; . "$HERE/instances.sh"
I="" YES="" WITHOUT=no
while [ $# -gt 0 ]; do
  [ $# -ge 2 ] || { echo "$1 needs a value" >&2; exit 1; }
  case "$1" in --instance) I="$2" ;; --yes-delete) YES="$2" ;; --without-backup) WITHOUT="$2" ;; *) echo "unknown option $1" >&2; exit 1 ;; esac; shift 2
done
fail() { echo "stopped: $*; nothing was deleted" >&2; exit 2; }
[ "$(id -u)" = 0 ] || fail "run it as root"
instance_name_ok "$I" || fail "--instance names the installation"
[ -d "/etc/erp/$I" ] || fail "there is no installation '$I' on this machine"
[ "$(cat "/etc/erp/$I/size" 2>/dev/null)" = test ] || fail "$I is not a test installation, and only those are removed by this command"
[ "$YES" = "$I" ] || fail "to delete everything of $I, say --yes-delete $I"
! instance_inside "$HERE" "/opt/erp/$I" || fail "run it from the release folder of another installation: this one goes, too"
if [ "$WITHOUT" != yes ]; then
  last="$(cat "/var/lib/erp-backup/$I.last" 2>/dev/null || echo 0)"
  [ $(($(date +%s) - last)) -lt 86400 ] || fail "the last backup of $I is older than a day: backup.sh --instance $I first, or --without-backup yes"
fi
cd /; quiet() { "$@" > /dev/null 2>&1 || true; }
echo "== services"
if grep -qs -- "--mail $I'" "$INSTANCE_UNITS/erp-watch.service"; then quiet systemctl disable --now erp-watch.timer; rm -f "$INSTANCE_UNITS"/erp-watch.*; echo "   the watch over the continuous copies wrote through $I: set it up again, check.sh --watch yes --schedule yes --mail <other>"; fi
quiet systemctl disable --now "erp-copy-$I.timer" "erp-base-$I.timer"; quiet systemctl stop "erp-copy-$I.service" "erp-base-$I.service"
rm -f "$INSTANCE_UNITS/erp-copy-$I".* "$INSTANCE_UNITS/erp-base-$I".*
if grep -qs -- "--mail $I'" "$INSTANCE_UNITS/erp-check.service"; then quiet systemctl disable --now erp-check.timer; rm -f "$INSTANCE_UNITS"/erp-check.*; echo "   the daily check wrote its e-mails through $I: set it up again, check.sh --schedule <time> --mail <other>"; fi
quiet systemctl disable --now "erp-backup-$I.timer" "erp-api-$I" "erp-worker-$I" "postgresql@16-$I"; quiet systemctl stop "erp-backup-$I.service"
quiet systemctl stop "erp_$I.slice" # whatever else still runs in it
rm -rf "$INSTANCE_UNITS/erp-api-$I.service" "$INSTANCE_UNITS/erp-worker-$I.service" "$INSTANCE_UNITS/erp-api-$I.service.d" "$INSTANCE_UNITS/erp-worker-$I.service.d" "$INSTANCE_UNITS/erp-backup-$I.service" "$INSTANCE_UNITS/erp-backup-$I.timer"
echo "== addresses and certificates"
rm -f "/etc/nginx/sites-enabled/erp-$I.conf" "/etc/nginx/sites-available/erp-$I.conf"; rm -rf "/var/lib/erp-proxy/$I" "/var/lib/erp-proxy/$I.missing"
for c in "/etc/letsencrypt/live/erp-$I-"*; do [ ! -d "$c" ] || quiet certbot delete --non-interactive --cert-name "$(basename "$c")"; done
quiet systemctl reload nginx
echo "== database server, files, keys, programs"
[ ! -e "/etc/postgresql/16/$I" ] || pg_dropcluster --stop 16 "$I"
rm -rf "$INSTANCE_UNITS/postgresql@16-$I.service.d" "/etc/postgresql/16/$I" "$INSTANCE_UNITS/erp_$I.slice"
if mountpoint -q "/srv/erp-$I"; then umount "/srv/erp-$I" || { echo "stopped: something still uses /srv/erp-$I (fuser -vm /srv/erp-$I); end it and run this again" >&2; exit 3; }; fi
sed -i "\\| /srv/erp-$I ext4 |d" /etc/fstab
rm -rf "/srv/erp-$I" "/var/lib/erp-volumes/$I.img" "/opt/erp/$I" "/run/erp-$I-db" "/etc/tmpfiles.d/erp-$I.conf" "/etc/logrotate.d/erp-$I" "/var/cache/erp-backup-$I"
rm -rf "/var/lib/erp-backup/$I".*; rm -f "/var/log/nginx/erp-$I".log* "/var/log/nginx/erp-$I-error".log*
systemctl daemon-reload
for user in "erp-$I" "erp-$I-db"; do quiet userdel "$user"; quiet groupdel "$user"; done
rm -rf "/etc/erp/$I" # the keys last: until here the command could be run again
[ -z "$(instance_list)" ] || instances_firewall
echo "$I is gone from this machine. Its backups are still at the other place, and its settings in the vault: delete them there when nobody will want them. Its names in the DNS can go."
