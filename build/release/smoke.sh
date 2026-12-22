#!/usr/bin/env bash
# Smoke suite of an installed release (slice S1.53b, Build item 8): asks the running API host what a person and an operator would see first.
#
#   deploy/smoke.sh --url http://127.0.0.1:5080 --console <console host> [--customer <customer host>]
#
# Checks: health; security headers; the API version rule (NFR-15); the console page only on the console host; and, with a customer, the customer's
# public branding, its sign-in page (the web application) and that an unknown host is answered 404. Exit code 0 = every check passed.
set -uo pipefail

URL="" CONSOLE="" CUSTOMER=""
while [ $# -gt 0 ]; do
  case "$1" in
    --url) URL="$2"; shift 2 ;;
    --console) CONSOLE="$2"; shift 2 ;;
    --customer) CUSTOMER="$2"; shift 2 ;;
    *) echo "unknown option $1" >&2; exit 1 ;;
  esac
done
[ -n "$URL" ] && [ -n "$CONSOLE" ] || { echo "usage: $0 --url <api url> --console <console host> [--customer <host>]" >&2; exit 1; }

failures=0
check() { # name, expected, actual
  if [ "$2" = "$3" ]; then echo "  ok    $1"; else echo "  FAIL  $1 (expected $2, got $3)"; failures=$((failures + 1)); fi
}
status() { curl -s -o /dev/null -w '%{http_code}' "$@"; }
header() { # host, path, header name
  curl -s -D - -o /dev/null -H "Host: $1" "$URL$2" | tr -d '\r' | awk -v h="$(echo "$3" | tr '[:upper:]' '[:lower:]')" -F': ' 'tolower($1) == h { print $2 }'
}

echo "smoke suite against $URL"
check "health answers 200" 200 "$(status "$URL/health")"
check "an unknown host gets 404 without a database query" 404 "$(status -H 'Host: nobody.invalid' "$URL/api/kernel/branding")"
check "the console page is served on the console host" 200 "$(status -H "Host: $CONSOLE" "$URL/platform.html")"
check "the console refuses an unsigned caller" 401 "$(status -H "Host: $CONSOLE" "$URL/api/platform/me")"
check "content security policy on every answer" "default-src 'self'" "$(header "$CONSOLE" /platform.html Content-Security-Policy | cut -d';' -f1)"
check "frames refused" DENY "$(header "$CONSOLE" /platform.html X-Frame-Options)"
check "API version named on an API answer (NFR-15)" 1 "$(header "$CONSOLE" /api/platform/me Api-Version)"
check "an API version the host does not serve is refused" 400 "$(status -H "Host: $CONSOLE" -H 'Api-Version: 2' "$URL/api/platform/me")"
if [ -n "$CUSTOMER" ]; then
  check "the customer's public branding" 200 "$(status -H "Host: $CUSTOMER" "$URL/api/kernel/branding")"
  check "the customer's sign-in page (web application)" 200 "$(status -H "Host: $CUSTOMER" "$URL/")"
  check "the anonymous-report page is a page of its own" 200 "$(status -H "Host: $CUSTOMER" "$URL/report")"
  check "the anonymous-report page is never indexed" "noindex, nofollow, noarchive" "$(header "$CUSTOMER" /report X-Robots-Tag)"
  check "the console page is never served on a customer host" 404 "$(status -H "Host: $CUSTOMER" "$URL/platform.html")"
  check "customer data needs a signed-in person" 401 "$(status -H "Host: $CUSTOMER" "$URL/api/kernel/me")"
  page="$(curl -s -H "Host: $CUSTOMER" "$URL/")"
  case "$page" in *'<div id="root"'*|*"<div id='root'"*|*'id="root"'*) check "the sign-in page is the product's" yes yes ;; *) check "the sign-in page is the product's" yes no ;; esac
fi
echo "$failures check(s) failed"
[ "$failures" -eq 0 ]
