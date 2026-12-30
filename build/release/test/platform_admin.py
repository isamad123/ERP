#!/usr/bin/env python3
"""Test helper of the install test (slice S1.53b): plays the person who activates the first platform admin.

  platform_admin.py activate --url http://127.0.0.1:5080 --host <console host> --token <activation token> --password <new password> --state <file>
  platform_admin.py code --state <file>      prints a current authenticator code never used before (waits for the next 30-second step)
  platform_admin.py invite --url ... --host ... --state <admin file> --email <e> --role <role>   the admin invites a platform person (console API)
  platform_admin.py link --mails <folder> --to <e>   prints the activation token of the newest e-mail to <e> (from smtp_sink.py)
  platform_admin.py approve --url ... --host ... --state <admin file> --email <e> --password <p> --kind <kind>   the admin signs in and approves the
                                                       waiting request of that kind (S1.76d: the start of a fleet run)
  platform_admin.py backup --url ... --host ... --state <file> --email <e> --password <p> --to <customer code>   signs in and backs a customer up in the
                                                       console, waiting for its end (X2: a customer action through the console's own login)
  platform_admin.py signin --url ... --host ... --state <file> --email <e> --password <p>   signs in with password and authenticator (CR-229: after a rebuild)

The authenticator secret is kept only in the state file of the test (mode 600). Standard library only. Never used on a real installation:
a real admin activates in the console with their own authenticator app.
"""
import argparse
import base64
import email
import email.policy
import glob
import re
import hashlib
import hmac
import json
import os
import struct
import sys
import time
import urllib.parse
import urllib.request


def post(url, host, path, body, token=None):
    headers = {"Host": host, "Content-Type": "application/json"}
    if token:
        headers["Authorization"] = "Bearer " + token
    request = urllib.request.Request(url + path, data=json.dumps(body).encode(), method="POST", headers=headers)
    with urllib.request.urlopen(request, timeout=30) as response:
        return json.loads(response.read() or b"{}")


def get(url, host, path, token):
    request = urllib.request.Request(url + path, headers={"Host": host, "Authorization": "Bearer " + token})
    with urllib.request.urlopen(request, timeout=30) as response:
        return json.loads(response.read() or b"{}")


def totp(secret_b32, step):
    key = base64.b32decode(secret_b32.upper() + "=" * (-len(secret_b32) % 8))
    digest = hmac.new(key, struct.pack(">Q", step), hashlib.sha1).digest()
    offset = digest[-1] & 0x0F
    value = struct.unpack(">I", digest[offset:offset + 4])[0] & 0x7FFFFFFF
    return f"{value % 1_000_000:06d}"


def fresh_step(state):
    step = int(time.time()) // 30
    while step <= state.get("last_step", -1):
        time.sleep(1)
        step = int(time.time()) // 30
    state["last_step"] = step
    return step


def save(path, state):
    with open(path, "w", encoding="utf-8") as f:
        json.dump(state, f)
    os.chmod(path, 0o600)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("action", choices=["activate", "code", "invite", "link", "approve", "signin", "backup"])
    parser.add_argument("--email")
    parser.add_argument("--role")
    parser.add_argument("--kind")
    parser.add_argument("--mails")
    parser.add_argument("--to")
    parser.add_argument("--url")
    parser.add_argument("--host")
    parser.add_argument("--token")
    parser.add_argument("--password")
    parser.add_argument("--state")
    a = parser.parse_args()
    if a.action == "activate":
        start = post(a.url, a.host, "/api/platform/auth/activation", {"token": a.token})
        state = {"secret": start["secret"]}
        code = totp(state["secret"], fresh_step(state))
        done = post(a.url, a.host, "/api/platform/auth/activation/complete",
                    {"token": a.token, "newPassword": a.password, "deviceId": start["deviceId"], "code": code})
        if "accessToken" not in done:
            print("activation failed: " + json.dumps(done), file=sys.stderr)
            return 1
        state["accessToken"] = done["accessToken"]
        save(a.state, state)
        print("platform person activated")
        return 0
    if a.action == "link":
        for _ in range(60):
            for path in sorted(glob.glob(os.path.join(a.mails, "*.eml")), reverse=True):
                with open(path, encoding="utf-8") as f:
                    message = email.message_from_string(f.read(), policy=email.policy.default)
                if a.to.lower() not in str(message.get("To", "")).lower():
                    continue
                body = message.get_body(preferencelist=("plain", "html"))
                found = re.search(r"/activate\?token=([^\s\"<]+)", body.get_content() if body else "")
                if found:
                    print(urllib.parse.unquote(found.group(1)))
                    return 0
            time.sleep(2)
        print("no activation e-mail to " + a.to, file=sys.stderr)
        return 1
    with open(a.state, encoding="utf-8") as f:
        state = json.load(f)
    if a.action == "invite":
        answer = post(a.url, a.host, "/api/platform/users", {"email": a.email, "displayName": "Install test " + a.role, "role": a.role}, state["accessToken"])
        print("invited: " + json.dumps({k: answer.get(k) for k in ("linkSent", "requestId")}))
        return 0 if answer.get("linkSent") else 1
    if a.action == "approve":
        first = post(a.url, a.host, "/api/platform/auth/sign-in", {"email": a.email, "password": a.password})
        signed = post(a.url, a.host, "/api/platform/auth/mfa", {"challengeToken": first["challengeToken"], "code": totp(state["secret"], fresh_step(state))})
        save(a.state, state)
        waiting = get(a.url, a.host, "/api/platform/requests?view=open", signed["accessToken"])
        found = [r for r in waiting if r.get("kind") == a.kind]
        if len(found) != 1:
            print(f"{len(found)} waiting requests of kind {a.kind}, expected 1", file=sys.stderr)
            return 1
        post(a.url, a.host, f"/api/platform/requests/{found[0]['id']}/approve", {"note": "rehearsal"}, signed["accessToken"])
        print("approved: " + a.kind)
        return 0
    if a.action == "backup":
        first = post(a.url, a.host, "/api/platform/auth/sign-in", {"email": a.email, "password": a.password})
        signed = post(a.url, a.host, "/api/platform/auth/mfa", {"challengeToken": first["challengeToken"], "code": totp(state["secret"], fresh_step(state))})
        save(a.state, state)
        path = f"/api/platform/customers/{a.to}/backup"
        post(a.url, a.host, path, {}, signed["accessToken"])
        for _ in range(90):
            now = get(a.url, a.host, path, signed["accessToken"])
            if now["status"] != "running":
                print("backup in the console: " + now["status"])
                return 0 if now["status"] == "succeeded" else 1
            time.sleep(1)
        print("the backup did not end", file=sys.stderr)
        return 1
    if a.action == "signin":
        first = post(a.url, a.host, "/api/platform/auth/sign-in", {"email": a.email, "password": a.password})
        signed = post(a.url, a.host, "/api/platform/auth/mfa", {"challengeToken": first["challengeToken"], "code": totp(state["secret"], fresh_step(state))})
        save(a.state, state)
        return 0 if signed.get("accessToken") else 1
    code = totp(state["secret"], fresh_step(state))
    save(a.state, state)
    print(code)
    return 0


if __name__ == "__main__":
    sys.exit(main())
