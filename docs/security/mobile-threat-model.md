# Mobile app threat model (first version slice S1.65b item 11; reviewed and amended by S1.76b)

Scope: the Android app's setup, sign-in, device registration, session storage, lock, policy and wipe (S1.65b), and the one server endpoint it added (the
company-code lookup). The server side of devices, sessions and sync is S1.61 (`docs/handoff/2026-12-13-S1.61a.md`, `-S1.61b.md`); the offline store and
outbox are S1.65c. Rulings are R-850 to R-865 in `docs/registers/risks-and-changes.md`. This is a coding session's model, not the penetration test or the
mobile security review of MSEC-16 (S1.76), which must challenge it.

## Assets
1. The person's password and second-factor codes (typed on the phone).
2. Session tokens: the access token (minutes) and the refresh token (rotates on every use; a reused one ends the session, S1.05).
3. The company's data on the phone (from S1.65c: the encrypted database and files).
4. The phone's registration (installation identifier, trust state) and the server's view of it.
5. Which companies are customers (the lookup must not list or confirm inactive ones).

## Trust boundaries
Phone ↔ the company's host (HTTPS, one fixed host); phone ↔ the vendor's control-plane host (company-code lookup only); app ↔ Android (Keystore, biometric
prompt, file system); company's device management ↔ app (managed configuration).

## Threats and controls

| # | Threat | Control (where) | Residual / open |
| --- | --- | --- | --- |
| T1 | A person is tricked into pointing the app at a look-alike server that collects passwords | Host only from the vendor's lookup, a scanned `erp-setup:1;…` code, managed configuration or a typed name that passes `checkHost` (HTTPS only, no IP, no localhost, no credentials or path); the host is shown on the sign-in screen; changing it wipes first (`setup.ts`, `controller.ts`; R-852 to R-854) | A typed look-alike DNS name with a valid public certificate is still accepted: the person must read the host shown. Pinning (R-855) would not help against a different host |
| T2 | Network attacker reads or changes traffic | HTTPS only; network security configuration: no plain text, system CAs only (user-installed CAs not trusted) (`plugins/erp-security.js`) | No certificate pinning (accepted by the product owner, R-2313) |
| T3 | The server, a proxy or an attacker redirects a sign-in so the password or token is re-sent elsewhere | The app's HTTP client follows no redirect (`ErpSecurityPackage.kt`); the client layer refuses every 3xx answer (`client.ts`, `setup.ts`); the transport refuses a path naming another host (`fetchTransport.ts`) | — |
| T4 | Tokens are read from storage of a lost, rooted or backed-up phone | Access token in memory only; refresh token in the Keystore-backed secure store; with biometric unlock it is also sealed (AES-256-GCM) under a key only the biometric prompt releases; `allowBackup` false, and on Android 12 and later rules that leave every file of the app out of the cloud backup and of the copy to a new phone, checked in the merged manifest and the rules file after every build (`vault.ts`, `crypto.ts`, `erp_no_transfer.xml`; R-856, R-1803) | Without biometric unlock a rooted phone running the app's process can read the refresh token from the Keystore-backed store; the server's idle and absolute lifetimes and revoke limit the damage |
| T5 | Tokens, passwords or codes leak into logs, crash reports, screenshots or the clipboard | No console output (lint rule); no third-party crash reporting; tokens never returned to screens (`SignInStep`); password and code fields are cleared after sending and hide the copy menu; FLAG_SECURE on every screen with company data (`screens.tsx`, `controller.ts`; R-861); unit test over every error surface (`session.test.ts`) | Android's own keyboard may learn typed text unless it honours the password field type |
| T6 | Someone picks up an unlocked phone | Inactivity lock from the policy on every screen that holds a session (review M1); a cold start is always locked; a clock set back locks; unlock by biometric prompt or the password checked by the server (R-857) | A password unlock is a step-up and opens the gated functions for `iam.step_up.minutes` (R-868) |
| T7 | A revoked or lost phone keeps the company's data | The server refuses a revoked phone on every request with `wipe_required`; the app erases database, files and every key, then confirms; a failed erase step is retried at every start until it succeeds (review M3); an offline confirmation is retried with only that token kept (`wipe.ts`; R-862). One thing more stays: that a person took back their agreement to be recorded at work and the company has not heard it (ids and a notice number, no name; R-2276), or they would be recorded again | A phone that never connects again keeps its encrypted data; OFF-11's offline limit locks it (`offlineLocked`, a clock set back included, review M2) and S1.65c binds the database key to that rule |
| T8 | A rooted phone or an emulator is used to attack the API | Risk signals sent with every sign-in step and refresh; the server decides by setting (S1.61a; R-860) | Signals are the app's word: a repackaged app can lie. Attestation (MSEC-07) is later |
| T9 | Probing the lookup to list customers or to tell suspended ones apart | One fixed answer for unknown, inactive and malformed codes, one query for every well-formed code, per-address (IPv6 /64) and per-host limits, no logging of the code (R-850) | Limits are per API host in memory (R-715 pattern): N hosts allow N times the global figure; behind unlisted proxies all phones share one address, and a front proxy may log the code (R-868) |
| T10 | Brute force of passwords from the app, or a few passwords on many accounts from one address | The server's lockout (S1.05), the phone rate limits (S1.61b), and since S1.76b the limit of failed sign-ins per address, which also holds for guesses sent at the same moment (R-1801, R-2319) | Accepted limits: the private review (R-2640). Every proxy on another machine must be named in `ERP_TRUSTED_PROXIES` and must set the caller's address itself (R-2311, R-2320) |
| T11 | Managed configuration pushed by a hostile device owner | Values pass the same host and code checks; the device owner already controls the phone | — |
| T12 | QR code decoding is abused (huge image, crafted data) | At most 4 megapixels decoded, memory limit 64 MB (`qr.ts`); only the documented text form is accepted | — |
| T13 | A second person signs in on a phone that holds the first person's data (a shared or handed-on phone) | The phone remembers whose data it holds and erases database, key and files before another person's session opens anything; every sign-out erases; a failed erase keeps the other person out; what the running app remembers goes with it. Asked at every sign-in and unlock; an erase cut short is finished at the next start; a late answer for the first person is dropped; their alerts end (`controller.ts` `takeOver`, `erase`, `bindApi`; `runtime.ts` `forget`; R-1802) | The first person's unsent actions are lost with it; the sign-out question says so. Without a connection, or behind a biometric lock, the server does not hear of the sign-out and the session ends by its own time |
| T14 | The app's files are copied to another phone (Android's own transfer or backup) | Excluded in the package (`erp_no_transfer.xml`, `allowBackup` false), checked after every build; the keys never leave the Keystore (R-1803) | — |
| T15 | Another app shows a look-alike screen inside this app's task, or calls its parts; a library brings a permission nobody asked for | Empty task affinity; only the first screen and four system-guarded parts are exported; permissions are a reviewed list; all checked in the built package (`mobile/scripts/permissions.mjs`, R-2310) | — |
| T16 | The app takes a position before the person was told why | No position while the company has published no notice, and none before the current notice is accepted (`attendance/controller.ts`, `tasks/controller.ts`; R-1805); the server refuses the punch as well | — |

## Answers of the S1.76 review
Pinning is not built, accepted by the product owner on 2026-12-26 (R-2313); no SMS codes (R-858): they are the weaker factor; `flag` is the right default for rooted phones; the 5-minute access token suits a phone, because every request of a phone is
checked against the registry. Device proofs: the private review, section 5. The phone's recording service of the work-time trails (S1.81e) is not in this model; its own document extends
`field-trails-threat-model.md`.
