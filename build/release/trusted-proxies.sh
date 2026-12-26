# Which proxies the API believes about the caller's address (S1.76b, R-2311; review M2 and L6). Sourced by install.sh; tested by test/trusted-proxies-test.sh.
#
# The limits per address (sign-in, careers, phones' setup) count by the address the proxy hands on in X-Forwarded-For. An API that listens only on this machine is called by the proxy on
# this machine, so that one is always trusted, also when others are named (a load balancer in front of it). Any proxy on another machine must be named, else all callers share its address
# and one attacker can close sign-in for everybody.

# trusted_proxies <ERP_API_URLS> <ERP_TRUSTED_PROXIES>: prints the list for Network__TrustedProxies, commas between, nothing twice.
trusted_proxies() {
  local urls="$1" named="${2// /}" own="" out="" p
  if [[ "$urls" =~ ^http://(127\.0\.0\.1|localhost|\[::1\])(:[0-9]+)?/?$ ]]; then own="127.0.0.1,::1"; fi
  local IFS=,
  for p in $named $own; do
    if [ -n "$p" ] && [[ ",$out," != *",$p,"* ]]; then out="${out:+$out,}$p"; fi
  done
  printf '%s' "$out"
}
