# Frozen mobile API contracts (slice S1.76a; FR-HRM-API-01, API-12, ROA-02)

One folder per released app. Each file holds the calls one contract scenario made when that release was frozen: every request exactly as the app sent it, and the form of each answer
(which fields, of which kind, and the words the app decides by: error codes, outcomes, statuses). Values that differ from run to run (ids, tokens, dates, keys) are references to the step
they came from; `mobile/tests/replay/fixture.ts` explains the notation.

**What runs.** The integration tests replay every frozen release against the current server on every pull request (`FR_HRM_ROA_02_…` in `tests/Erp.IntegrationTests/Mobile`, runner
`mobile/tests/replay/run.ts`). No client code of today takes part: only the frozen requests. The pinned previous client (`tests/Mobile/previous`) is the other half of ROA-02: it proves the old code
works, this proves the old calls get the answers they got.

**What breaks a replay:** a field gone, another kind of value, another word or error code, another status, a header gone, a field that became required. A new field or a new endpoint does not.

## When a replay fails
The message names the scenario, the call and the place (`step 3 POST /api/hrm/…: $.receipt.outcome: "accepted" before, now "ok"`). The server changed for phones that are already installed.
1. Not meant: fix the server.
2. Meant: it is a breaking change (`docs/runbooks/api-versioning.md`). It needs a new major API version, the old one served for at least one more release, and a change request.
**Never edit or re-record the files of a released version to make the test pass.** Proof that the harness notices: `FR_HRM_ROA_02_a_server_that_breaks_the_frozen_contract_fails_the_replay`.

## Freezing a release
`cd mobile && pnpm contract:record --release 1.2` (solution built, PostgreSQL as in CLAUDE.md, about 12 minutes). It runs the contract scenarios twice, the second time with the test calendar nine days on, and
freezes what both runs have in common; a call that differs, or holds a date or id nobody explains, is named and not frozen. `pnpm contract:record <scenario>` freezes only the named ones (both runs still run all).
- **1.1 is open until the release is tagged** (S1.76d): until then a 1.1 slice that adds a scenario or changes an unreleased answer records it again and says so in its report. After the tag it never changes.
- Older releases stay as long as their API version is served.
- `not-frozen.json` lists the addresses the app calls that no scenario makes yet, each with why. `mobile/tests/unit/contract-replay.test.ts` fails on an address that is neither frozen nor listed.
- `ERP_TEST_CLOCK_SHIFT_DAYS=40` on a replay run checks that the files hold on another date.
