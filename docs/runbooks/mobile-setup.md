# Setting up phones for a company (slice S1.65b; R-622, R-850 to R-865)

The Android app talks to exactly one company host. It learns that host once, in one of four ways, and keeps it until its data is wiped.

## 1. Company code (store build)
The person types the company code. The app asks the vendor's setup host `GET https://<setup host>/api/public/tenant-endpoint?code=<code>` and gets the company's
host name, or one fixed "not found" answer for any code that gives nothing (unknown, suspended, being made or leaving: never told apart).

Operator settings (API host):
- `Platform:HostNames`: add the setup host name (for example `setup.<vendor domain>`); the lookup answers only there.
- `Platform:EndpointLookup:PerAddressPerMinute` (default 10; an IPv6 caller is counted by its /64) and `Platform:EndpointLookup:PerMinute` (default 600), per API host.
- The build: `mobile/apps/app/app.json` `expo.extra.endpointLookupHost` is set to the setup host at release time (empty in the repository; with it empty the
  app offers no code lookup, R-865).

Only a customer's production database is found; a UAT or sandbox copy is set up by QR code or managed configuration (R-851).

## 2. QR code
The text of the code is exactly `erp-setup:1;host=<host>` or `erp-setup:1;code=<code>`. Nothing else is accepted (a link printed on a sticker could send the
phone anywhere). The person taps "Scan the setup code" and takes a photo; the app reads the code from the photo. The administrator's screen that shows the code is **not built** (it is not in S1.65c's list, R-921);
any QR generator can print the text above.

## 3. Managed configuration (Android Enterprise)
In the device management console, set the app's restrictions:

| Key | Type | Meaning |
| --- | --- | --- |
| `tenant_host` | string | The company's host name (HTTPS only). Wins over `tenant_code`. |
| `tenant_code` | string | The company code, looked up as in section 1, when no host is set. |

A set value locks the endpoint: the person cannot type or change it. A value that fails the checks is ignored and the screen says the company's settings
could not be used. Pushing a **different** host later makes the app wipe the old company's data before it connects to the new one.

## 4. Typed address
A host name such as `hr.example.com` (or `https://hr.example.com`, a port is allowed). Refused: plain `http`, IP addresses, `localhost`, single names
without a dot, a user name or password, a path.

## After setup
- The host is shown on the sign-in screen. "Use another company" erases all of this company's data on the phone first (not offered on a managed phone).
- Sign-in uses the company's own rules: identifier, password, second factor (authenticator or e-mailed code, recovery code). A second factor that must be set
  up first, and "forgot password", open the company's web pages.
- New phones: trusted at once, or waiting for an administrator when the company's setting `iam.device.new_device` is `approval` (the app says so and asks
  again by itself). Administrators trust, block and revoke phones on the user record's Phones tab.
- Biometric unlock (`iam.mobile.biometric_unlock`: off, optional, required) and the inactivity lock (`iam.mobile.inactivity_lock_minutes`) come from the
  company's settings through the policy answer.
- Revoking a phone makes it erase the company's data at its next connection and confirm it; the Phones tab shows the confirmation.

## Behaviour worth knowing (S1.65b review, R-868)
- **Proxies in front of the setup host:** list them in `Network:TrustedProxies`, otherwise every phone counts as the proxy's one address for the lookup's
  per-address limit; turn off query-string logging for `/api/public/tenant-endpoint` at the proxy (the code is in the query; the application never logs it).
- **Sign-out from the lock screen** forgets the phone's tokens and erases the data at once and tells the server in the background (R-1802). Without a connection, or when the phone unlocks by fingerprint or
  face, the server is not told and the session ends by its own idle or absolute time; the same holds for a host change pushed by device management. To end it now, revoke or sign the phone out on the user's Phones tab.
- **A password unlock is a step-up:** it also opens the functions that ask for one (payslip view, reveals) for `iam.step_up.minutes`; wrong passwords count towards
  the account lockout.

## Two people on one phone (R-1802)
Signing out anywhere erases the company's data on the phone, also what was not sent yet; the app asks first. When a session ends by itself the data waits for the same person; if somebody else signs in
on that phone it is erased first, and their session opens only when that succeeded. If the app is closed in the middle, it finishes the erase at the next start. Alerts of the person who left are taken away.
