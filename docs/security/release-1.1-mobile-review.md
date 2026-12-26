# Mobile security review, Release 1 (slice S1.76b; FR-HRM-MSEC-16, ROA-04)

Produced by Claude on 2026-12-26 from the code of `main` at c0526711 plus this part's repairs; to be signed off by the product owner. It challenges the threat model (`mobile-threat-model.md`) and does **not**
replace the outside penetration test, whose brief is `release-1.1-pentest-brief.md`. A first version was written on 2026-12-23 on the stopped branch `claude/s176b-security-review`; every line was checked again.
Verdicts: **Met**, **Repaired here** (met since this part), **Open** (with its number, owner and reason). Severities as in earlier reviews: high = one person's or customer's data or rights reach another;
medium = a promised control is missing or can be passed; low = hardening.
Evidence: IT = `tests/Erp.IntegrationTests`, UT = `tests/Erp.UnitTests`, APP = `mobile/apps/app/src`, CL = `mobile/packages/api-client/src`, GATE = `mobile/scripts`, steps of the CI parts `mobile-checks` and
`mobile-build`. The tests named run on every pull request that touches their files, unless marked manual.

## 1. In plain language
The phone app and its server side hold up well: customers stay apart, a lost phone is cut off at its next request, keys and data on the phone are encrypted, pay and bank details ask for the password again, and a
position is taken only at a punch or a task step. The one serious defect of the first review (two people on one phone) was already repaired on `main` (R-1802) and is still closed.
This part repaired **two medium and eight low findings**. The medium ones: nothing slowed one address that tries a few passwords on very many accounts, and the installer's setting for the proxy was silently ignored,
which would have made that new brake stop everybody instead of the attacker.
**The fresh review of this part (PR #437) found four medium faults in it; all four are repaired:** the sign-in limit could be passed by sending guesses at the same time (R-2319); two proxies in a
row made all callers one address (R-2320); a phone waiting for approval read its owner's pay past the gate (R-2318); and one person could close sign-in for everybody behind the same address, which the product owner ruled on (R-2321: known phones and browsers still get in).
No high or medium finding of the phone app is open. Two things need people: the outside penetration test and a run on a real phone. One risk is openly accepted by the product owner: no certificate pinning (R-2313). Release 1 as a whole is **not** ready under
ROA-04 yet; section 4 lists why.

## 2. Findings
| # | Severity | Finding | State |
| --- | --- | --- | --- |
| F1 | Medium | No limit on failed sign-ins per address (open since R-004 and R-574; phones sign in from the open internet) | Repaired, R-1801 |
| F2 | Medium | The installer writes the trusted proxies as one text with commas; the host read only a list and ignored it without a word. Behind a proxy every caller then has the proxy's address: with F1 one attacker could close sign-in for everybody; the limits of the careers page, the report page and the phones' setup were shared by all; API keys were refused by their allow list | Repaired, R-2311 |
| F3 | Low | A read-only customer (30 days after the licence's grace) refused the password check of the lock, so the person signed in again after every lock | Repaired, R-1979 (1), R-2312 |
| F4 | Low | The phone could take and send a position when location was switched on before any notice was published | Repaired, R-1805 |
| F5 | Low | The stack spike's "technology check" was in every released app and could be opened before sign-in | Repaired: no longer in the package, R-2310 |
| F6 | Low | On Android 8 to 10 another app could place its own look-alike screen inside this app's task | Repaired, R-2310 |
| F7 | Low | The photograph of a setup code stayed in the app's cache | Repaired, R-2310 |
| F8 | Low | Known weaknesses of the Android libraries were never looked up; the first look found `commons-io` 2.6, `gson` 2.8.6 and `guava` 33.3.1 | Repaired: raised, and looked up at every build, R-1804 |
| F9 | Low | A new permission or a part opened to other apps, brought in by a library, would have gone unnoticed | Repaired: a reviewed list, checked in the built package, R-2310 |
| F10 | Low | Lock and session times of phones could be set for the whole customer only, not per role | Repaired for the three times, R-2314; the company level stays open |
| F11 | Low | OpenSSL 3.3.2 inside the encrypted database library is out of support; six advisories, none reachable | Open, accepted by name until 2027-03-31, R-1804 (dependency refresh) |
| F12 | Low | Certificate pinning is not built. A false certificate issued by a recognised authority would be believed | **Accepted by the product owner on 2026-12-26, R-2313.** Reason: a mistake at a certificate renewal locks every phone of that company out. Valid certificates and no unencrypted traffic stay enforced. Built when a customer asks |
| F13 | Low | Limits that stay: a copied access token works for up to 5 minutes; the phone rules hold for a session that says it is a phone; risk signals are the app's word; limits are counted per API host | Accepted, R-2315 |

Repaired on `main` before this part, checked again here: one person's data met the next person on the phone (high, R-1802), files copied to a new phone (medium, R-1803), the store's location declaration (low, R-1808).

## 3. The requirements
| Requirement | Result | Control and evidence |
| --- | --- | --- |
| **MSEC-01** TLS with certificate validation; pinning as a tenant option | **Met** for TLS; **pinning not built, risk accepted by the product owner on 2026-12-26 (R-2313)**; the specification marks pinning "should" | HTTPS to one fixed host, the system's authorities only (not ones a person or company adds), no plain text, no redirect: `apps/app/plugins/erp-security.js`, `ErpSecurityPackage.kt`, `CL/fetchTransport.ts`. GATE `security.mjs` refuses a weaker network rule, an own certificate or host check and followed redirects; `permissions.mjs` checks the built package. CL/session.test.ts "FR-HRM-MSEC-01: the transport never follows a redirect and the client refuses a 3xx answer"; IT/Mobile/TenantEndpointLookupTests.cs |
| **MSEC-02** tokens and secrets in secure storage, none in files or logs | **Met** | Access token in memory only; refresh token in the Keystore-backed store, sealed under a biometric key when that is on: APP/auth/vault.test.ts. GATE: only `auth/platform.ts` touches the secure store, session keys stand in one file, plain-storage libraries and native preferences are refused, no log call in TypeScript or Kotlin. CL/session.test.ts "FR-HRM-MSEC-02: no token or password appears in a log line, an error…". Server: IT/Devices/MobileSecurityTests.cs `FR_HRM_API_13_MSEC_02_S176b_…reaches_a_log_line_at_any_level` (every line of every level). Manual: `device-spike.sh` reads the app's folder as root |
| **MSEC-03** encrypted database and files, keys in hardware where available | **Met**; F7 **repaired here** | SQLCipher with a random 256-bit key in the Keystore-backed store: APP/offline/keeper.test.ts, APP/probes.test.ts. GATE: SQLCipher on, one place opens a database, no backup and no transfer to a new phone in the built package (R-1803). One person's data: APP/auth/controller.test.ts (R-1802). The setup photograph: APP/auth/screens.test.tsx "FR-HRM-MSEC-03, MSEC-12 (S1.76b, R-2310)…". Manual: the real file is unreadable without its key (`device-spike.sh`) |
| **MSEC-04** registration, trust, expiry, revocation, remote sign-out, wipe, audited | **Met**; F3 **repaired here** | IT/Devices/DeviceTests.cs, among them `FR_HRM_MOB_28_OFF_12_MSEC_04_revoke_refuses_every_request_at_once_sends_the_wipe_and_the_phone_confirms_it_once`; APP/auth/controller.test.ts "FR-HRM-MOB-28, FR-HRM-OFF-12: a revoked phone erases everything…"; IT/Devices/MobileSecurityTests.cs `FR_HRM_MSEC_04_MOB_26_S176b_R_1979_a_read_only_customer_takes_the_step_up_of_a_password_unlock_and_nothing_else_and_a_locked_one_refuses_it` (a wrong password still counts towards the lockout) |
| **MSEC-08** rate limits, abuse detection, authorization on every request | F1 and F2 **repaired here**, then **met** | IT/Devices/MobileEndpointTests.cs reads every address out of the app's source: each is an endpoint of the isolation suite with a signed-in person and a named permission (exceptions: seven reviewed steps before a session, and sign-out), and no command that approves or moves money works offline. IT/Devices/MobileSecurityTests.cs: another customer's host refuses the phone's tokens, an altered or mixed device claim is refused, person and customer limits answer 429 with `Retry-After`, one address is stopped after its failures (`…R_574_S176b…`), also when the guesses come at the same moment, and an office signing in together is not (`…R_574_S176b_M1_…`), requests for a password link are limited (`…S176b_L1_…`). While an address is stopped, another customer's people and a phone or browser the person has used before go on, for their own account only and up to a limit of their own (`…S176b_R_2321_…`). The caller's address behind a proxy: IT/ApiClients/ApiClientTests.cs `S127c_FR_ADM_SEC_02_the_caller_address_…` (both forms of the setting; the installer's form failed before the repair) and `S176b_M2_…` (a load balancer in front of the machine's own proxy); the installer's list: `build/release/test/trusted-proxies-test.sh`. Copied refresh token: IT/Devices/DeviceTests.cs `FR_KRN_IAM_19_MOB_26_a_refresh_token_works_only_on_the_installation_it_was_issued_to`. Every endpoint between customers: the tenant-isolation suite |
| **MSEC-09** sensitive data masked, reveal with step-up, logged | Not met when first written here (R-2318); **repaired here**, then **met** | IT/Devices/PayGateTests.cs: every generated endpoint of a table with a salary-class field asks the gate; every other read the employee role reaches, and every owner of files, asks it or stands on a reviewed list with the reason. IT/Payslips/MyPayTests.cs `…S176b_M4_no_address_gives_a_phone_its_owners_pay_…` (a real locked run: refused while waiting for approval and without the password, read after it, a browser as before); IT/Letters/LetterTests.cs `…S176b_M4_a_letter_that_states_the_salary_…`; IT/Devices/DeviceTests.cs `FR_HRM_MOB_25_MOB_61_MOB_81_…`; IT/SelfService/MyProfileTests.cs; APP/pay "MOB-81: amounts hide in the background…". The phone shows no other person's position |
| **MSEC-12** secure documents, encrypted, removable on sign-out | **Met** | APP/documents "MOB-72: only a non-sensitive file the company allows is kept…", "MOB-71: a file is handed to another app only where the company listed its type…"; a payslip file is never written; a grievance and an exit form are never kept (R-1744): APP/cases/exit-cases-assets.test.tsx. GATE keeps file writing and sharing in one file each |
| **MSEC-13** mobile events in the audit log | **Met**, with the limit in R-2315 (4) | IT/Devices/MobileSecurityTests.cs `FR_HRM_MSEC_13_API_10_S176b_every_step_of_a_phones_life_is_a_security_event_with_the_correlation_id_the_phone_was_answered` (failure, sign-in, registration, step-up, copied token, block, refusal, trust, revoke, wipe). Punches are append-only rows with their receipt, task steps are history rows; views of positions: IT/Location/LocationEvidenceTests.cs `FR_HRM_ATT_73_S164c_the_evidence_of_one_punch_needs_the_evidence_permission_and_each_view_is_access_logged_with_the_punch`; exports: IT/ExportCentre |
| **MSEC-14** policies per tenant, entity and role | Role level **repaired here** for the lock and session times; **entity level open, R-2314** (accepted: the specification does not say what holds for a person in two companies) | Customer: `iam.device.*`, `iam.mobile.*`, `iam.step_up.*`, `itg.mobile.*`. Role: number of phones, trusted phone required, and now lock after inactivity, session inactivity and session length (the shortest of a person's roles): IT/Devices/MobileSecurityTests.cs `FR_HRM_MSEC_14_S176b_a_role_has_its_own_lock_and_session_times_…`. Screens with company data hide from screenshots for the whole session, which is stricter than a rule: APP/files/secure.test.ts (closing a pay or document screen switched it off until the review found it, R-2322) |
| **MSEC-16** penetration test and security review before each release | Review: this document. **Test open, R-2316** (only an outside company can do it) | `release-1.1-pentest-brief.md` |
| **MSEC-18** location only for documented purposes, configurable, with notice, retention and audit | F4 **repaired here**, then **met** for what is on the phone today | One foreground fix per action, never in the background: GATE `permissions.mjs` on sources and on the built package, APP/attendance/manifest.test.ts, APP/tasks/evidence.controller.test.ts. Nothing is taken before a notice exists and is accepted: APP/attendance/controller.test.ts "ATT-43, PRV-06 (S1.76b, R-1805)…", APP/tasks/evidence.controller.test.ts "TFA-35, PRV-06 (S1.76b, R-1805)…". Purposes, roles, retention, own view, access log: IT/Location (`FR_HRM_ATT_43_PRV_06_…`, `FR_HRM_ATT_38_79_…`); no position in a log: `FR_HRM_ATT_46_PRV_02_no_position_or_boundary_reaches_a_log_line_at_any_level`. **Work-time trails:** the server part (S1.81b, S1.81d) had its own review and threat model (`field-trails-threat-model.md`) and is off by default; the phone service (S1.81e) was built and merged while this review was open and had a review of its own (`docs/reviews/S1.81e-review.md`); this one covers only that its service and permission are in a package exactly when the package carries trails (GATE `permissions.mjs`) |
| **ROA-04** no open severity 1 or 2 defect, privacy finding on location or unfinished retention job | **Open**: see section 4 | |

Neighbouring lines, looked at in passing: MSEC-05 and -06 (rooted phones, false positions) are recorded as signals and handled by setting (IT/Devices/DeviceTests.cs `FR_HRM_MSEC_05_MSEC_06_…`; the default "let in and flag" is
right, the check gives false alarms on some phones). MSEC-17: licence and weakness checks cover JavaScript and Android libraries (F8). **Push:** a title key, a link and a language only (IT/Sync/SyncTests.cs
`FR_KRN_NTF_08_…`, UT/ControlPlane/PushRelayUnitTests.cs). **Crash reports, analytics:** none (GATE over the lockfile and the Gradle list).

## 4. ROA-04, line by line
| Condition | Today |
| --- | --- |
| No open severity 1 or 2 defect | **Not met.** Open outside this part: R-2140 (medium: an administrator can open masked personal fields for themselves) and R-2002 with R-614 (an auditor opens files the field rules never reach), both in the access field rules slice S1.84; R-590 (every host can open the whole secret store, the database administrator's password included; product owner). Nothing high or medium is open in the phone app |
| No open privacy finding on location | **Met for what is built**: F4 is repaired; R-1927 (the auditor's view of positions) is closed. The phone part of the trails (S1.81e) had its own review (`docs/reviews/S1.81e-review.md`) |
| No unfinished retention job | **Met.** Each runs in a test: positions of punches `FR_HRM_ATT_77_DOC_12_S164c_the_purge_clears_positions_after_their_retention_day_…`, trails `CR_199_R_2153_the_purge_goes_on_until_nothing_is_left_…`, task evidence `FR_HRM_TFA_63_evidence_files_go_after_the_set_months_…`, punches `FR_HRM_DAT_04_…`, cases `GHR_05_item_12_…`, candidates `BR_12_…`, people `FR_HRM_PRV_04_KRN_DOC_04_…`, phone receipts `S161b_…receipts_are_purged_after_the_window`. **A position is kept only while the company has set a retention time** |
| The outside test done, its high and medium findings closed | **Not met**: not commissioned (R-2316) |

## 5. What ran on a device, and what did not
Workflow `mobile-device-test.yml` on commit 1dd6ff4a, 2026-12-26: the release package (x86_64, technology check switched on, the raised libraries in it) on two emulators. Both runs passed; each keeps its report as the
artifact `mobile-spike-report` for 14 days.

| What was measured | Android 8.0 (API 26), [run 51921860114](https://github.com/isamad123/ERP/actions/runs/51921860114) | Android 14 (API 34), [run 51921861847](https://github.com/isamad123/ERP/actions/runs/51921861847) |
| --- | --- | --- |
| Encrypted database: written, read back, refused with another key | Pass | Pass |
| The database file read as root | No readable header, table name or text | The same |
| The app's files read as root | None can be read or written by other apps | The same |
| Secure store, camera, background task | Pass | Pass |
| Package flags | No backup, no debugging | The same |
| Three cold starts (no target is set) | 379, 266, 317 ms | 1,550, 1,703, 1,071 ms |
| Crashes | None | None |

The phone build of the same commit (CI part `mobile-build`) passed its package rules, and the look-up of 216 library entries found nothing but the six accepted advisories (R-1804).

What these runs do not show: nobody signs in, so "no session value in the preferences" was true of an app that held no session (the vault's unit tests and the source gate prove where a session is kept), and an emulator has
no hardware-backed key store. **Not proven on any device:** a sign-in against a server that answers a redirect, a biometric key made invalid by a new fingerprint (R-867), the wipe and the change of person from start to
end. They are proven in unit tests of the same code and are on the tester's list; the owner's own run on a real phone is line H6 of `docs/release/go-live-checklist-1.md`.

## 6. Public addresses the phone or its users can reach
| Surface | Result | Evidence |
| --- | --- | --- |
| Company-code lookup (S1.65b) | Met | One answer for unknown, suspended and malformed codes, limits: IT/Mobile/TenantEndpointLookupTests.cs |
| Phone registration (S1.61) | Met | Only after password and second factor; limit per person |
| Careers page, offers (S1.66) | Met | `recruitment-threat-model.md`; IT/Recruitment |
| Anonymous report (S1.72) | Met | `employee-relations-threat-model.md`; IT/Relations/AnonymousReportTests.cs, `FR_HRM_ERL_03_S172e_no_log_line_of_the_public_calls_holds_the_reporter_s_address_browser_words_or_code` |
| ID card check (S1.73a) | Met | One word, no personal data, closed until its limits are set: IT/IdCards |
| OAuth client token (S1.74a1) | Met since F1 | IT/ApiClients/ApiClientTokenTests.cs; its failures count per address too |
| Push relay and licence service (S1.77, S1.74a2) | Met | Signed requests, one-use numbers, vendor host only: IT/PushRelay |

## 7. What only people can do
1. **Commission the outside penetration test** (product owner; brief ready). It also covers the human security review of R-001 and D-46 if the contract says so.
2. **Try the app on a real phone** (product owner; five short steps in the checklist, about shared phones).
3. **Fill in the app store's privacy answers** from `docs/runbooks/mobile-release.md` section 4, and have counsel confirm the marked lines.
4. **A native reader checks the Urdu texts** (R-062), those about privacy and location first.

## 8. Sign-off
| Role | Name | Date | Decision |
| --- | --- | --- | --- |
| Product owner | | | |
