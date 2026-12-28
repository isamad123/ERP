#!/usr/bin/env bash
# The addresses of ONE installation in nginx (CR-229, R-3213; docs/runbooks/single-server-ubuntu.md, step 7). Run as root after install.sh; running it again writes the file again.
#
#   deploy/server/proxy.sh --instance prod --customers hr.example.com[,hr.other.example] --console-allow 203.0.113.7[,198.51.100.0/24]|none [--customers-allow <addresses>]
#       [--app-cert <file> --app-key <file> --console-cert <file> --console-key <file>]     other certificates than Let's Encrypt's
#
# The console's address, the issuer and the API's port come from the installation itself. Without a certificate only port 80 is opened (for the proof Let's Encrypt asks for) and the command that
# gets one is printed; then run this again. The console answers only to the addresses in --console-allow and, always, through an SSH tunnel to this machine; "none" = only the tunnel.
# What it takes care of, because the product cannot: the caller's address is written by the proxy, never taken from the caller (R-2311); the strict-HTTPS header (the API sees plain HTTP);
# no log line holds a query (activation links carry a token), and calls of the anonymous-report page leave no line at all; no upload or download is put down on this machine's disk.
set -euo pipefail; umask 022
. "$(cd "$(dirname "$0")/.." && pwd)/instances.sh"
I="" CUSTOMERS="" CALLOW="" UALLOW="" AC="" AK="" OC="" OK=""
while [ $# -gt 0 ]; do
  [ $# -ge 2 ] || { echo "$1 needs a value" >&2; exit 1; }
  case "$1" in --instance) I="$2" ;; --customers) CUSTOMERS="$2" ;; --console-allow) CALLOW="$2" ;; --customers-allow) UALLOW="$2" ;; --app-cert) AC="$2" ;; --app-key) AK="$2" ;;
    --console-cert) OC="$2" ;; --console-key) OK="$2" ;; *) echo "unknown option $1" >&2; exit 1 ;; esac
  shift 2
done
fail() { echo "stopped: $*" >&2; exit 2; }
[ "$(id -u)" = 0 ] || fail "run it as root"
instance_exists "$I" || fail "there is no installation '$I' on this machine"
[ -n "$CALLOW" ] || fail "--console-allow: the addresses that may open the console, or none"
CONSOLE="$(instance_value "$I" Platform__HostNames)"; PORT="$(instance_ports "$(instance_value "$I" ASPNETCORE_URLS)" | head -1)"
host='^[a-z0-9]([a-z0-9.-]*[a-z0-9])?$'
for h in ${CUSTOMERS//,/ } "$CONSOLE"; do [[ "$h" =~ $host ]] || fail "'$h' is not an address"; [ "$h" != "$CONSOLE" ] || [ "$CUSTOMERS" = "${CUSTOMERS/$h/}" ] || fail "the console has an address of its own"; done
[ -n "$CUSTOMERS" ] || fail "--customers names at least one address"
for a in ${CALLOW//,/ } ${UALLOW//,/ }; do [ "$a" = none ] || [[ "$a" =~ ^[0-9a-fA-F.:]+(/[0-9]{1,3})?$ ]] || fail "'$a' is not an address or a range"; done
AC="${AC:-/etc/letsencrypt/live/erp-$I-app/fullchain.pem}" AK="${AK:-/etc/letsencrypt/live/erp-$I-app/privkey.pem}"
OC="${OC:-/etc/letsencrypt/live/erp-$I-console/fullchain.pem}" OK="${OK:-/etc/letsencrypt/live/erp-$I-console/privkey.pem}"
SIX=""; [ ! -s /proc/net/if_inet6 ] || SIX=yes
listen() { echo "  listen $1;"; [ -z "$SIX" ] || echo "  listen [::]:$1;"; }

install -d -m 755 /var/www/erp-acme
rm -f /etc/nginx/sites-enabled/default
{ echo "# Shared by the installations of this machine (deploy/server/proxy.sh)."
  echo "server_tokens off;"
  echo "map \$uri \$erp_uri { ~^/api/public/careers/offers/ /api/public/careers/offers/-; default \$uri; }"
  echo "log_format erp '\$remote_addr [\$time_iso8601] \$host \"\$request_method \$erp_uri\" \$status \$body_bytes_sent \$request_time';"
  echo "ssl_protocols TLSv1.2 TLSv1.3; ssl_session_cache shared:erp:10m; ssl_session_tickets off;"
  echo "# An address nobody configured gets no answer and no certificate."
  echo "server {"; listen "80 default_server"; echo "  server_name _; access_log off;"; echo "  return 444;"; echo "}"
  echo "server {"; listen "443 ssl http2 default_server"; echo "  server_name _; ssl_reject_handshake on;"; echo "}"; } > /etc/nginx/conf.d/erp-common.conf
sed -i -E 's/^(\s*)ssl_protocols /\1# ssl_protocols /' /etc/nginx/nginx.conf # Ubuntu's line allows TLS 1.0; ours is in erp-common.conf
cat > /etc/nginx/snippets/erp-proxy.conf <<'C'
# How every request goes to an API of this machine (deploy/server/proxy.sh).
proxy_http_version 1.1;
proxy_set_header Connection "";
proxy_set_header Host $host;
proxy_set_header X-Forwarded-For $remote_addr;
proxy_set_header X-Forwarded-Proto https;
proxy_set_header Forwarded "";
proxy_connect_timeout 5s;
proxy_send_timeout 300s;
proxy_read_timeout 300s;
# Salaries and documents pass through: nothing of them is written to this machine's disk by the proxy.
proxy_request_buffering off;
proxy_max_temp_file_size 0;
C
allow() { local a; [ "$1" = none ] || for a in ${1//,/ }; do echo "  allow $a;"; done; echo "  allow 127.0.0.1;"; [ -z "$SIX" ] || echo "  allow ::1;"; echo "  deny all;"; }
site() { # names, certificate, key, who may come ("" = everybody)
  echo "server {"; listen "443 ssl http2"; echo "  server_name $1;"
  echo "  ssl_certificate $2;"; echo "  ssl_certificate_key $3;"
  echo "  access_log /var/log/nginx/erp-$I.log erp;"; echo "  error_log /var/log/nginx/erp-$I-error.log crit;" # an ordinary error line would quote the whole request, tokens too
  echo "  add_header Strict-Transport-Security \"max-age=31536000\" always;"
  echo "  client_max_body_size 210m;"
  [ -z "$4" ] || allow "$4"
  echo "  location / { include snippets/erp-proxy.conf; proxy_pass http://erp_$I; }"
  echo "  # The anonymous-report page: the product keeps no address of the reporter, so the proxy keeps none either (docs/runbooks/employee-relations.md)."
  echo "  location ~ ^/(report|api/public/relations)(/|\$) { access_log off; error_log /dev/null crit; include snippets/erp-proxy.conf; proxy_pass http://erp_$I; }"
  echo "}"
}
have() { [ -s "$1" ] && [ -s "$2" ]; }
FILE="/etc/nginx/sites-available/erp-$I.conf"; [ ! -e "$FILE" ] || cp "$FILE" "$FILE.before"
{ echo "# Written by deploy/server/proxy.sh for the installation $I; change it there."
  echo "upstream erp_$I { server 127.0.0.1:$PORT; keepalive 16; }"
  echo "server {"; listen 80; echo "  server_name ${CUSTOMERS//,/ } $CONSOLE;"; echo "  access_log off;"
  echo "  location /.well-known/acme-challenge/ { root /var/www/erp-acme; }"; echo "  location / { return 301 https://\$host\$request_uri; }"; echo "}"
  if have "$AC" "$AK"; then site "${CUSTOMERS//,/ }" "$AC" "$AK" "$UALLOW"; fi
  if have "$OC" "$OK"; then site "$CONSOLE" "$OC" "$OK" "$CALLOW"; fi; } > "$FILE"
ln -sf "$FILE" "/etc/nginx/sites-enabled/erp-$I.conf"
if ! nginx -t 2> /tmp/erp-nginx-test; then
  cat /tmp/erp-nginx-test >&2; rm -f /tmp/erp-nginx-test
  if [ -e "$FILE.before" ]; then mv "$FILE.before" "$FILE"; else rm -f "$FILE" "/etc/nginx/sites-enabled/erp-$I.conf"; fi
  fail "nginx does not accept the file; the one before is back in place"
fi
rm -f /tmp/erp-nginx-test "$FILE.before"
mkdir -p /etc/letsencrypt/renewal-hooks/deploy; printf '#!/bin/sh\nsystemctl reload nginx\n' > /etc/letsencrypt/renewal-hooks/deploy/erp-nginx; chmod 755 /etc/letsencrypt/renewal-hooks/deploy/erp-nginx
systemctl enable -q nginx; systemctl reload-or-restart nginx; sleep 2 # until the new worker processes answer
missing=0
for pair in "app:$CUSTOMERS:$AC:$AK" "console:$CONSOLE:$OC:$OK"; do
  IFS=: read -r kind names cert key <<< "$pair"
  lacks=""; for h in ${names//,/ }; do [[ "$(openssl x509 -noout -checkhost "$h" -in "$cert" 2>/dev/null)" == *"does match"* ]] || lacks="$lacks $h"; done
  have "$cert" "$key" && [ -z "$lacks" ] && { echo "   https is open for $names"; continue; }
  missing=1; echo "   no certificate yet for$lacks. When the names point to this machine:"
  echo "   certbot certonly --expand --webroot -w /var/www/erp-acme --cert-name erp-$I-$kind -d ${names//,/ -d } --agree-tos --no-eff-email -m <your e-mail>"
done
[ "$missing" = 0 ] || echo "   and then this command again"
