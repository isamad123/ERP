#!/usr/bin/env bash
# The addresses of ONE installation in nginx, with their certificates (CR-229, R-3213, R-3325, R-3326; docs/runbooks/single-server-ubuntu.md, step 7). As root, after install.sh.
#
#   deploy/server/proxy.sh --instance prod --console-allow 203.0.113.7[,198.51.100.0/24]|none --email <owner's e-mail> [--customers-allow <addresses>|all] [--cert <file> --key <file>]...
#   deploy/server/proxy.sh --instance prod                    again with what was said before
#   deploy/server/proxy.sh --auto yes                         every installation; the timer does that every 15 minutes
#
# The customers' addresses are not typed here: they are the ones the control database serves or waits to verify (cp.tenant_domains), so a new customer's address opens by itself, and a removed one
# goes. A name that merely points to this machine gets no answer and no certificate. The console's address and the API's port come from the installation.
# Certificates: one for each address, from Let's Encrypt, renewed by certbot's own timer. Giving --email accepts the terms of Let's Encrypt. Before it is asked, this script sees for itself that the
# name reaches this machine: a failed attempt counts against a limit there. --cert/--key (more than once): certificates of your own, a wildcard for the vendor's domain for example; every
# address one of them covers uses it. The console answers only to --console-allow and, always, through an SSH tunnel to this machine; "none" = only the tunnel.
# What it takes care of, because the product cannot: the caller's address is written by the proxy, never taken from the caller (R-2311); the strict-HTTPS header (the API sees plain HTTP);
# no log line holds a query (activation links carry a token), and calls of the anonymous-report page leave no line at all; no upload or download is put down on this machine's disk.
set -euo pipefail; umask 022; shopt -s lastpipe # what stands behind a pipe runs in this shell, so it can say that something changed
. "$(cd "$(dirname "$0")/.." && pwd)/instances.sh"
fail() { echo "stopped: $*" >&2; exit 2; }
I="" AUTO=no NEW_CALLOW="" NEW_UALLOW="" NEW_MAIL="" NEW_ACME="" NEW_CERTS=() NEW_KEYS=()
while [ $# -gt 0 ]; do
  [ $# -ge 2 ] || { echo "$1 needs a value" >&2; exit 1; }
  case "$1" in --instance) I="$2" ;; --auto) AUTO="$2" ;; --console-allow) NEW_CALLOW="$2" ;; --customers-allow) NEW_UALLOW="$2" ;; --email) NEW_MAIL="$2" ;; --acme-server) NEW_ACME="$2" ;; # the last: tests
    --cert) NEW_CERTS+=("$2") ;; --key) NEW_KEYS+=("$2") ;; *) echo "unknown option $1" >&2; exit 1 ;; esac
  shift 2
done
[ "$(id -u)" = 0 ] || fail "run it as root"
exec 8> /run/erp-proxy.lock; flock -w 600 8 || fail "another run has not ended for 10 minutes"
WEB=/var/www/erp-acme ACME_PATH=.well-known/acme-challenge LE=/etc/letsencrypt/live NOTES=/var/lib/erp-proxy
HOST_RULE='^[a-z0-9]([a-z0-9-]*[a-z0-9])?(\.[a-z0-9]([a-z0-9-]*[a-z0-9])?)+$'
SIX=""; [ ! -s /proc/net/if_inet6 ] || SIX=yes
listen() { echo "  listen $1;"; [ -z "$SIX" ] || echo "  listen [::]:$1;"; }
kind() { cat "/etc/erp/$1/size" 2>/dev/null || echo production; }
console_of() { instance_value "$1" Platform__HostNames; }
CHANGED=no
place() { # file: standard input goes there when it says something new
  local new; new="$(mktemp "$1.XXXXXX")"; cat > "$new"; chmod 644 "$new"
  if cmp -s "$new" "$1"; then rm "$new"; else [ ! -e "$1" ] || cp "$1" "$1.before"; mv "$new" "$1"; CHANGED=yes; fi
}

# names_of <installation>: the addresses of its customers, one a line. No answer of the database within a minute = not exit code 0, and nothing is changed or deleted.
names_of() {
  timeout -k 5 60 runuser -u "erp-$1-db" -- env PGCONNECT_TIMEOUT=10 psql -h "/run/erp-$1-db" -p "$(instance_cp_field "$1" Port)" -U postgres -d "$(instance_cp_field "$1" Database)" -qAtX -v ON_ERROR_STOP=1 \
    -c "select h.host from cp.tenant_domains h join cp.tenants t on t.id = h.tenant_id where coalesce(h.domain_state, 'active') in ('active', 'pending') and t.status <> 'deleted' order by 1"
}

shared() {
  install -d -m 755 "$WEB/$ACME_PATH" "$NOTES"
  rm -f /etc/nginx/sites-enabled/default
  { echo "# Shared by the installations of this machine (deploy/server/proxy.sh)."
    echo "server_tokens off; server_names_hash_bucket_size 512; server_names_hash_max_size 4096;"
    echo "map \$uri \$erp_uri { ~^/api/public/careers/offers/ /api/public/careers/offers/-; default \$uri; }"
    echo "log_format erp '\$remote_addr [\$time_iso8601] \$host \"\$request_method \$erp_uri\" \$status \$body_bytes_sent \$request_time';"
    echo "ssl_protocols TLSv1.2 TLSv1.3; ssl_session_cache shared:erp:10m; ssl_session_tickets off;"
    echo "# An address nobody configured gets no answer and no certificate."
    echo "server {"; listen "80 default_server"; echo "  server_name _; access_log off;"; echo "  return 444;"; echo "}"
    echo "server {"; listen "443 ssl http2 default_server"; echo "  server_name _; ssl_reject_handshake on;"; echo "}"; } | place /etc/nginx/conf.d/erp-common.conf
  sed -i -E 's/^(\s*)ssl_protocols /\1# ssl_protocols /' /etc/nginx/nginx.conf # Ubuntu's line allows TLS 1.0; ours is in erp-common.conf
  place /etc/nginx/snippets/erp-proxy.conf <<'C'
# How every request goes to an API of this machine (deploy/server/proxy.sh).
proxy_http_version 1.1;
proxy_set_header Connection "";
proxy_set_header Host $host;
proxy_set_header X-Forwarded-For $remote_addr;
proxy_set_header X-Forwarded-Proto $scheme;
proxy_set_header Forwarded "";
proxy_connect_timeout 5s;
proxy_send_timeout 300s;
proxy_read_timeout 300s;
# Salaries and documents pass through: nothing of them is written to this machine's disk by the proxy.
proxy_request_buffering off;
proxy_max_temp_file_size 0;
C
  mkdir -p /etc/letsencrypt/renewal-hooks/deploy; printf '#!/bin/sh\nsystemctl reload nginx\n' > /etc/letsencrypt/renewal-hooks/deploy/erp-nginx; chmod 755 /etc/letsencrypt/renewal-hooks/deploy/erp-nginx
}

allow() { local a; case "$1" in all|"") return 0 ;; none) ;; *) for a in ${1//,/ }; do echo "  allow $a;"; done ;; esac; echo "  allow 127.0.0.1;"; [ -z "$SIX" ] || echo "  allow ::1;"; echo "  deny all;"; }
covers() { [ -s "$1" ] && [[ "$(openssl x509 -noout -checkhost "$2" -in "$1" 2>/dev/null)" == *"does match"* ]]; }
own_certificate() { # address: prints "certificate key" when there is one that covers it
  local n
  for n in "${!CERTS[@]}"; do if covers "${CERTS[$n]}" "$1" && openssl x509 -noout -checkend 0 -in "${CERTS[$n]}" > /dev/null; then echo "${CERTS[$n]} ${KEYS[$n]}"; return; fi; done
  if covers "$LE/erp-$I-$1/fullchain.pem" "$1"; then echo "$LE/erp-$I-$1/fullchain.pem $LE/erp-$I-$1/privkey.pem"; fi
}
site() { # address, certificate, key, who may come [, console]
  echo "server {"; listen "443 ssl http2"; echo "  server_name $1;"
  echo "  ssl_certificate $2;"; echo "  ssl_certificate_key $3;"
  echo "  access_log /var/log/nginx/erp-$I.log erp;"; echo "  error_log /var/log/nginx/erp-$I-error.log crit;" # an ordinary error line would quote the whole request, tokens too
  echo "  add_header Strict-Transport-Security \"max-age=31536000\" always;"
  echo "  client_max_body_size 210m;"
  allow "$4"
  echo "  location / { include snippets/erp-proxy.conf; proxy_pass http://erp_$I; }"
  [ "${5:-}" != console ] || { echo "  # The one address of the console's name that phones ask: which address belongs to a company code (docs/runbooks/mobile-setup.md). The product limits it."
    echo "  location = /api/public/tenant-endpoint { allow all; include snippets/erp-proxy.conf; proxy_pass http://erp_$I; }"; }
  echo "  # The anonymous-report page: the product keeps no address of the reporter, so the proxy keeps none either (docs/runbooks/employee-relations.md)."
  echo "  location ~ ^/(report|api/public/relations)(/|\$) { access_log off; error_log /dev/null crit; include snippets/erp-proxy.conf; proxy_pass http://erp_$I; }"
  echo "}"
}
write_site() {
  local h pair
  { echo "# Written by deploy/server/proxy.sh for the installation $I; change it there."
    echo "upstream erp_$I { server 127.0.0.1:$PORT; keepalive 16; }"
    echo "server {"; listen 80; echo "  server_name $CONSOLE${NAMES[*]:+ ${NAMES[*]}};"; echo "  access_log off;"
    echo "  location /$ACME_PATH/ { root $WEB; }"
    echo "  # The product's proof that a customer's own domain leads here (tenant domain verify): asked over plain http, before there is a certificate."
    echo "  location /.well-known/erp-domain/ { include snippets/erp-proxy.conf; proxy_pass http://erp_$I; }"
    echo "  location / { return 301 https://\$host\$request_uri; }"; echo "}"
    for h in "${NAMES[@]}"; do pair="$(own_certificate "$h")"; [ -z "$pair" ] || site "$h" ${pair% *} "${pair#* }" "$CUSTOMERS_ALLOW"; done
    pair="$(own_certificate "$CONSOLE")"; [ -z "$pair" ] || site "$CONSOLE" ${pair% *} "${pair#* }" "$CONSOLE_ALLOW" console; } | place "$FILE"
  if [ "$CHANGED" = yes ] || [ -e /etc/nginx/conf.d/erp-common.conf.before ] || [ -e /etc/nginx/snippets/erp-proxy.conf.before ] || [ ! -L "/etc/nginx/sites-enabled/erp-$I.conf" ]; then reload; fi
}
reload() {
  local said f; ln -sf "$FILE" "/etc/nginx/sites-enabled/erp-$I.conf"
  if ! said="$(nginx -t 2>&1)"; then
    echo "$said" >&2
    for f in "$FILE" /etc/nginx/conf.d/erp-common.conf /etc/nginx/snippets/erp-proxy.conf; do [ ! -e "$f.before" ] || mv "$f.before" "$f"; done
    nginx -t 2> /dev/null || rm -f "/etc/nginx/sites-enabled/erp-$I.conf"
    fail "nginx does not accept the file for $I; what it had before is back in place"
  fi
  rm -f "$FILE.before" /etc/nginx/conf.d/erp-common.conf.before /etc/nginx/snippets/erp-proxy.conf.before; CHANGED=no
  systemctl enable -q nginx; systemctl reload-or-restart nginx; sleep 2 # until the new worker processes answer
}

# leads_here <address>: a word written into the folder for proofs must come back over the address, asked for as Let's Encrypt will ask.
leads_here() {
  local word file got; word="$(openssl rand -hex 16)"; file="$WEB/$ACME_PATH/erp-$word"; echo "$word" > "$file"
  got="$(curl -s -m 10 --noproxy '*' "http://$1/$ACME_PATH/erp-$word" | head -c 64 || true)"; rm -f "$file"; [ "$got" = "$word" ]
}
missing() { echo "$1|$2" >> "$NOTES/$I.missing.new"; echo "   no https yet for $1: $2"; }
certificate() { # address: asks for one, unless it was refused lately
  local h="$1" note="$NOTES/$I/$1" tries=0 next=0 wait server=()
  [ -z "$(own_certificate "$h")" ] || return 0
  [ -n "$EMAIL" ] || { missing "$h" "no certificate; give --email, and one is fetched from Let's Encrypt"; return 0; }
  leads_here "$h" || { missing "$h" "the name does not lead to this machine yet (DNS)"; return 0; }
  [ ! -f "$note" ] || read -r tries next < "$note"
  [ "$(date +%s)" -ge "$next" ] || { missing "$h" "Let's Encrypt refused it $tries time(s); next attempt after $(date -u -d "@$next" +'%F %H:%M') UTC (/var/log/letsencrypt/letsencrypt.log)"; return 0; }
  [ "$ASKED" -lt 5 ] || { missing "$h" "five were asked for in this run; the next run goes on"; return 0; }
  ASKED=$((ASKED + 1)); [ -z "$ACME" ] || server=(--server "$ACME")
  if certbot certonly --non-interactive --agree-tos --no-eff-email -m "$EMAIL" "${server[@]}" --webroot -w "$WEB" --cert-name "erp-$I-$h" -d "$h" > "$NOTES/last-certbot.log" 2>&1; then
    rm -f "$note"; echo "   certificate made for $h"
  else
    tries=$((tries + 1)); wait=$((tries >= 4 ? 86400 : tries * tries * 3600)); echo "$tries $(($(date +%s) + wait))" > "$note"
    missing "$h" "Let's Encrypt refused it: $({ grep -iE 'detail:' "$NOTES/last-certbot.log" || grep -vE '^$|Saving debug|unexpected error|Ask for help' "$NOTES/last-certbot.log"; } | sed -n 1p | cut -c1-200)"
  fi
}

one() { # the installation $I
  local other h conf="/etc/erp/$I/proxy.env" have wanted
  CONSOLE_ALLOW="" CUSTOMERS_ALLOW=all EMAIL="" ACME="" CERTS=() KEYS=(); [ ! -f "$conf" ] || . "$conf"
  CONSOLE="$(console_of "$I")"; PORT="$(instance_ports "$(instance_value "$I" ASPNETCORE_URLS)" | head -1)"; FILE="/etc/nginx/sites-available/erp-$I.conf"
  local others=" "; for other in $(instance_list); do others="$others$(console_of "$other") "; done
  # An address stands in one installation only. Production comes first; between two of the same kind, whoever has it keeps it.
  for other in $(instance_list); do
    [ "$other" != "$I" ] && [ "$other" != - ] || continue
    if [ "$(kind "$other")" = production ] && [ "$(kind "$I")" != production ]; then others="$others$(names_of "$other" | tr '\n' ' ') " || fail "the control database of $other does not answer; nothing was changed for $I"
    elif [ "$(kind "$other")" = "$(kind "$I")" ]; then others="$others$(sed -n 's/^  server_name \(.*\);/\1/p' "/etc/nginx/sites-available/erp-$other.conf" 2>/dev/null | tr '\n' ' ') "; fi
  done
  wanted="$(names_of "$I")" || fail "the control database of $I does not answer; nothing was changed"
  mkdir -p "$NOTES/$I"; : > "$NOTES/$I.missing.new"; NAMES=()
  while read -r h; do
    [ -n "$h" ] || continue
    if ! [[ "$h" =~ $HOST_RULE ]] || [ "${#h}" -gt 200 ]; then missing "$(printf %q "$h" | cut -c1-80)" "this is no address nginx could serve"
    elif [[ "$others" == *" $h "* ]]; then missing "$h" "another installation of this machine has this address"
    else NAMES+=("$h"); fi
  done <<< "$wanted"
  write_site; ASKED=0
  for h in "$CONSOLE" "${NAMES[@]}"; do certificate "$h"; done
  write_site
  # Certificates of addresses that are gone: their renewal would fail for ever. An empty list proves nothing and deletes nothing.
  if [ "${#NAMES[@]}" -gt 0 ]; then
    for have in "$LE/erp-$I-"*; do
      [ -d "$have" ] || continue; h="${have#"$LE/erp-$I-"}"
      [[ " $CONSOLE ${NAMES[*]} " == *" $h "* ]] || { certbot delete --non-interactive --cert-name "erp-$I-$h" > /dev/null 2>&1 && echo "   certificate of $h deleted: the address is no longer served"; }
    done
  fi
  mv "$NOTES/$I.missing.new" "$NOTES/$I.missing"
  for h in "$CONSOLE" "${NAMES[@]}"; do [ -z "$(own_certificate "$h")" ] || echo "   https is open for $h"; done
}

if [ "$AUTO" = yes ]; then
  bad=0; shared
  for want in production test; do
    for name in $(instance_list); do
      [ "$name" != - ] && [ "$(kind "$name")" = "$want" ] && [ -f "/etc/erp/$name/proxy.env" ] || continue
      [ "$(systemctl is-enabled "erp-api-$name" 2>/dev/null)" != disabled ] || continue # switched off on purpose
      echo "$name"; set +e; (set -e; I="$name"; one); [ $? = 0 ] || bad=1; set -e
    done
  done
  date +%s > "$NOTES/last" # the run came to its end; what went wrong in it systemd knows
  exit "$bad"
fi
[ "$I" != - ] && instance_exists "$I" || fail "there is no installation '$I' on this machine"
# What was said this time goes over what was said before.
CONSOLE_ALLOW="" CUSTOMERS_ALLOW=all EMAIL="" ACME="" CERTS=() KEYS=()
[ ! -f "/etc/erp/$I/proxy.env" ] || . "/etc/erp/$I/proxy.env"
CONSOLE_ALLOW="${NEW_CALLOW:-$CONSOLE_ALLOW}" CUSTOMERS_ALLOW="${NEW_UALLOW:-$CUSTOMERS_ALLOW}" EMAIL="${NEW_MAIL:-$EMAIL}" ACME="${NEW_ACME:-$ACME}"
[ "${#NEW_CERTS[@]}" = "${#NEW_KEYS[@]}" ] || fail "every --cert has its --key"
if [ "${#NEW_CERTS[@]}" -gt 0 ]; then CERTS=("${NEW_CERTS[@]}") KEYS=("${NEW_KEYS[@]}"); fi
[ -n "$CONSOLE_ALLOW" ] || fail "--console-allow: the addresses that may open the console, or none"
for a in ${CONSOLE_ALLOW//,/ } ${CUSTOMERS_ALLOW//,/ }; do [ "$a" = none ] || [ "$a" = all ] || [[ "$a" =~ ^[0-9a-fA-F.:]+(/[0-9]{1,3})?$ ]] || fail "'$a' is not an address or a range"; done
[ "$CONSOLE_ALLOW" != all ] || fail "the console is never open to everybody"
[ -z "$EMAIL" ] || [[ "$EMAIL" =~ ^[^[:space:]@]+@[^[:space:]@]+$ ]] || fail "'$EMAIL' is not an e-mail address"
for n in "${!CERTS[@]}"; do
  for f in "${CERTS[$n]}" "${KEYS[$n]}"; do [[ "$f" =~ ^/[A-Za-z0-9._/-]+$ ]] && [ -s "$f" ] || fail "'$f' is not a file with its whole path (letters, digits, . _ - /)"; done
done
(umask 077; declare -p CONSOLE_ALLOW CUSTOMERS_ALLOW EMAIL ACME CERTS KEYS > "/etc/erp/$I/proxy.env")
shared; one; date +%s > "$NOTES/last"
# A new customer's address, or one of a customer's own that was added, opens without anybody's doing.
printf '%s\n' "[Unit]" "Description=ERP: addresses and certificates" "[Service]" "Type=oneshot" "TimeoutStartSec=20min" \
  "ExecStart=/bin/bash -c 'for u in $INSTANCE_UNITS/erp-api-*.service; do exec \"\$(dirname \"\$(sed -n s/^WorkingDirectory=//p \"\$\$u\")\")/deploy/server/proxy.sh\" --auto yes; done'" > "$INSTANCE_UNITS/erp-proxy.service"
printf '%s\n' "[Unit]" "Description=ERP: addresses and certificates" "[Timer]" "OnCalendar=*:0/15" "RandomizedDelaySec=60" "[Install]" "WantedBy=timers.target" > "$INSTANCE_UNITS/erp-proxy.timer"
systemctl daemon-reload; systemctl enable -q --now erp-proxy.timer
