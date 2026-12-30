# Review of X2: rules of the kernel's administration (pull request #528)

Fresh review, class B, high effort. Reviewed head `8fccef2d36c6ac8a46cbb5f185494d184b9b1866` against `main` `32c6e2ef`. Numbers R-3770 to R-3779.
Measured against `docs/slices/X2-administration-rules.md`, R-3340 to R-3345, R-3477 to R-3480, R-3486 to R-3489, R-1251, R-2640 and R-2980 to R-2989.
**Run** means reproduced with throwaway tests on the real API host with PostgreSQL 16 and the shipped roles, or on an installation made by the install and upgrade tests. **Read** means from the code alone. No product code was changed; the
throwaway tests are not in the repository. What also stands in `main` is not described here (R-2640): the coordinator has the details.

**The latest verdict is at the end of this page: MERGE at `7027811da1e3efcb04a280fcb1915ffdd93f2ac9`.**

**Verdict of the first round: DO NOT MERGE YET.** High 2, Medium 5, Low 3. R-3770, R-3771, R-3772 and R-3776 are to be repaired first; R-3773, R-3774 and R-3775 are repaired or ruled on.

## Findings

| No | Severity | Where | What happens | Proposed repair |
|---|---|---|---|---|
| **R-3770** | **High**, run; new with X2 (the same case passes on `main`) | `AccountRequestChecker.ClosedSql`, used for browsers and by `DeviceRequestChecker` for phones | **Somebody who knows only a user name ends that person's open session.** After five wrong passwords the automatic lock sets the status `locked`, and every request of the person at work is answered 401 `errors.iam.session.ended`. Renewing the session succeeds, and the new token is refused too, until the lock is over; five more wrong passwords start it again. The comment beside the SQL says the automatic lock is "another thing", but the status is the same word; the refresh tells the two apart by the lock's end time and says why ("so a stranger guessing passwords cannot sign the real user out"). | Count `locked` as closed only when the lock has no end (`iam.user_credentials.locked_until is null`), as `RefreshStepAsync` does, for browser and phone. A test each: five wrong passwords leave the open session at work, an administrator's lock ends it. |
| **R-3771** | **High**, run | Database administration | Details with the coordinator (R-2640). | |
| **R-3772** | Medium, run; new with X2 | `MobileDevices.EndTrustRequestsAsync`, called by the block and the removal of a phone | **A block can end with a server error.** The block locks the phone and then the waiting request; the approval of that request locks them the other way round. At the same moment PostgreSQL ends one of the two (40P01, nobody catches it). In 2 of 25 simultaneous pairs it happened; in one of them the block was the one that failed. The removal of a phone, and with it the disabling of an account, takes the same path (read). | One order for both: the block locks the waiting requests of the phone before the phone, or the approval locks the phone's owner first. Repeat the block once on 40P01. A test with both at once. |
| **R-3773** | Medium, run | Security settings, second administrator | Details with the coordinator (R-2640). | |
| **R-3774** | Medium, run | People of another company | Details with the coordinator (R-2640). | |
| **R-3775** | Medium, run | Grievances | Details with the coordinator (R-2640). | |
| **R-3776** | Medium, run; new with X2 | `SettingsFileTests`; `two-instances-test.sh` | **Two tests are red at this head.** (a) The suite of the settings fails, also when it runs alone (61 cases, 1 failed): `FR_KRN_SET_04_identity_settings_keep_the_S106_rules_through_the_settings_api`. An earlier case sets the idle time to 12 minutes and puts it back at its end. Going back is now a loosening: it answers 202, waits, and nobody reads the answer, so 12 minutes stay and the next case is held where it expects 200. Together with `Access`, `Review_S106_5_…` fails for the same reason. The pull request says that Settings passed; integration shard 9 will be red. (b) The job `two-installations` ran on this head and stopped at "the operator program followed a planted link". That is a false alarm (read): the program now writes under a name nobody knows, so the link planted under the old name is no longer in its way, and the command succeeds where the test expects it to stop. But everything after that line, the upgrade of one installation and the rebuild from the vault with the operator's store among it, has not run for X2. | (a) Put the value back as set-up (SQL, as `LocationSupport` does) and check it. Look through every clean-up that goes through the settings API for the same: one that is not asserted is silent now. (b) Let the command succeed and keep the comparison of the other installation's store; then run the job to its end. |
| **R-3777** | Low, run | User list | Details with the coordinator (R-2640). | |
| **R-3778** | Low, run; new with X2 | `ClusterCredentials.ArrangeAsync`; `EncryptedFileSecretStore.ChangeAsync` | Two gaps after an upgrade. (a) **The credential that works can be thrown away.** After a way back to the older release with a new password there, both stores hold a credential and the operator's is the old one. The command tries only that one, says `REVIEW`, and takes the working one out of the hosts' store all the same. (b) **The hosts can lose access to their store.** Root writes a new file with the rights of the old one but as its own; where the store has the rights 600, API and worker cannot read it any more until somebody hands it back (installations with a name do so by themselves). A store made by today's `install.sh` has 644 and is not affected. | (a) Try the hosts' credential when the operator's is refused, keep the one that works, and take nothing out while the server refuses what is kept. (b) Give the new file the owner and group of the old one. |
| **R-3779** | Low, run | The rule "everywhere" | (a) A browser session past its own end is still answered until its token runs out (5 minutes at most): `HasEndedAsync` reads `revoked_at`, not `expires_at`; the phone's check reads both, and R-3342 names "its own end". (b) Details with the coordinator (R-2640). (c) **Six planted faults nobody noticed** (list below). | (a) `and s.expires_at > now`. (c) One case each. |

## Planted faults
Ten faults were put into a copy; the cases named `X2_…`, the unit tests and the suites of devices, notifications, cases, helpdesk and the user and access console ran on it.
- **Noticed (4):** the direction of one security setting; one event of the cases left out of the change-log rule; waiving a task without the right for its company; customer logins not given to the console's login.
- **Not noticed (6):** the members of a group without the rule on companies; ending a session or a remembered browser of somebody outside one's companies; a locked account on a phone; the removal of a phone without ending the
  waiting requests; the person kept in the delivery result of a confidential message; one's own helpdesk request made through another user of the same person.

## The three changed tests
All three were changed rightly: they follow the new rule and still prove the old point.
- **Idle time** (`AccessReviewFixTests`, `SettingsTests`): a shorter time at once with its history and event, a longer one and the way back held and then approved. That the state is left behind by another case is R-3776.
- **End of a session** (`IdentityTests`): 401 instead of 404 with the ended session, and the two 404 answers are still asked with a new session.
- **Last day of an account** (`SharedAdministrationTests`): "not found" for somebody of the other company only, and the refusal with its reason is still asked for somebody of both.

## What was tried and holds
- **Install test**, on premises and SaaS, each on a new PostgreSQL server, with packages made from this head: passed. The operator's store is root's with 600, no settings file of a host names it, neither host's process holds its key, the
  service user cannot read it, and an older installation is moved. A missing key beside an existing store is refused.
- **Upgrade test** 1.0.0 to this head, SaaS, with fleet run, failed upgrade, way back, restore and `cluster credentials`: passed; 24 payslips with the same bytes. (The older package was built without the package audit: a tool of its tests has an advisory by now.)
- **The console's login as it stands on the server:** no superuser, no replication, no bypass of row security; it cannot touch the logins of the control plane or the administrator, has no right in the control plane's tables, and is a member of
  the customers' logins only. A host cannot change where the operator's commands connect to (the table of servers is read-only for it).
- **Notices and confidential messages:** a marked notice and a marked message of a confidential request; every address without a parameter, and the records, asked as `tenant_admin`, `auditor`, `system_admin`, `company_admin` and `hr_admin`:
  neither text, address nor case number anywhere. Outgoing webhooks carry the type of the request and the company, no person (read).
- **Names of another company:** the same sweep as an administrator of one company, for a person with roles, a group, a phone, a waiting request and a delegation in the other one: no name and no user name (see R-3777 for the filters).
- **Security settings:** role layer, lists, switches, "0 is off" and the way back to the default wait; tightening does not. The settings file only reads, and a pack waits by its own setting (read). The generated table of values takes no writes.
- **Grievances:** the person named is on no team, gets no invitation and no notice, and the case is "not found", also as HR administrator and tenant administrator (see R-3775).
- **Cost of the check at every request:** no further connection and no further round trip: one statement reads two rows by key instead of one; 0.34 and 0.55 ms on a busy machine. 500 requests at once were all answered.
- **Suites on this head:** unit 2,982, architecture 102, generator without drift, texts 0 failures. Integration, by namespace: Access and Settings 277 of 279 (R-3776); Identity, Devices, Notifications and Relations 239; Tenancy (without isolation) 77;
  Environments 6; Fleet 12; PlatformConsole 43; SupportAccess 21; Checklists 12; Talent 9: all passed. Web unit 2,356 of 2,357; the other one (early salary, not touched here) passes alone. CI was not waited for.

- **The release workflow on this head** (its results read): both install tests and both upgrade tests passed; of the two installations on one machine, every step up to the planted link passed, those about the operator's store included (R-3776).

## Not run
What follows the planted link in the test of two installations, the browser tests, and the tenant-isolation suite.

# Re-check of `9a0fb36e0fa2fc12220c2c796deda95f1968b0ba`

**Verdict: DO NOT MERGE YET.** All ten findings are repaired. High 0, Medium 1 (one existing test is red, the product is right), Low 2, both about tests. With the one line corrected it merges. The three commits after the first round (`84d4005e`, `3cf94325`, `9a0fb36e`) were read completely; they stand on `main` `32c6e2ef`. The throwaway cases of the first round ran again on this
head with new ones beside them. As before, what also stands in `main` is not described here (R-2640).

| No | State | How it was checked |
|---|---|---|
| R-3770 | Repaired | Run: after five wrong passwords of a stranger the open session answers 200, is renewed and goes on, in the browser and on the phone. An administrator's lock still ends it at the next request (401). |
| R-3771 | Repaired | Run, in the product and with the scripts of one machine. Details with the coordinator. |
| R-3772 | Repaired | Run: 25 simultaneous pairs of block and approval: 25 blocks answered 204, 25 phones blocked, no server error (first round: 2 of 25). |
| R-3773 | Repaired | Run, nine ways. Details with the coordinator. |
| R-3774 | Repaired | Run, all eight actions. Details with the coordinator. |
| R-3775 | Repaired | Run, for the records and for their files. Details with the coordinator. |
| R-3776 | Repaired | (a) Run: the suite of the settings alone, 61 of 61. (b) Read; that the store is written under a name nobody knows was run under R-3778. The job of the two installations itself has **not** run on this head (see below). |
| R-3777 | Repaired | Run. Details with the coordinator. |
| R-3778 | Repaired | Run: (a) the credential the server takes is kept, whichever store held it, and nothing is taken out while it takes none; (b) a store of the service user with the rights 600 is still its own and readable after a command run by root. |
| R-3779 | Repaired | Run: (a) a session past its own end answers 401; (b) repaired; (c) the six faults of the first round were planted again and all six are noticed now. |

## New in this round
The coordinator gives the numbers.

| No | Severity | Where | What happens | Proposed repair |
|---|---|---|---|---|
| **A** | **Medium**, run; new with X2, **already so at the first head (missed in the first round: that suite was not run then)** | `SeparationTests.cs:469`, `S125b_FR_HRM_EMP_17_on_the_day_after_the_last_working_day_…` | **An existing test is red, always, also alone.** At its end it asks for a page as a person whose account the separation has just disabled and expects 403. Since X2 (R-3342) every request of a disabled account is answered 401. That is the wanted rule; the line was not changed with it. `main` is green. The required check of the integration tests cannot be green with it. | Expect `HttpStatusCode.Unauthorized` in that line (the line above it, an active employee, stays 403). |
| **B** | Low, run; new with the repairs | `AdministrationRuleTests.Review.cs`, `X2_R3779_the_mark_of_the_message_counts_…` | **A new case disturbs an older one of the same class.** It leaves an ordinary message with the subject "CASE-2026-000042 needs you" in the shared test customer. `X2_R3341_a_confidential_message_shows_neither_…` asks that this number stands nowhere in the message log and fails in all four cases when it runs afterwards. xUnit takes the order from the folder of the build: in the folder of CI (`/home/runner/work/ERP/ERP`, Debug and Release) the older cases run first and all 27 pass; in another folder 4 of 27 fail, at this unchanged head. So CI is not stopped by it, but a new name of a test can turn the order round. | Give the ordinary message another subject, or let the older case look only at the row with its own id. |
| **C** | Low, run | Cases of the repairs | **Four parts of the repairs have no case**: planted faults there were not noticed. The parts themselves are right (two tried here on the real API, two read). Details with the coordinator. | One case each. |

**Note, not a finding:** while a copy is masked, its owner login may hold the copy's triggers off. If the process is killed in that hour, the right stays until the copy is made again by the same program. Made again by the other one (command line, then console, or the other
way round), PostgreSQL keeps the first grant, and retiring the copy later stops at the removal of that login, after its database is gone (seen in SQL). `revoke set on parameter session_replication_role` by the administrator ends it; retiring could do so by itself.

## Planted faults
26 faults were put into the new code. **Noticed: 21**, among them the six of the first round, the lock of the requests before the phones, the owner of the secret store, the right that is taken back after a masking and the notice of a closed account.
**Not noticed: 5**, in four parts (point C).

## What was tried and holds
- **The hosts' narrow login does all of it:** copies, masking, retiring, a failed upgrade with rollback, and restore drills were run with a store that holds no administrator's credential: 28 of 28. The builder's cases run them with the operator's view.
- **Install test**, on premises, on a new server, with a package of this head: passed, with the move of an older installation's credential. **Upgrade test** 1.0.0 to this head, SaaS: passed (failed upgrade, way back with the changed `put-in-service.sh`, fleet run, restores).
- **`backup.sh` and `restore.sh --trial`** on that installation with a real restic store: both databases, 773 tables, the numbers of rows as noted, the secret store opens; no login of the run is left on the server.
- **Everybody else:** the sweeps of the first round (names of another company; notices and confidential messages; a grievance about somebody of HR; settings on every layer) found nothing new. The cost of the check at every request is as before.
- **Suites on this head:** unit 2,982, architecture 106, generator without drift, texts 0 failures. Integration: Access and Settings 240, Settings alone 61, Tenancy (without isolation) 62, Environments, Fleet and SupportAccess 39, PlatformConsole and Drill 46,
  Identity, Devices, Notifications and Relations 247, Audit, Workflow, Checklists, Talent, IdCards and Separations 465 with **one red (point A)**, and, to look for more of that kind, the suites X2 does not name: Entitlements and ApiClients 71, Mobile, ExportCentre
  and Sync 151, Attendance, Rosters, Leave, Timesheets, Sites and OfflineMatrix 248, PortableExports, Webhooks, ReportSchedules and Privacy 63, SelfService, Policies, Employments, People, Positions, ImportCentre, Org, Metadata, Packs, Texts, Vault, Views, Setup, Sod,
  Drafts and Choices 377, Documents, Recruitment, Learning, Performance, Compensation, Loans, Expenses, Compliance, Reports, Forms, Letters, Publications and MobileReports 353, the data design, numbering and trails: no further red one. (Thirty cases failed
  at first because too many hosts ran at once on this machine, three for want of an SSH server; repeated, they pass. Two timing cases, recruitment and the HR dashboard, were over their limit on the full machine and pass on a quiet one.)

## Not run
The test of two installations (`two-instances-test.sh` needs a machine of its own; **it should run once on this head or on `main` after the merge**, because everything after the planted link has never run with X2), the browser tests, the tenant-isolation suite, and the integration suites of
payroll (runs, set-up, payments, payslips, settlements, parallel runs, company funds) and, only in part, tasks, location and push relay. CI was not waited for.

## `main` has moved on
While this ran, #532 was merged (`54459c3d`). This head now conflicts with it in twelve files, product code among them: `EnvironmentService.cs`, `EncryptedFileSecretStore.cs`, `instances.sh`. The join is therefore more than mechanical, and the joined head is
another one than the one checked here. To look at when joining:
- `EnvironmentService`: `main` now clears and retires interrupted copies (G31) and opens the server there with `OpenAdminAsync`, which X2 replaced by `OpenServerAsync`. The same place could take the right of the note above back.
- Every new place of `main` that opens a database server follows R-3771; `CustomerDatabaseLoginTests` finds the ones in `src`, the scripts are named in it one by one.
- `EncryptedFileSecretStore`: owner, group and rights of the store (R-3778) stay with what `main` changed.
- The install, upgrade and two-installation tests run once on the joined head.

# Second re-check: `7027811da1e3efcb04a280fcb1915ffdd93f2ac9`

**Verdict: MERGE.** High 0, Medium 0, one new Low about two tests of #538 (point D). This head holds the join with #538 (at `cec6606d`). Read: the commit for the last points, what each join commit does beyond keeping both sides, and the two commits after them.

| No | State | How it was checked |
|---|---|---|
| A | Repaired | Run: the suite of the separations is green; the disabled account is answered 401, the active employee beside it 403. |
| B | Repaired | Run and read: the ordinary message carries neither the number nor the link the older cases look for, so their order no longer matters. |
| C | Repaired | Run and read: each of the four parts has a case of its own, on the real API; the automatic lock is made by wrong passwords, the member leaves the group through the page and the second person's approval. |
| Note on masking | Repaired | Run: a login goes together with a right a masking left to it, whichever program gave it and whichever removes the login; the console's login gives and ends that right for both. |

## What the join changed
- **`ClusterCredentials`, `ClusterConsoleLogin`:** the console's login of a server gets every login a customer has there: also of one who moved away and left a database, and of a server registered under two names. The names are made from the codes of the customers, so no login of the control
  plane or of the administrator can be among them (read).
- **`TenantDestroyer`:** opens the server and the customer's database with the two doors of R-3771. It looks at the rights first and stops, before anything is touched, when the console may not remove what is there; the page and the runbook name `cluster credentials` as the way out.
- **`TenantMoves`, `EnvironmentService`, `TenantBackup`:** the rules of G19 and G31 (whose copy it is, the claim on a copy, the backup under a name of its own until it is complete) stand on the logins of X2. Nothing of either side is lost.
- **`EncryptedFileSecretStore`, `ClusterSecrets`:** counting and removing a folder goes through the same one writer, so owner, group and rights stay (R-3778); the credentials of the servers are refused as a folder in every view.
- **`instances.sh`, `backup.sh`, `restore.sh`:** the login of the run is kept in the continuous copy, in the restore to a moment and in bringing one customer back, where each of the two servers has its own; an emptied environment still hands the login's password on, and never on a command line.
- **`snapshot.py`:** stays strict. Every permitted change is named by the key of its row, and three new damages prove that the row beside it is found.

## Planted faults
Six faults in the join, then three of them again without the others. Eight and five cases noticed them. The stop for a missing right, the choice between two names of one server and the giving of logins at a move were only tried together: that each of them alone is noticed is not proved.

## New in this round

| No | Severity | Where | What happens | Proposed repair |
|---|---|---|---|---|
| **D** | Low, run; from #538, not from X2 | `AccessControlTests` (registry and baseline roles) and `ShippedRoleWorkTests` (`FR_KRN_NTF_01_HRM_ROL_01_…`) | **Two tests in one shared customer again.** The first takes `ntf.in_app_items.update` away from `business_user` and does not give it back; the second then finds that this role cannot mark its own notice and fails. Alone it passes, and in the folder of CI the order is harmless (the shards of #538 passed there). | The first case edits a customer of its own, or gives the permission back. |

## The later head
While this ran, #538 was merged into `main` and #528 moved on to `f6184d2cc5fa06ff7d0f957444aec5b8e1edd213` (join with `fe929665`, and one size allowance). The coordinator looks at that join. Because it had conflicts in the notifications, that part was **read** here too, not run: both sides are kept; a
phone alert that waits for the end of the quiet hours still carries the confidential mark; the private notices of G34 send no e-mail and are read by their own person only; the design key `own_only` now names its column and works as before. Nothing against it was found.

## Run here on `7027811d`
Unit 3,311, architecture 108, generator without drift, texts 0 failures, shard list and scope ledger. Integration, in small batches: the cases named `X2_…` 56, the throwaway cases of the earlier rounds, Separations with restore drill and moves 28, Offboarding 21, Environments and Fleet 23,
provisioning, worker login, domains and operator command line 35, Relations and Audit 415, Access and Settings 327 (one red: point D), Identity 101 with the first cases of Notifications,
Notifications 34, Workflow 84, and the phones with the pay gate 69. The sweeps of the first round (names of another company; notices and confidential messages; a grievance about somebody of HR) ran again and found nothing.
The release workflow (run 52722042703 on `458ce241`, one line of test set-up away) is green in all jobs, **the two installations on one machine included**, for the first time with X2. Not run here: tenant isolation, browser tests, the year simulation. CI was not started.
