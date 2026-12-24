# Mobile security review, Release 1.1 (slice S1.76b; FR-HRM-MSEC-16, ROA-04)

Produced by Claude on 2026-12-23 from code, tests and the release package itself; to be signed off by the product owner. It challenges the first threat model
(`mobile-threat-model.md`) as that document asks, and does **not** replace the outside penetration test, whose brief is `release-1.1-pentest-brief.md`.
Method and severities: `release-1.0-review.md` and R-1800. Verdicts: **Pass**, **Pass, note** (a limit is written down), **Gap** (open, with its R number and owner), **N/A**.
Evidence: IT = `tests/Erp.IntegrationTests`, UT = `tests/Erp.UnitTests`, APP = `mobile/apps/app/src`, CL = `mobile/packages/api-client/src`, GATE = `mobile/scripts` (steps
of the CI parts `mobile-checks` and `mobile-build`). Tests named run on every pull request that touches their files unless marked manual.
Exit, own grievances and own assets on the phone (S1.71c) came to `main` during this review: every gate and the address check ran again with them; who may read what on the
server was judged by their own fresh review (`docs/reviews/S1.71-review.md`, part c) and is not repeated here.

## 1. In plain language
The phone app and its server side hold up well: customers stay apart, a lost phone is cut off at its next request, tokens and the database sit behind keys, pay and bank
details ask for a fresh password, and a position is taken only at a punch or a task step. This review found **one serious defect, now fixed**: on a phone used by two people,
the second person to sign in opened the first person's stored data, and work the first person had not sent yet went out under the second person's name (R-1802).
Two medium points are fixed as well: nothing slowed one address that tries a few passwords on very many accounts (R-1801), and Android 12 and later would have copied the
app's (encrypted) files to a new phone (R-1803). What stays open is small, and two points need a ruling by the product owner: certificate pinning is not built
(R-1805), and phone rules can be set per customer but not per company (R-1806).

## 2. Findings

| # | Severity | Finding | State |
| --- | --- | --- | --- |
| F1 | High | Another person signing in on the phone met the previous person's stored data and unsent actions; signing out on the lock screen erased nothing although the app says it does | Fixed, R-1802 |
| F2 | Medium | No limit on failed sign-ins per address (open since 1.0 as R-574; phones now sign in from the open internet) | Fixed, R-1801 |
| F3 | Medium | Android 12+ copies the app's files to a new phone although backup is off; only the secure store's own values were left out | Fixed, R-1803 |
| F4 | Low | On Android 8 to 10 another app could place its own look-alike screen inside this app's task | Fixed, R-1803 |
| F5 | Low | The spike's "technology check" could be opened in a released app before sign-in | Fixed, R-1803 |
| F6 | Low | The photograph of a setup code stayed in the app's cache | Fixed with F1 |
| F7 | Low | Known vulnerabilities of the Android libraries were never looked up (only the JavaScript packages) | Fixed: GATE `native-audit.mjs` |
| F8 | Low | OpenSSL 3.3.2 inside the encrypted database library is out of support; six advisories, none reachable | Accepted until 2027-03-31, R-1804 (dependency refresh) |
| F9 | Low | Certificate pinning is not built | Open, R-1805 (**product owner**) |
| F10 | Low | Phone and session policies have no company layer and mostly no role layer | Open, R-1806 (**product owner**) |
| F11 | Low | The release runbook told the owner to declare "no location" to the app store, and the app's privacy text left out that a punch takes one | Fixed, R-1808 |
| F12 | Low | Accepted limits: a copied access token works for up to 5 minutes; device rules hold for phone sessions only; risk signals are the app's word; some refusals before the password leave no event; limits per host | Accepted, R-1807 |
| F13 | Low | The first look at the real library list found four advisories in three old libraries that others bring in: `commons-io` 2.6, `gson` 2.8.6, `guava` 33.3.1 (denial of service and a limited path traversal, in functions the app does not call) | Fixed: raised to 2.14.0, 2.8.9 and 33.7.2 by `apps/app/plugins/fixed-libraries.js`, R-1804 |

No high or medium finding is open.

## 3. Every MSEC requirement

| Requirement | Verdict | Control and evidence |
| --- | --- | --- |
| **MSEC-01** TLS with certificate validation; pinning as an option | Pass for TLS; **Gap for pinning, R-1805** | HTTPS to one fixed host, system authorities only, no plain text, no redirect: `apps/app/plugins/erp-security.js`, `ErpSecurityPackage.kt`, `CL/fetchTransport.ts`. GATE `security.mjs` refuses a weaker rule, an own trust manager or host check, and followed redirects; `permissions.mjs` checks the built package. CL/session.test.ts :: "FR-HRM-MSEC-01: the transport never follows a redirect and the client refuses a 3xx answer"; APP/auth/controller.test.ts :: "FR-HRM-MSEC-01: an unsafe typed host is refused…"; IT/Mobile/TenantEndpointLookupTests.cs (2) |
| **MSEC-02** tokens and secrets in secure storage, none in files or logs | Pass | Access token in memory only; refresh token in the Keystore-backed store, sealed under a biometric key when that is on: APP/auth/vault.test.ts (5). GATE: only `auth/platform.ts` touches the secure store, session keys stand in one file, plain-storage libraries and native preferences are refused, no log call in TypeScript or Kotlin. CL/session.test.ts :: "FR-HRM-MSEC-02: no token or password appears in a log line, an error…". Server: IT/Devices/MobileSecurityTests.cs :: `FR_HRM_API_13_MSEC_02_S176b_no_token_password_installation_or_key_of_a_phone_reaches_a_log_line_at_any_level` (every line of every level). On a device: `device-spike.sh` reads the app's folder as root (manual) |
| **MSEC-03** encrypted database and files, keys in hardware where available | Pass after fixes F1, F3 | SQLCipher with a random 256-bit key kept in the Keystore-backed store: APP/offline/keeper.test.ts, APP/probes.test.ts :: "FR-HRM-OFF-02: an encrypted database answers to its key and refuses a wrong one". GATE: SQLCipher on, one place opens a database. One person's data: APP/auth/controller.test.ts :: "FR-HRM-MSEC-03, FR-HRM-OFF-12 (S1.76b)…" (4). The real file read without its key: `device-spike.sh` (manual, section 5) |
| **MSEC-04** registration, trust, expiry, revocation, remote sign-out, wipe, audited | Pass | IT/Devices/DeviceTests.cs (15, among them `FR_HRM_MOB_28_OFF_12_MSEC_04_revoke_refuses_every_request_at_once_sends_the_wipe_and_the_phone_confirms_it_once`); APP/auth/controller.test.ts :: "FR-HRM-MOB-28, FR-HRM-OFF-12: a revoked phone erases everything…", "FR-HRM-MOB-28 (review M3): an erase step that failed keeps the app on the wiped screen…"; APP/tasks/evidence.controller.test.ts :: "OFF-12, Build item 12: sign-out and wipe erase the database, and with it every file and position…"; audit under MSEC-13 |
| **MSEC-05** rooted devices as risk signals | Pass, note (Later in the register, built early) | IT/Devices/DeviceTests.cs :: `FR_HRM_MSEC_05_MSEC_06_risk_signals_are_recorded_and_routed_by_the_settings_never_trusted_alone`. The default `flag` (let in, shown to administrators) is right for 1.1: the check gives false alarms on some phones, and `block` is the customer's choice. The signal is the app's word (R-1807) |
| **MSEC-06** mock location | Pass, note (Later, built early) | As MSEC-05, and the mock flag of each fix judged by the server's policy: UT/Attendance/LocationCaptureUnitTests.cs |
| **MSEC-07** integrity, attestation | N/A | Later in the register (R-1807 (3)) |
| **MSEC-08** rate limits, abuse detection, authorization on every request | Pass after fix F2 | IT/Devices/MobileEndpointTests.cs: every address in the app's source is an endpoint of the isolation suite with a signed-in person and a named permission (exceptions: seven reviewed steps before a session, and sign-out); every mobile command is declared, none that approves or moves money works offline. IT/Devices/MobileSecurityTests.cs: another customer's host refuses the phone's access, refresh and wipe tokens; an altered or mixed device claim is refused; person and customer limits answer 429 with `Retry-After`; one address is stopped after its failures. IT/Sync/SyncTests.cs :: `FR_HRM_API_07_…` (phone limit). A copied refresh token on another phone ends the session: IT/Devices/DeviceTests.cs :: `FR_KRN_IAM_19_MOB_26_a_refresh_token_works_only_on_the_installation_it_was_issued_to`. Every endpoint crossed between customers: the tenant-isolation suite |
| **MSEC-09** sensitive values masked, reveal with step-up, logged | Pass | IT/Devices/DeviceTests.cs :: `FR_HRM_MOB_25_MOB_61_MOB_81_pending_phones_are_refused_trusted_functions_and_step_up_guards_payslips_and_bank_details`, `FR_HRM_MOB_61_MOB_81_every_reveal_and_payslip_route_asks_the_device_gate`; IT/Payslips/MyPayTests.cs; IT/SelfService/MyProfileTests.cs (masked account, logged reveal); APP/pay tests "MOB-81: amounts hide in the background…". The phone shows no other person's position |
| **MSEC-10** task switcher and screenshots | Pass, note (Later, built early) | FLAG_SECURE on company, pay and sensitive document screens: APP/pay and APP/files tests. Not a tenant setting |
| **MSEC-11** clipboard | Pass, note (Later) | Secure fields hide the copy menu; no clipboard library in the app |
| **MSEC-12** secure documents, removable on sign-out | Pass after fix F1 | APP/documents tests "MOB-72: only a non-sensitive file the company allows is kept…", "MOB-71: a file is handed to another app only where the company listed its type…"; a payslip file is never written ("MD-27…"); a grievance and an exit form are never kept on the phone and their screens cannot be photographed by the system (R-1744): APP/cases/exit-cases-assets.test.tsx; GATE keeps file writing and sharing in one file each |
| **MSEC-13** mobile events in the audit log | Pass, note (R-1807 (4)) | IT/Devices/MobileSecurityTests.cs :: `FR_HRM_MSEC_13_API_10_S176b_every_step_of_a_phones_life_is_a_security_event_with_the_correlation_id_the_phone_was_answered` (failure, sign-in, registration, step-up, copied token, block, refusal, trust, revoke, wipe). Punches are append-only rows with their receipt; task steps are history rows; views of positions: IT/Location/LocationEvidenceTests.cs :: `FR_HRM_ATT_73_S164c_the_evidence_of_one_punch_needs_the_evidence_permission_and_each_view_is_access_logged_with_the_punch`; push address registration and end: IT/Sync/SyncTests.cs :: `FR_KRN_NTF_08_…` |
| **MSEC-14** policies per tenant, entity and role | **Gap, R-1806** | Tenant settings `iam.device.*`, `iam.mobile.*`, `iam.step_up.*`, `itg.mobile.*`; role layer for the phone limit and the trust rule only; no company layer. The access-token lifetime (5 minutes) suits a phone: revoke does not wait for it, each request is checked |
| **MSEC-15** device management | Pass, note (Later, partly built) | Managed configuration of the host: APP/auth/controller.test.ts :: "FR-HRM-MSEC-15…"; runbook `mobile-setup.md` section 3 |
| **MSEC-16** penetration test and review | Review: this document. **Test: open, product owner** | `release-1.1-pentest-brief.md`; ROA-04 keeps the release from being declared ready before the report is in and its high and medium findings are closed or ruled on |
| **MSEC-17** licences and vulnerabilities of the app's dependencies | Pass after fixes F7 and F13 (F8 accepted) | CI: npm licence gate and `pnpm audit --prod` over `mobile/`, Gradle licence gate `native-check.mjs`, and new: `native-audit.mjs` asks the public OSV database about every Android library of the package and the C library inside one, and fails on an advisory nobody accepted with a reason and a last day; `docs/registers/dependencies.md` |
| **MSEC-18** location only for documented purposes | Pass | No background location: GATE `permissions.mjs` on sources and on the built package; APP/attendance/manifest.test.ts; one fix per action: APP/tasks/evidence.controller.test.ts. Notice before the first position, own view, evidence permission, purge with legal hold: IT/Location (`FR_HRM_ATT_43_PRV_06_…`, `FR_HRM_ATT_38_79_…`, `FR_HRM_ATT_77_DOC_12_S164c_the_purge_clears_positions_after_their_retention_day_…`: the retention job of ROA-04 runs in a test); no position in a log: `FR_HRM_ATT_46_PRV_02_no_position_or_boundary_reaches_a_log_line_at_any_level`. The purposes are the customer's register (S1.64c). What the store and the person are told is corrected (F11) |
| **MSEC-19** continuous tracking | N/A | Not planned; proved absent under MSEC-18 |

**Push, crash reports, analytics.** A push carries a title key, a link and a language only: IT/Sync/SyncTests.cs :: `FR_KRN_NTF_08_…`, UT/ControlPlane/PushRelayUnitTests.cs, IT/Payslips
:: `S168d_FR_HRM_MOB_82_…no_amount_reaches_the_push`. The app holds no crash reporting or analytics library (GATE over the lockfile and the Gradle list) and never asks the
framework's own push service for an address. Google learns that the app is installed and its push address (Firebase, exception R-772): name it in the customer's list of providers.

## 4. The threat model's open questions
| Question | Answer |
| --- | --- |
| Pinning (R-855) | Not built; accept for 1.1 (R-1805) |
| SMS codes (R-858) | None; authenticator and e-mail only. Not a security gap: SMS is the weaker factor |
| Is `flag` the right default for rooted phones? | Yes (MSEC-05) |
| Does the access-token lifetime suit a phone? | Yes, 5 minutes (MSEC-14) |
| Proof on a real device (MD-01, R-814, R-867) | Section 5 |

## 5. What ran on a device, and what did not
Workflow `mobile-device-test.yml` on commit 2ff088c9, 2026-12-23: the release package (x86_64, technology check switched on) on two emulators. Both runs passed; each keeps its report as the
artifact `mobile-spike-report`. Later changes of the libraries (F13) are not in these runs.

| What was measured | Android 8.0 (API 26), [run 51429338246](https://github.com/isamad123/ERP/actions/runs/51429338246) | Android 14 (API 34), [run 51429342328](https://github.com/isamad123/ERP/actions/runs/51429342328) |
| --- | --- | --- |
| Encrypted database: written, read back, refused with another key | Pass | Pass |
| The database file read as root | No readable header, table name or text | The same |
| The app's files read as root | None can be read or written by other apps | The same |
| Secure store, camera, background task | Pass | Pass |
| Package flags | No backup, no debugging | The same |
| Three cold starts (no target is set) | 533, 575, 484 ms | 2,581, 1,778, 874 ms |
| Crashes | None | None |

What this does not show: nobody signs in during the run, so "no session value in the preferences" was true of an app that held no session. Where a signed-in phone keeps its session is proven by the
unit tests of the vault and by the source gate, and is on the tester's list to confirm on a phone. An emulator also has no hardware-backed key store.

Not proven on a device by this slice: sign-in against a server that answers a redirect, the wording of an invalidated biometric key (R-867), and the wipe from start to end on
a phone. The redirect refusal and the wipe are proven in unit tests of the same code, the biometric wording is an assumption until a device shows it; all three are on the tester's list.

## 6. Public surfaces of 1.1
| Surface | Verdict | Evidence |
| --- | --- | --- |
| Careers page, offers (S1.66) | Pass | Threat model `recruitment-threat-model.md`; IT/Recruitment (limits per address and customer, codes bound to one offer, 20 wrong codes end a link, answers that do not tell who applied) |
| Anonymous report (S1.72) | Pass | Threat model `employee-relations-threat-model.md`; IT/Relations/AnonymousReportTests.cs, `FR_HRM_ERL_03_S172e_no_log_line_of_the_public_calls_holds_the_reporter_s_address_browser_words_or_code` |
| Company-code lookup (S1.65b) | Pass | One answer for unknown, suspended and malformed codes, limits: IT/Mobile/TenantEndpointLookupTests.cs |
| Phone registration (S1.61) | Pass | Only after password and second factor; limit per person; MSEC-04, MSEC-08 |
| ID card check (S1.73a) | Pass | One word, no personal data, closed until limits are set, revoked with the employment: IT/IdCards |
| Portable export (S1.74b2) | Pass | Not public; second person, requester only, fails closed for unreviewed tables: IT/PortableExports |
| OAuth client token (S1.74a1) | Pass after fix F2 | IT/ApiClients/ApiClientTokenTests.cs; now also limited per address |
| Push relay and licence service (S1.77, S1.74a2) | Pass | Signed requests, one-use nonce, vendor host only: IT/PushRelay |

## 7. Sign-off
| Role | Name | Date | Decision |
| --- | --- | --- | --- |
| Product owner | | | |
