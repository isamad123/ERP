# Review of G31: the vendor's console works on an installed system (pull request #516)

Fresh review, class B, Opus, high effort. Reviewed head `0aeceee3844166e6c722b28c1228671638f2e3f3` against `claude/pensive-thompson-5rhpe1` (`951f31a8`). Numbers R-3590 to R-3598.
Measured against `docs/slices/G31-console-installed.md`, CR-244 (R-3471, R-3500 to R-3505), lines A34 to A38 of the list of gaps.
**Run** means reproduced here on PostgreSQL 16; **read** means from the code alone. No product code was changed; the throwaway tests and the faults put in on purpose are not in the repository.

**Verdict: DO NOT MERGE YET `0aeceee3844166e6c722b28c1228671638f2e3f3`.** High 0, Medium 2, Low 6. The five lines A34 to A38 are repaired and hold on an installed system; both Mediums are small.

## Findings

| No | Severity | Where | What happens | Proposed repair |
|---|---|---|---|---|
| **M1** (R-3591) | Medium, run | `src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/masking-profile.json:40`, `:65`, `:71`, `:82`, `:139` | **Texts people write freely stand on the list of columns that hold nobody's data, so a real person's name stays in a finished test copy.** `compliance_obligations.description`, `job_versions.change_reason`, `kb_article_versions.body`, `location_purposes.note`, `task_checkpoints.title`. With an employee called by a made-up first name, and that name typed into each ("split after … left", "Visit … at home"), the copy was made, reported nothing found, and held the name in all five. The same test on the shared branch without this part refuses the copy and names exactly these five columns. It is against the part's own rule ("only when nobody can be named in it; in doubt it gets a rule") and R-3502 ("reasons and purposes … are now replaced"); the title of a task is masked, the titles of its steps are not. | Give these five the rule `text`. Look once more at the other free texts of the list with the same question (descriptions and instructions of task types and templates, `pay_period_rates.source_text`, bodies of `helpdesk_canned`). Add a test: a listed column whose name ends in note, reason, comment or description needs a reason of its own. |
| **M2** (R-3592) | Medium, run | `PlatformUsers.cs:239` with `PlatformRequestStore.cs:70`; button `web/apps/web/src/platform/users.tsx:63` | **One click on the first day brings A36 back for one of the two administrators.** The first signs in and sees the second as "not activated", with the button for a new activation link. If they press it, the second can never again approve anything the first asks for ("The person who asked created or reset your account"). With two administrators nobody can: no licence, no release, no licensing person of the first one. It is kept in the audit, so it lasts. The way out (the second asks for a third administrator, the first approves) is written nowhere. Neither the page nor the runbook warns. | The rule of the second person stays. Either no new link from a colleague for an administrator `migrate` made who never activated (the page names the command on the server), or a warning before the button and the way out in `docs/runbooks/platform-console.md`. The coordinator may rule for the second. |
| **L1** (R-3593) | Low, run | `EnvironmentService.cs:595` and `:602` | "Retire" now also takes a copy that was cut off, which can still hold unmasked data. It retires the row first and drops the database afterwards. When the drop fails, the database stays, the page lists the copy as retired, and a second "Retire" answers that there is no such copy. Only making a new copy of the same kind removes it. The repair of a cut-off copy on the other path (`ClearInterruptedAsync`) has the safe order. | For a row that says `creating`, drop first and retire the row afterwards, as `ClearInterruptedAsync` does. |
| **L2** (R-3594) | Low, run | `S103ReviewFixTests.cs`, `PlatformOperationsTests.cs:220` | The tests see a login with too few rights, not one with too many. I gave `cp_api` the right to change servers, signing keys and release rows, and `cp_console` the right to delete customers and licences: all tests of the rights, the console's customers, licences and commands stayed green, because the console's test reads what it expects from the list it checks. The same fault on `cp_worker` is caught by two tests. The lists of this part are right; nothing guards them. | The worker's test for both roles: the whole list written out in the test, tables and columns (`WorkerLoginTests`). |
| **L3** (R-3595) | Low, run | `ControlPlaneAdmin.cs` `EnsureSecondAdminAsync`, `OperatorCommands.cs` | When `ERP_PLATFORM_ADMIN2_EMAIL` names somebody who already has another role (on an older installation often the provisioning person), nobody is made, and the warning asks to set the value that is set. | Say that this person exists with another role or is disabled, and that another person is needed. |
| **L4** (R-3596) | Low, run | | Details with the coordinator (R-2640). | |
| **L5** (R-3597) | Low, read | `ClockReset.cs:56`; `PlatformEntitlementTests.cs` "two askers at once"; `docs/runbooks/environments.md` | Small things. (a) The slice says the customer's lock is used by every question "is there an open request of this kind"; asking for a clock reset does not use it. (b) Without the lock the test of two askers does not fail, it waits for ever. (c) The runbook says "a full name and any other whole value is searched for everywhere": names are not compared at all in the columns of `businesses`, and a user name of letters only counts as a word of a name. | (a) `LockCustomerAsync` there too; (b) an end to the wait; (c) two words in the runbook. |
| **L6** (R-3598) | Low, run | `docs/release/release-1-missing.md`; `build/release/test/upgrade/upgrade-test.sh` | (a) The branch no longer joins with the present shared branch (`f57ec328`) without a conflict in this generated file. (b) Not of this part: from today's `main` the upgrade rehearsal stops in its own failure drill, because the only new HR table (repeating tasks, G11) is in the first new script and the drill needs a script to run before it. | (a) make the file again after joining; (b) another obstacle for the drill. |

## What was tried and holds

- **Two administrators.** A new installation without a second person, or with the same address in other letters, is refused before the first step. Each gets a link of their own, the second also after the first signed in; who activated once needs the recovery with a reason. Nobody approves their own request; each approves the other's. An upgrade without the new values goes on with a warning; with them the second is made once.
- **Rights.** Against `main` exactly one right is new: `cp_api` reads three columns of `cp.audit_anchors`. An installation of today's `main` with a customer, 12 employees and two payroll months, upgraded with this release (twice), has the same rights, memberships and login attributes as a new one: 245 lines compared, no difference. The customer's data was the same afterwards (`snapshot.py`).
- **The installed logins.** The install test passed for both profiles on new PostgreSQL servers: people, a licence change with the shipped signing command, suspend and resume, a masked test copy made, retired and made again. The audit tests pass on these logins.
- **Licence.** The number is in the approved text; a file without it or with one other limit is refused.
- **Test copies.** Three people asking for the same copy at the same moment: one is made, two are told "in progress", one row. A copy made again has new keys and the same address. The places shown on the page are names of tables and columns; no value.
- **Two installations.** The two installations of this review ran on one machine with their own servers, folders and keys. The rules that keep named installations apart are unchanged; the locks of this part live inside one control-plane database, the folders that are removed inside one installation's own stores.

## Faults put in on purpose

| Fault | Noticed |
|---|---|
| The lock per customer does nothing | yes, the test never ends (L5) |
| The claim of a copy does nothing | yes |
| The licence number is left out of the approved text | yes |
| The second administrator counts as made by the first | yes |
| A link without recovery for any administrator who is not signed up | yes, 2 tests |
| A retired copy keeps its files and keys | yes |
| Two neighbouring words of a name are no longer searched for in names of things | yes |
| `cp_worker` may read the platform audit | yes, 2 tests |
| `cp_console` may delete customers and licences; `cp_api` may change servers, signing keys and release rows | **no** (L2) |

## Commands and results

| Check | Result |
|---|---|
| Build of the solution | 0 warnings, 0 errors |
| Unit tests | 2,935 passed |
| Architecture tests | 102 passed |
| Platform console | 46 passed |
| Tenancy (without the isolation suite) | 71 passed |
| Audit | 329 passed, 1 failed: the row maker of the tests for G11's table `hrm.task_recurrences`; not of this part, already repaired on the shared branch |
| Fleet | 12 passed |
| Test copies (`Environments`) | 9 passed |
| Tenant isolation, the console's addresses | 77 passed |
| Web tests of the console | 65 passed |
| Translation gate, scope ledger | 0 failures |
| `install-test.sh`, on premises and SaaS | both passed (139 s, 153 s) |
| Upgrade from `main` `6d8228df` by hand, twice; rights compared | passed, no difference |

Not run: the two-installations test (`two-instances-test.sh`; it needs a virtual server, and this machine has no `/dev/kvm`), the complete upgrade rehearsal (L6), the full integration suite, the browser tests.

## Re-check — head `23c79138ca80471530ef07b3427c858e29ccbb47` (main `32c6e2ef` joined)

Verdict of this round: **MERGE `23c79138ca80471530ef07b3427c858e29ccbb47`.** The two Mediums and the Lows are repaired as ruled (R-3506 to R-3508); I re-ran the repairs and the areas they touch, and put each fault back to see the tests notice. No High or Medium remains.

**M1 (R-3591) — fixed and tested.** Every free text people write is now masked in a copy, whatever thing it describes: 42 columns of the two profiles changed to `text`/`json_text`, ten free-text settings and their history masked by a `when` row-condition (the codes the product reads stay), the customer's own wording and saved views cleared, the customer's own roles and duty rules masked by `source = tenant`. A profile that lists a written column (name ending in note, reason, description, body, help …) without its own reason under `nobody.reasons` is now refused (`MaskingProfile`), and a new free-text setting fails `EnvironmentUnitTests` until it is masked or listed. **Run:** `WrittenTextTests` seeds a real person and that name in 42 columns and 3 settings and finds none of them in the finished copy, while the product's codes, questionnaire kinds and shipped roles are unchanged. With the `change_reason` rule removed and the guard disabled, `WrittenTextTests.M1` fails.
**M2 (R-3592) — fixed and tested.** The console offers no "send the link again" for an administrator `migrate` made while that link would leave nobody able to approve the colleague's requests, and the server refuses it (`errors.platform.link_on_server`); the way back (a third administrator) is in `docs/runbooks/platform-console.md`. **Run:** the two-administrators test now checks the flag, the refusal and the way back. With the guard removed, that test fails.
**L1 (R-3593) — fixed.** A copy whose database cannot be dropped keeps saying `creating`, so the page still shows it and it can be retired again; the row is retired only after the database is gone (`AbandonAsync`, `ClearInterruptedAsync`). `WrittenTextTests.L1` holds the database as a template and checks it stays `creating`; with the row always retired, it fails.
**L2 (R-3594) — fixed.** `HostLoginTests` writes out the whole grant list of `cp_api` and `cp_console`, adds rights by hand, runs `migrate` twice and checks the login can do exactly the list and no more. With `delete on cp.tenants` added to a list, it fails. `migrate` now rebuilds all four logins through one exact-grant path.
**L3, L5, L6 — fixed.** `migrate` says why it made no second administrator (`SecondAdminHindranceAsync`); the clock-reset request takes the customer's lock; the migrator's settings carry the file store; the upgrade rehearsal's failure drill no longer needs a new table of a part; two installations of one machine may not share an S3 bucket (`instances-test.sh`, 8 checks).

**Run on `23c79138` (today's `main` joined):**
- Build 0 warnings. Unit `EnvironmentUnitTests` (new theory cases), architecture `PrivacyTests` (16) pass.
- Integration on the installed logins: `Environments` 11, `PlatformConsole.PlatformCommandLineTests` and `Tenancy.{HostLoginTests,WorkerLoginTests}` 12 — all pass.
- Web console: 68 tests in 10 files, including the new `users.test.tsx`. Lockfile unchanged from the reviewed head.
- Faults put back: the dropped free-text rule, the removed link guard, the always-retire row and an over-broad grant are each caught by a test.

**Not run here:** the full CI, the rest of the integration and isolation suites, the install and upgrade rehearsals (the coordinator reports them green on this head and before the join), the two-installations virtual-machine test.
