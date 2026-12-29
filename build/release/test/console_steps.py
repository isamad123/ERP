#!/usr/bin/env python3
"""Test helper of the install test (part G31, R-3469): the console's work with a customer, on an installed system, as four people do it.

What the console's own tests cannot show: here the hosts run from the release, with the logins, keys, migrations and folders the installer gave them.
  1. one administrator invites a licensing person; they cannot approve that themselves; the second administrator does;
  2. the licensing person asks for a changed licence, it is approved, signed with the shipped `entitlement sign`, and applied;
  3. the customer is suspended and works again, each asked by the provisioning person and approved by an administrator;
  4. a masked test copy is made, retired, and made again under the same name (install-test.sh retires that one with the operator command).
Standard library only. Never used on a real installation.
"""
import argparse
import json
import subprocess
import sys
import time
import urllib.error
import urllib.request

import platform_admin as people


def main():
    parser = argparse.ArgumentParser()
    for name in ("url", "console", "customer-host", "code", "mails", "work", "migrator", "key-id", "private-key"):
        parser.add_argument("--" + name, required=True)
    a = parser.parse_args()

    def call(method, path, token, body=None):
        request = urllib.request.Request(a.url + path, method=method, data=None if body is None else json.dumps(body).encode(),
                                         headers={"Host": a.console, "Content-Type": "application/json", "Authorization": "Bearer " + token})
        try:
            with urllib.request.urlopen(request, timeout=120) as response:
                return response.status, json.loads(response.read() or b"{}")
        except urllib.error.HTTPError as error:
            text = error.read().decode()
            return error.code, json.loads(text) if text.startswith("{") else {"text": text}

    def must(what, answer, *statuses):
        if answer[0] not in (statuses or (200, 201, 202, 204)):
            sys.exit(f"{what}: HTTP {answer[0]} {json.dumps(answer[1])[:600]}")
        print("  ok    " + what, flush=True)
        return answer[1]

    def sign_in(name, password):
        path = f"{a.work}/{name}.json"
        with open(path, encoding="utf-8") as f:
            state = json.load(f)
        first = people.post(a.url, a.console, "/api/platform/auth/sign-in", {"email": f"{name}@install.test", "password": password})
        signed = people.post(a.url, a.console, "/api/platform/auth/mfa", {"challengeToken": first["challengeToken"], "code": people.totp(state["secret"], people.fresh_step(state))})
        people.save(path, state)
        return signed["accessToken"]

    def answers(wanted):
        """Waits until the customer's pages are served or refused: without a session 401 or, while suspended, 403 (the sign-in page itself stays open). The hosts look again every 30 seconds."""
        for _ in range(60):
            try:
                urllib.request.urlopen(urllib.request.Request(a.url + "/api/org/companies", headers={"Host": a.customer_host}), timeout=30).close()
                status = 200
            except urllib.error.HTTPError as error:
                status = error.code
            if status == (401 if wanted else 403):
                return True
            time.sleep(1)
        return False

    admin, second, provisioning = sign_in("admin", "Install-Test-2026!"), sign_in("admin2", "Install-Test2-2026!"), sign_in("prov", "Install-Prov-2026!")

    asked = must("one administrator invites a licensing person", call("POST", "/api/platform/users", admin, {"email": "lic@install.test", "displayName": "Install test licensing", "role": "licensing"}))
    must("they cannot approve it themselves", call("POST", f"/api/platform/requests/{asked['requestId']}/approve", admin, {}), 400, 403, 409, 422)
    must("the second administrator approves it", call("POST", f"/api/platform/requests/{asked['requestId']}/approve", second, {}))
    token = subprocess.run([sys.executable, people.__file__, "link", "--mails", a.mails, "--to", "lic@install.test"], check=True, capture_output=True, text=True).stdout.strip()
    subprocess.run([sys.executable, people.__file__, "activate", "--url", a.url, "--host", a.console, "--token=" + token, "--password", "Install-Lic-2026!", "--state", a.work + "/lic.json"], check=True, stdout=subprocess.DEVNULL)
    licensing = sign_in("lic", "Install-Lic-2026!")

    change = {"addons": ["platform.environments"], "limits": {"users.named": 77}, "reason": "install test"}
    asked = must("a changed licence is asked for", call("POST", f"/api/platform/customers/{a.code}/entitlement-changes", licensing, change))["request"]
    must("an administrator approves it", call("POST", f"/api/platform/requests/{asked['id']}/approve", admin, {}))
    payload = must("the approved text is read", call("GET", f"/api/platform/requests/{asked['id']}", licensing))["payload"]
    with open(a.work + "/change.json", "w", encoding="utf-8") as f:
        json.dump(payload, f, indent=2)
    subprocess.run(["dotnet", a.migrator, "entitlement", "sign", "--payload", a.work + "/change.json", "--key-id", a.key_id, "--private-key", a.private_key, "--out", a.work + "/change.signed.json"],
                   check=True, stdout=subprocess.DEVNULL)
    with open(a.work + "/change.signed.json", encoding="utf-8") as f:
        signed = f.read()
    applied = must("the file signed with the shipped command is applied", call("POST", f"/api/platform/requests/{asked['id']}/apply", licensing, {"signedEntitlement": signed}))
    if applied.get("status") != "applied":
        sys.exit("the licence change is " + str(applied.get("status")))

    for step, wanted in (("suspend", False), ("resume", True)):
        asked = must(f"the customer: {step} is asked for", call("POST", f"/api/platform/customers/{a.code}/{step}-request", provisioning, {"reason": "install test"}))
        must("an administrator approves it", call("POST", f"/api/platform/requests/{asked.get('id') or asked['request']['id']}/approve", second, {}))
        if not answers(wanted):
            sys.exit(f"after {step} the customer's pages are " + ("still refused" if wanted else "still served"))
        print("  ok    the customer's pages are " + ("served again" if wanted else "refused"), flush=True)

    for attempt in ("a test copy is asked for", "the same test copy is asked for again"):
        must(attempt, call("POST", f"/api/platform/customers/{a.code}/environments", provisioning, {"kind": "uat", "adminEmail": "copy.admin@install.test"}))
        for _ in range(300):
            state = must_quiet(call("GET", f"/api/platform/customers/{a.code}/environments/uat/progress", provisioning))
            if state.get("status") != "running":
                break
            time.sleep(2)
        if state.get("status") != "succeeded":
            sys.exit("the test copy: " + json.dumps(state)[:1500])
        copy = next(c for c in rows(must_quiet(call("GET", "/api/platform/environments", provisioning))) if c["status"] == "ready" and c["envType"] == "uat")
        if not copy["maskedAt"]:
            sys.exit("the copy is not masked")
        print(f"  ok    the copy {copy['code']} is made and masked", flush=True)
        if attempt.endswith("again"):
            break
        must("it is retired", call("POST", f"/api/platform/environments/{copy['code']}/retire", provisioning, {"reason": "install test"}))
    return 0


def must_quiet(answer):
    if answer[0] != 200:
        sys.exit(f"HTTP {answer[0]} {json.dumps(answer[1])[:600]}")
    return answer[1]


def rows(answer):
    return answer["items"] if isinstance(answer, dict) else answer


if __name__ == "__main__":
    sys.exit(main())
