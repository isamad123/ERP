#!/usr/bin/env bash
# The proxies the installer writes into api.env (S1.76b, review M2 and L6): run by CI (dotnet-checks) and by install-test.sh. Takes no arguments and touches nothing.
set -euo pipefail
. "$(cd "$(dirname "$0")/.." && pwd)/trusted-proxies.sh"
failed=0
check() { # what, ERP_API_URLS, ERP_TRUSTED_PROXIES, expected
  local got; got="$(trusted_proxies "$2" "$3")"
  if [ "$got" = "$4" ]; then echo "  ok    $1"; else echo "  FAIL  $1: '$got' instead of '$4'" >&2; failed=1; fi
}
OWN="127.0.0.1,::1"
check "no proxy named, the API listens only here: the machine's own proxy" "http://127.0.0.1:5080" "" "$OWN"
check "a load balancer named: the machine's own proxy as well"             "http://127.0.0.1:5080" "10.0.0.5" "10.0.0.5,$OWN"
check "several named, with blanks and a range"                              "http://localhost:5080" "10.0.0.5, 10.1.0.0/24" "10.0.0.5,10.1.0.0/24,$OWN"
check "its own address named by hand: not twice"                            "http://[::1]:5080/" "127.0.0.1" "$OWN"
check "an open listening address, one named: only that one"                 "http://0.0.0.0:5080" "10.0.0.5" "10.0.0.5"
check "an open listening address, none named: none (the installer warns)"   "http://0.0.0.0:5080" "" ""
check "two listening addresses, one of them open: none by itself"           "http://127.0.0.1:5080;http://10.0.0.9:5080" "" ""
exit "$failed"
