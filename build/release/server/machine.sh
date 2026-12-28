#!/usr/bin/env bash
# Prepares one Ubuntu 24.04 machine for one or more installations with a name (CR-229; docs/runbooks/single-server-ubuntu.md, step 3). Run as root; running it again is safe.
#
#   deploy/server/machine.sh [--swap-gb 4] [--clamav yes|no]
#
# Installs what the installations share and what holds no customer data: the .NET runtime, the PostgreSQL 16 programs (no database server is started), QPDF, Google Chrome, ClamAV, nginx, certbot,
# restic, nftables; gives ClamAV a port on this machine only and a memory limit; makes a swap file; limits the system log. Remote access and the outer firewall are steps of the runbook: they can
# lock a person out, so a person does them.
set -euo pipefail; umask 022
SWAP=4 CLAM=yes
while [ $# -gt 0 ]; do case "$1" in --swap-gb) SWAP="$2" ;; --clamav) CLAM="$2" ;; *) echo "unknown option $1" >&2; exit 1 ;; esac; shift 2; done
[ "$(id -u)" = 0 ] || { echo "run it as root" >&2; exit 1; }
. /etc/os-release
[ "$ID$VERSION_ID" = ubuntu24.04 ] || { echo "this machine is $PRETTY_NAME, not Ubuntu 24.04: the packages and the AppArmor rules for the browser differ" >&2; exit 1; }
[ "$(dpkg --print-architecture)" = amd64 ] || { echo "Google Chrome for Linux exists for x86-64 only" >&2; exit 1; }
export DEBIAN_FRONTEND=noninteractive NEEDRESTART_SUSPEND=1
step() { echo "== $*"; }
trap 'echo "stopped in line $LINENO; the last lines of the package installation:" >&2; tail -5 /var/log/apt/term.log 2>/dev/null >&2' ERR

step "packages"
# Ubuntu would start a database server "main" that belongs to nobody: each installation gets a server of its own (instance.sh).
apt-get update -q > /dev/null
apt-get install -y -q postgresql-common > /dev/null
sed -i -E '/^create_main_cluster/d' /etc/postgresql-common/createcluster.conf; echo "create_main_cluster = false" >> /etc/postgresql-common/createcluster.conf
packages="aspnetcore-runtime-10.0 postgresql-16 qpdf nginx certbot restic nftables openssl curl python3 ca-certificates unattended-upgrades"
[ "$CLAM" = no ] || packages="$packages clamav-daemon clamav-freshclam"
# Ubuntu's example page would open port 80 at once, and on a machine without IPv6 the package's installation stops because of it. (The option below keeps this file.)
[ -e /etc/nginx/sites-available/default ] || { mkdir -p /etc/nginx/sites-available; echo "# nothing here: deploy/server/proxy.sh writes the addresses" > /etc/nginx/sites-available/default; }
# shellcheck disable=SC2086
apt-get install -y -q -o Dpkg::Options::=--force-confold $packages > /dev/null
# The browser that prints letters and payslips. Ubuntu's own "chromium" is a snap: it needs a home folder and a session, which a service user does not have. Google publishes a normal package with
# its own update source, which unattended-upgrades is told about below.
if ! command -v google-chrome-stable > /dev/null; then
  install -d -m 755 /etc/apt/keyrings
  curl -fsSL https://dl.google.com/linux/linux_signing_key.pub -o /etc/apt/keyrings/google-chrome.asc
  echo "deb [arch=amd64 signed-by=/etc/apt/keyrings/google-chrome.asc] https://dl.google.com/linux/chrome/deb/ stable main" > /etc/apt/sources.list.d/google-chrome.list
  apt-get update -q > /dev/null && apt-get install -y -q google-chrome-stable > /dev/null
  # The package adds the same source a second time, without the key above.
  if [ "$(ls /etc/apt/sources.list.d/google-chrome* | wc -l)" -gt 1 ]; then find /etc/apt/sources.list.d -name 'google-chrome*' ! -name google-chrome.list -delete; fi
fi
cat > /etc/apt/apt.conf.d/52erp-unattended <<'C'
// Security updates of Ubuntu come by themselves; the browser too. The machine never restarts by itself: a person chooses the moment (both installations stand still meanwhile).
Unattended-Upgrade::Origins-Pattern { "origin=Google LLC,archive=stable"; };
Unattended-Upgrade::Automatic-Reboot "false";
C

if [ "$CLAM" = yes ]; then
  step "ClamAV: a port on this machine only, a memory limit"
  # 200 MB is the most the product accepts for one file; with less, a larger file waits for ever as "not scanned".
  sed -i -E '/^(TCPSocket|TCPAddr|StreamMaxLength|MaxFileSize|MaxScanSize|ConcurrentDatabaseReload) /d' /etc/clamav/clamd.conf
  printf 'TCPSocket 3310\nTCPAddr 127.0.0.1\nStreamMaxLength 210M\nMaxFileSize 210M\nMaxScanSize 400M\nConcurrentDatabaseReload no\n' >> /etc/clamav/clamd.conf
  mkdir -p /etc/systemd/system/clamav-daemon.service.d
  # Both installations share it: it sees one file at a time, keeps none and knows no login. The socket unit of the package only knows the local socket.
  printf '[Service]\nMemoryMax=2G\nCPUWeight=50\nRestart=on-failure\nRestartSec=30\n' > /etc/systemd/system/clamav-daemon.service.d/erp.conf
fi

step "only root may leave work to cron and at"
# Such work runs outside the share of the installation that left it, and goes on when that installation is switched off (R-3324).
echo root > /etc/cron.allow; echo root > /etc/at.allow; chmod 644 /etc/cron.allow /etc/at.allow

step "swap file and system log"
if [ "$SWAP" != 0 ] && [ -z "$(swapon --noheadings --show=NAME)" ]; then
  [ -e /swapfile ] || { fallocate -l "${SWAP}G" /swapfile; chmod 600 /swapfile; mkswap -q /swapfile; }
  grep -q '^/swapfile ' /etc/fstab || echo '/swapfile none swap sw 0 0' >> /etc/fstab
  swapon /swapfile || echo "   warning: the swap file could not be switched on"
fi
echo 'vm.swappiness = 10' > /etc/sysctl.d/90-erp.conf; sysctl -q -p /etc/sysctl.d/90-erp.conf || true
mkdir -p /etc/systemd/journald.conf.d
printf '[Journal]\nSystemMaxUse=1G\nMaxRetentionSec=90day\n' > /etc/systemd/journald.conf.d/erp.conf
systemctl daemon-reload
systemctl restart systemd-journald
if [ "$CLAM" = yes ]; then systemctl enable -q clamav-daemon clamav-freshclam; systemctl restart clamav-freshclam
  # Ubuntu's service is skipped, and not tried again, while there are no signatures: wait for the first download.
  for _ in $(seq 1 120); do [ -z "$(ls /var/lib/clamav/main.c[lv]d /var/lib/clamav/daily.c[lv]d 2>&1 | grep 'cannot access')" ] && break; sleep 5; done
  systemctl restart clamav-daemon.socket clamav-daemon || true
fi

step "what is installed"
printf '   %s\n' "$(dotnet --list-runtimes | grep AspNetCore)" "$(/usr/lib/postgresql/16/bin/postgres --version)" "$(google-chrome-stable --version)" "$(qpdf --version | head -1)" "$(nginx -v 2>&1)" "$(restic version)"
if [ "$CLAM" = yes ] && [ -z "$(ls /var/lib/clamav/*.c[lv]d 2>/dev/null)" ]; then echo "   warning: the virus signatures could not be downloaded in 10 minutes (/var/log/clamav/freshclam.log); then run this again: without ClamAV uploaded files cannot be opened"; fi
echo "machine ready; next: deploy/server/instance.sh"
