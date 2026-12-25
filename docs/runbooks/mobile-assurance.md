# Mobile assurance suites (slice S1.76a; FR-HRM-OFF-16, API-01, API-12, ROA-02)

They answer two questions before a release: does the app behave when the network, the phone or the server fails, and does an app that is already installed still work with the new server?

## One command
`cd mobile && pnpm assurance` (solution restored, PostgreSQL as in CLAUDE.md, Node 22; about 13 minutes). It builds the integration tests, runs the offline matrix and the replay of every frozen contract against
the real API host and a real PostgreSQL with the client layer of this working tree, and prints how many cells passed and where the tables are. **Every release candidate runs this.**

| Option | Use |
| --- | --- |
| `--no-build` | the integration tests are built already |
| `--fault lost_reply` | one column of the matrix |
| `--client <folder>` | the matrix with another client layer (the `src` folder of a released or slimmed one) |
| `--report <folder>` | keep the result tables |

One row: `dotnet test --project tests/Erp.IntegrationTests --no-build --filter-method "*every_fault_leaves*"` with `OFFLINE_FAULT` set for one column. In CI both suites are ordinary integration tests:
the matrix in shard 4 (namespace `OfflineMatrix`), the replay in shard 6 (namespace `Mobile`). Neither is a check of its own.

## The offline matrix
`mobile/tests/offline/matrix.json` is the register: 12 kinds of action by 30 faults, and what the person must see at the end. The app's real client layer (outbox, offline store on a file, uploader,
evidence shelf, coordinator) runs under Node; a proxy between it and the server loses, repeats, holds back, swaps and cuts (`proxy.ts`). Every cell demands the same (`Cell.verify`):
**one result on the server or none, one receipt, each file once, nothing sent again, a refusal with its reason in plain words, and a status that never says "accepted" before the server did.**

**A new mobile command** (`Access/mobile-commands.json`) fails `OfflineMatrixTableTests` until it has a row in `matrix.json` with its request builder in `kinds.ts` and its record and count in
`OfflineMatrixRig.cs`, or a reason in `notQueued`. A new fault is a column in `matrix.json` and a function in `faults.ts`; every kind then runs it.

What ends otherwise than "accepted", by rule and not by accident:
| Fault | The person sees |
| --- | --- |
| Clock set back between the action and the send | refused, "clock" named: the server cannot know the true time (OFF-14) |
| Clock set ahead | accepted and flagged; the time counted is earlier by as much as the clock was moved (R-1798) |
| Offline longer than `itg.mobile.backdating_hours` | refused, too old |
| Permission already gone at the capture | refused, not allowed |
| Permission removed after the capture | accepted (authority of that day, OFF-04); a photograph not yet uploaded stays on the phone (R-1798) |
| Payroll period locked meanwhile | a correction is refused (FR-XM-26); a punch is kept and the locked day does not change |
| Phone revoked | nothing is sent, the phone is erased and says how many actions went with it |
| Customer suspended, licence locked or read-only | the action waits with its files and position, with the reason in words, and goes by itself once the customer is open again: within 20 minutes while the app is open and unlocked (the wait is at most 15, the app looks every 5), else at the next unlock (R-1970); if that took longer than the backdating limit, refused, too old |
| App below the lowest version | the action waits, "the app must be updated"; after the update it goes (R-1977) |
| Company without a licence for the app | the action waits, with its files; it goes once the licence is back (R-1977, R-1978) |
| Phone blocked | the action waits, "blocked by your company"; blocking ends the session, so it goes after the phone is trusted again and the same person signs in (R-1977) |
| Customer opened again between the refused upload and its action | the action waits with its photograph, never goes without it (R-1972) |
| Reply of a token renewal lost | sign in again (the old token coming back looks like theft); the queue stays and goes after |

**An action that waits for ever.** If a customer's address is gone for good (`errors.tenant.not_found`), its people's actions wait without end, and a waiting action cannot be removed one by one: that is deliberate, nothing
waiting disappears silently. Signing out, after its warning, or moving the phone to the new address clears them.
A firewall that lets no files through holds back the task actions that carry files, and the later ones of the same task, until it is put right; Sync status shows them.

**Somebody else signs in on the phone** while a colleague's work waits on it: the app asks before it removes that work (R-1980). "Cancel", or no answer within two minutes, ends the new sign-in and removes nothing.

## The frozen contract
`tests/Contracts/mobile/README.md`: what is frozen, what to do when a replay fails, how to freeze the next release.

## On a phone (manual, never required)
GitHub Actions, workflow `mobile-device-test`, "Run workflow", `suite` = `offline`, once with API level 26 and once with 34. It builds a test package around the app's real encrypted store
(`mobile/apps/app/tests/device.ts`) and `mobile/scripts/device-offline.sh` kills it in the middle of a send, restarts the phone, moves its clock by a day, reads the raw files and tries a wrong key. The artifact
`mobile-offline-report` holds `results.txt`. With a phone on USB: the same script with the test package (needs a rooted image for the file checks).

Results of each run: `docs/performance/S1.76-offline-matrix.md`.
