# Review of X2: rules of the kernel's administration (pull request #528)

Fresh review, class B, high effort. Reviewed head `8fccef2d36c6ac8a46cbb5f185494d184b9b1866` against `main` `32c6e2ef`. Numbers R-3770 to R-3779.
Measured against `docs/slices/X2-administration-rules.md`, R-3340 to R-3345, R-3477 to R-3480, R-3486 to R-3489, R-1251, R-2640 and R-2980 to R-2989.
**Run** means reproduced with throwaway tests on the real API host with PostgreSQL 16 and the shipped roles, or on an installation made by the install and upgrade tests. **Read** means from the code alone. No product code was changed; the
throwaway tests are not in the repository. What also stands in `main` is not described here (R-2640): the coordinator has the details.

**Verdict: DO NOT MERGE YET.** High 2, Medium 5, Low 3. R-3770, R-3771, R-3772 and R-3776 are to be repaired first; R-3773, R-3774 and R-3775 are repaired or ruled on.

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
