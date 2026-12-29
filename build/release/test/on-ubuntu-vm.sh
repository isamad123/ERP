#!/usr/bin/env bash
# Runs two-instances-test.sh on a new virtual machine made from Ubuntu's own 24.04 server image (CR-229, R-3217): the same system a rented server comes with, with its AppArmor rules for the browser,
# its control groups and its start by systemd; a build runner has none of that in the state a customer gets it. Used by the release workflow; needs qemu-system-x86, qemu-utils, genisoimage, ssh.
#
#   build/release/test/on-ubuntu-vm.sh --archive <archive> [--memory 12288] [--cpus 4] [--workdir dir] [--keep yes] [--image <file>] [--ca <extra root certificate>] [--only "<command>"]
#
# With /dev/kvm the whole test takes about 10 minutes; without it (slow) --only runs a shorter command as root on the machine, in the folder with the archives and tests.
set -euo pipefail
HERE="$(cd "$(dirname "$0")" && pwd)"
ARCHIVE="" MEMORY=12288 CPUS=4 WORK="" KEEP=no IMAGE="" CA="" ONLY=""
while [ $# -gt 0 ]; do case "$1" in --archive) ARCHIVE="$2" ;; --memory) MEMORY="$2" ;; --cpus) CPUS="$2" ;; --workdir) WORK="$2" ;; --keep) KEEP="$2" ;; --image) IMAGE="$2" ;;
  --ca) CA="$2" ;; --only) ONLY="$2" ;; *) echo "unknown option $1" >&2; exit 1 ;; esac; shift 2; done
[ -f "$ARCHIVE" ] || { echo "see the usage in $0" >&2; exit 1; }
ARCHIVE="$(realpath "$ARCHIVE")"; [ -z "$IMAGE" ] || IMAGE="$(realpath "$IMAGE")"; [ -z "$CA" ] || CA="$(realpath "$CA")" # the work is done in another folder
WORK="${WORK:-$(mktemp -d)}"; mkdir -p "$WORK"; cd "$WORK"
SITE=https://cloud-images.ubuntu.com/releases/noble/release NAME=ubuntu-24.04-server-cloudimg-amd64.img
if [ -z "$IMAGE" ]; then
  curl -fsSL -o "$NAME" "$SITE/$NAME"; curl -fsSL "$SITE/SHA256SUMS" | grep " \*$NAME\$" | sha256sum -c -
  IMAGE="$WORK/$NAME"
fi
qemu-img create -q -f qcow2 -F qcow2 -b "$(realpath "$IMAGE")" disk.qcow2 60G
rm -f key key.pub; ssh-keygen -q -t ed25519 -N '' -f key
{ echo "#cloud-config"; echo "ssh_authorized_keys: ['$(cat key.pub)']"; echo "ssh_deletekeys: true"
  if [ -n "$CA" ]; then echo "ca_certs:"; echo "  trusted:"; echo "  - |"; sed 's/^/   /' "$CA"; fi; } > user-data
echo "instance-id: two-instances" > meta-data
genisoimage -quiet -output seed.iso -volid cidata -joliet -rock user-data meta-data
accel=(-accel kvm -cpu host); [ -w /dev/kvm ] || { accel=(-accel "tcg,thread=multi" -cpu max); echo "no /dev/kvm: the machine is slow"; }
qemu-system-x86_64 "${accel[@]}" -smp "$CPUS" -m "$MEMORY" -display none -serial file:console.log -drive file=disk.qcow2,if=virtio,cache=unsafe -drive file=seed.iso,if=virtio,media=cdrom,readonly=on \
  -nic user,model=virtio-net-pci,hostfwd=tcp:127.0.0.1:2222-:22 -daemonize -pidfile vm.pid
stop() { [ "$KEEP" = yes ] || kill "$(cat "$WORK/vm.pid")" 2>/dev/null || true; }
trap stop EXIT
SSH=(ssh -q -i "$WORK/key" -p 2222 -o StrictHostKeyChecking=no -o UserKnownHostsFile=/dev/null -o ServerAliveInterval=30 ubuntu@127.0.0.1)
for n in $(seq 1 180); do "${SSH[@]}" -o ConnectTimeout=5 true 2>/dev/null && break; [ "$n" -lt 180 ] || { tail -20 console.log >&2; echo "the machine did not start" >&2; exit 2; }; sleep 5; done
"${SSH[@]}" 'cloud-init status --wait > /dev/null; . /etc/os-release; echo "$PRETTY_NAME, kernel $(uname -r), $(nproc) processors, $(free -m | awk "/^Mem/ {print \$2}") MB, disk $(df -h --output=size / | tail -1)"'
"${SSH[@]}" 'mkdir -p two/test'
send() { "${SSH[@]}" "cat > 'two/$2'" < "$1"; }
send "$ARCHIVE" "$(basename "$ARCHIVE")";
for f in two-instances-test.sh platform_admin.py secret_store.py smtp_sink.py; do send "$HERE/$f" "test/$f"; done
if [ -n "$ONLY" ]; then "${SSH[@]}" "cd two && sudo bash -c '$ONLY'"
else "${SSH[@]}" "cd two && sudo bash test/two-instances-test.sh --archive '$(basename "$ARCHIVE")'"; fi
