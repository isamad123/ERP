# Review of G19: a customer who leaves (pull request #523)

Fresh review, class B, high effort. Reviewed head `360af91883e5efa55dcfc3da5e9d144770b46286`: only what G19 adds to `main` (`32c6e2ef`) and #516 (G31) as it was joined (`0aeceee3`). G31 itself has its own review. Numbers R-3720 to R-3729.
Measured against `docs/slices/G19-customer-leaves.md`, R-3370 to R-3379, lines C157 and C159, `docs/runbooks/customer-leaves.md`.
**Run** means tried on the real API host and PostgreSQL 16 with throwaway scenarios, on the two narrow logins of an installation. **Read** means from the code alone. No product code was changed; the scenarios are not in the repository.

**Verdict: DO NOT MERGE YET `360af91883e5efa55dcfc3da5e9d144770b46286`.** High 2, Medium 3, Low 5. The deletion itself is built with care: it looks first, goes on after a stop at every step, and took nothing of a neighbour whose code begins alike. What holds it: a store shared by two installations is not
noticed (R-3721), the page of the move offers to end a move that is running (R-3720), a backup made as the runbook says survives a deletion whose certificate says nothing is left (R-3722), an approval never runs out (R-3723), and the closing locks the door to the full copy it asks for (R-3724).

## Findings

| No | Severity | What happens | How known | Proposed repair |
|---|---|---|---|---|
| **R-3720** | **High** | **"End the move that was cut off" is offered for a move that is running.** The page calls a move cut off when *this process* did not start it (`PlatformMoves.StateAsync` and `AbortAsync` ask the memory of the host, `registry.Find`). A move started with the operator's command `tenant move`, or on a second API host, is therefore shown as "the server that ran it stopped" and can be ended by anybody of `provisioning`. **It can cost the customer data.** Why, and a second case that also touches a move that really was cut off, lies in code that also stands in `main`: details with the coordinator | Run: a move held in its backup in another process; the page answered `cutOff: true`, `move-abort` answered 200 | A running move holds a session lock of the control database for as long as it runs, as the deletion does (`OffboardingClaim`). The page says "cut off", and ending is accepted, only when nobody holds it; the command takes the same lock. The rest with the coordinator |
| **R-3721** | **High** | **Files and backups of another installation's customer with the same code are destroyed without a question.** Files are found by `tenants/<code>/` alone. Nothing tells two installations in one bucket or one shared folder apart: `file-store.md` does not ask for a bucket of its own, and `instance_collisions` compares `Files__Root` but not `Files__S3__Bucket` (which stands in `hosts-extra.env`, a file it does not read). A test installation set up with the settings of the production has the same codes. In the backup folder a file this installation cannot open counts as the customer's when its name begins with the code (`BackupsAsync`), so another installation's backup goes too. The certificate then counts them as this customer's | Run: a file sealed for nobody here under `tenants/<code>/files/` and a backup `<code>-….erpbak` made with another key; the deletion ended "deleted", both were gone, counted as files 5 and backups 1 | (1) The store carries the mark of its installation (an object written by `migrate`, asked in "look"); another or no mark stops the deletion. Or, at the least, "look" opens some of the files with the customer's own file key and stops when one does not open. (2) A backup that cannot be opened always stops the deletion, whatever its name. (3) `instance_collisions` compares the bucket too, and the runbook says "one bucket for each installation". (4) The page says "move them away **or delete them**" about backups nobody can read: these may be other customers' (all of them, after a change of the backup key). Say only "move them away" |
| **R-3722** | **Medium** | **A backup under another ending survives, and the signed certificate says that nothing was found.** Only `*.erpbak` is looked at. The documented command writes what it is told, and its own example is `acme-2026-11-15.dump.enc` (`tenant-backup-restore.md`). The runbook promises the opposite: "destroys the backups in the product's own backup folder, **whatever they are called**". The vendor keeps the key of these backups, so the database stays readable | Run: a real backup of the customer renamed to the runbook's form, in the backup folder. Certificate: backups 0; file still there, 5.4 MB, and it was never named to anybody | Look at every file of the folder: `BackupCipher` knows its own files by their first bytes. What is no backup of the product is named as "not looked into" or stops the deletion. The test gets a file with that ending |
| **R-3723** | **Medium** | **An approval to delete never runs out.** The runbook says "An approval is good for 7 days". `StartDeletionAsync` and `BeginAsync` ask only for the status `approved`; the seven days exist for waiting requests and, by a check of its own, for a move (`TenantMoves`, `decided_at`) | Run: approved, 400 days later started: 202, everything deleted | The same check as the move: `decided_at` within `PlatformRequestRules.Lifetime`, in `OpenRequestAsync` for this kind, so that page, start and begin agree; an old approval counts as no approval and does not block a new request. A test |
| **R-3724** | **Medium** | **Once closed, the customer can no longer give anybody the rights a full copy needs.** Only a copy made after the closing counts. It holds what its maker may read, so a full one needs the HR and payroll roles for all companies, and a second person must approve it. A closed customer cannot give a role or add a person. Where the administrator lacks these roles, or is alone, there is no full copy, or none at all. Neither the closing form, its request, the mail nor the runbook says so beforehand. E-mails are not sent either while closed (`kernel.email_send` does not run), so a forgotten password cannot be reset. The way out is to open the customer again, which starts the waiting time anew | Run: before the closing the three addresses for roles and people answer; after it 403 `errors.tenant.locked`. Asking for a copy with one person: `errors.maker_checker.nobody_else`. Mails: read | Say it before it is too late: in the closing form, for the approver, and as step 0 of the runbook ("two people hold the right to make copies for all companies, and one of them the HR and payroll roles"). Better: also keep open, for the closed customer's administrators, giving a role and approving it |
| **R-3725** | Low | A customer who was suspended (has not paid, for example), was closed and then stays, comes back **active**. `ApplyCloseAsync` does not keep the earlier state, `CancelAsync` always writes `active`. The page says "works as before" | Run: suspended, closed, resumed: `active` | Keep the state before the closing in the row and give it back, or say in the request and to the approver that the customer will be active |
| **R-3726** | Low | **Five protections can be taken out and no test notices.** Faults put in on purpose, each with all 9 closing and deletion tests green: (1) the conditions are not judged again at the point of no return; (2) a legal hold no longer stops a deletion between two steps; (3) no lock between two hosts; (4) a database with the customer's name that belongs to somebody else is dropped; (5) an unknown exchange folder no longer stops it. A sixth, "what was approved has not changed", was noticed | Run. The product does the right thing in (2): a hold set while the files were being destroyed stopped it before the exchange folder. Four starts at once on one host: one 202, three "busy", one certificate | One test each. With (2) the scenario is four lines: the hook of the tests sets the hold |
| **R-3727** | Low | A backup of **any** customer that is just being written has no readable beginning yet, so it counts as "nobody can say whose it is" and stops the deletion, at worst at the last look when everything is already gone. Starting again helps; the page's advice (move away or delete) is wrong for it | Read (`BackupAsync` makes the file first and writes later); that an unreadable file stops it is in the builder's test | Backups are written under a temporary name and renamed when complete; or an empty or growing file is asked again after a moment |
| **R-3728** | Low | The copy fetches the files one after the other. 3,000 files of 100 KB for 3,000 records took 20 s from a local folder on a busy machine (memory stayed bounded, about 1 GB at the peak, five parts). With a store that needs 40 to 50 ms for each file, about 300,000 files reach the job's limit of 4 hours; the copy then fails, every time | Run for the local figure, calculated for the store | Fetch a few files side by side, or a limit that grows with the number of files. State the size up to which it was measured |
| **R-3729** | Low | An exchange folder can stay without being named. When this host has no `FileExchange:Root`, the check asks only the exchange definitions that exist now. If they were removed earlier, or when a deletion is repeated with a certificate (`HeldAsync` is then left out), the certificate says "0 files in the exchange folder" though nobody looked | Read | Without the setting the certificate says "not looked at", or the page asks for it |

R-3720 to R-3724 hold the merge. R-3725 to R-3729 can follow; the tests of R-3726 cost little and belong to what they protect.

## What was asked, and what was found

| Question | Answer |
|---|---|
| Codes that begin alike | Safe. A code holds only small letters and digits; every folder, login and database name is compared whole or with its separator. Run by the builder's test with `<code>x`, read for S3 prefixes, secrets, exchange folders and test copies |
| Test copies, moved, rolled-back and restored databases | Found and destroyed on every registered server: by the owner login, so also a drill or a restored copy under any name. A database of that name with another owner stops the deletion |
| Somebody who has not left | A deletion needs a closing row; only two people make one, and opening the customer again ends it. The command line cannot make a closed customer active past it. But see R-3721 |
| Two people, code typed, right | Held. Provisioning asks, a platform administrator approves, only `platform.tenants.delete` starts. The login that changes customers cannot read or write the approvals |
| 30 full days, legal period, agreed day | Held, and worked out again from the setting of the moment at asking, approving, starting and at the point of no return. Not set, or not a number: nothing can be deleted. The approval itself does not age: R-3723 |
| The word about the copy | A new word ends a deletion already asked for; a copy of before the closing or not fully downloaded does not count |
| Files on hold, a count that fails | Counted in the customer's own database at the start; one that cannot be read stops everything. Cases on hold are not counted; the form asks for them in words, and rightly gives no number |
| Interruption and repetition | Every step was stopped once by the builder's test and goes on. The approval is used up before the closing becomes a deletion: if exactly that moment fails, it is asked for again and nothing is lost |
| Work in the background while closed | Three jobs run: the licence, making copies, clearing them away. Reminders, mails, webhooks, file exchange and payroll jobs stand still. Events written before the closing are still handled (read), as for a suspended customer |
| Who can sign in while closed | Everybody still can, and sees the locked page; besides the copy only the licence page, earlier exports, the export of the change log for whoever holds that right, and the person's own session are open (read) |
| What remains | The control database was searched for the code and the id after a deletion: registry, contract, requests, the vendor's log, support visits, the closing. As the certificate says. The user name of the customer's administrator stands in the closing and on the certificate when they gave the word themselves: for question D10 |
| The certificate | Verifies with the openssl commands of the runbook, and fails after one changed word (run); a changed word or another customer's certificate is refused for a repeat |
| The copy | The papers byte for byte; case files, reviews and exit interviews in nobody's; a lost or damaged file is named. An attachment of a case decision was tried on purpose: neither content, name nor id is in the copy. Only the maker downloads, for `itg.export.keep_days` days (7) |
| Rights of the console's logins | As narrow as they can be; the deletion and the move ran with them |

## Joining #516

#516 has moved on since it was joined (`23c79138`). Four files conflict: `CLAUDE.md`, two generated release lists, and `customers-messages.test.ts`, which needs **both** catalogues (with only one of them the test fails). The code joins by itself; joined and built, closing and deleting (9), test copies (11) and the vendor's console (46) pass.

## Suites run on the reviewed head

| Suite | Result |
|---|---|
| Unit tests | 3,020 passed |
| Architecture tests | 103 passed |
| Closing, deletion, move (`Offboarding`) | 9 passed |
| Copy of all data (`PortableExports`) | 36 passed |
| Moves, control-plane migrations, review fixes of S1.03 | 22 passed |
| Phone gate, contracts in the worker, data design, job policy | 1,018 passed |
| Isolation, the new and changed addresses only | 22 passed |
| Web: the console's folder, and the pages of leaving and of the copy | 77 and 30 passed |
| Text gate, integration shards | no failure |

Not run here: the browser tests, the install test and the full isolation suite. The full CI has not run on this head and must be green before the merge. Real S3 was not tried.


---

# Second look: `08a774dd15aa87d1f8f04e9790f3f444e276d5f9`

Reviewed: the ten repairs and what they touch (`0cdfa306e..08a774dd1`), joined with `main` (`32c6e2ef`) and #516 (`23c79138`). The verdict at the top belongs to the first head.

**Verdict: DO NOT MERGE YET `08a774dd15aa87d1f8f04e9790f3f444e276d5f9`.** All ten findings of the first look are repaired, and every fault put in on purpose is now noticed. High 0, Medium 0, Low 4. Two of the four, (a) and (b), are what is left of R-3721: unlikely, but they concern the loss of data,
and that holds the merge whatever its grade. Their repair is small, mostly words. Nothing else holds it; after that, #516 first and the full CI green on the new head.

| No | Now | How known |
|---|---|---|
| **R-3720** | **Repaired**, also the part that was left to the coordinator. A move holds a lock of the control database for as long as it runs; page, ending and command ask for it | Run, with the scenario of the first look: while the move is held elsewhere the page no longer says "cut off" and ending is refused (409). With the lock gone it can be ended, and the customer keeps everything |
| **R-3721** | **Repaired but for two limits.** File store, backup folder and exchange folder carry the mark of their installation; another's, an unreadable one or none stops the deletion before anything is touched. A backup nobody can open always stops. Two installations of one machine with one bucket are refused. Taking a store over needs a platform administrator, a code and a reason, and is logged. The limits: (a) and (b) | Builder's tests, read, two of the new faults below |
| **R-3722** | **Repaired.** Every file of the backup folder is looked at and known by its first bytes. What is no backup is named on the page and counted on the certificate; with the customer's code in its name it stops the deletion | Builder's test, read |
| **R-3723** | **Repaired.** Seven days, asked on the page, at the start and at the point of no return; an old approval does not block a new request | Builder's test, one of the new faults below |
| **R-3724** | **Repaired.** Said in the closing form and in the runbook; a role can be given and approved on the page of the copy. The right to make copies alone gives nobody a role: the ordinary checks of giving and approving apply, and any other waiting change is "not found" there. One limit: see (c) | Builder's test, read down to the checks |
| **R-3725** | **Repaired** | Builder's test |
| **R-3726** | **Repaired.** The five faults of the first look were put in again, and five new ones (the mark is not asked; a backup nobody can open counts as the customer's; the age of the approval is not asked; two in the move), one at a time: **each of the ten is noticed** by exactly one test | Run |
| **R-3727** | **Repaired.** A backup gets its name when it is complete | Builder's tests; backup, restore drill, test copies and releases run (26) |
| **R-3728** | **Repaired.** Eight contents side by side, written in order; who may take a file is still asked one after the other. Sizes are stated | Read; the copy's suite |
| **R-3729** | **Repaired.** The certificate says that no exchange folder is known instead of "0" | Read, one of the faults below |

## Low

- **(a) and (b), hold the merge:** two limits of the mark of an installation (R-3721). Details with the coordinator.

For later:

- **(c) Giving a role to a closed customer's person takes three people, not two.** Who gives a sensitive role does not approve it, and who gets it does not either (`OwnGain`). A customer with exactly two people, neither of whom has the HR and payroll roles, still has to be opened again. Closing form and runbook should say it.
- **(d)** An approval older than seven days still stands as approved on the page of the requests and in the customer list (`PlatformRequestStore.ListAsync`, `PlatformCustomers`), though it is good for nothing any more. Read.

## Suites run on this head

| Suite | Result |
|---|---|
| Unit, architecture | 3,027 and 103 passed |
| Closing, deletion, move, mark (`Offboarding`) | 21 passed |
| Copy of all data (`PortableExports`) | 38 passed |
| Moves, exact rights of the logins, phone gate, contracts in the worker, data design | 1,020 passed |
| Backup drill, test copies, releases across customers | 26 passed |
| Vendor's console | 46 passed |
| Isolation, the new and changed addresses only | 25 passed |
| Web: the console's folder and the page of the copy | 96 passed |
| Text gate, integration shards, syntax of the changed scripts | no failure |

Not run here: the browser tests, the install and upgrade tests (their scripts were changed: run the manual `release` workflow before the next release), the full isolation suite, real S3.

---

# Third look: `0e89af7f6867320bf35442773300e3c474635ae0`

Reviewed: the repair (`589a94b50`), the scope list after it (`0e89af7f6`) and the join with #532 (`71bdd692`; it holds #516). The join brings in nothing that is neither in #532 nor in the repair (compared file by file). #532 itself was not reviewed here.

**Verdict: MERGE `0e89af7f6867320bf35442773300e3c474635ae0`**, after #532 and once the full CI is green on it. High 0, Medium 0, Low 0 among the points named here.

| Point of the second look | Now | How known |
|---|---|---|
| (a) and (b), what was left of R-3721 | **Both repaired as proposed.** Details with the coordinator | Builder's tests, read, three faults put in on purpose: each noticed |
| (c) three people, not two | **Repaired.** Closing form, page of the copy and runbook say it, in English and Urdu; the test now also shows that who gets the role cannot approve it | Builder's test, read |
| (d) an old approval shown as approved | **Repaired.** One rule for what a person sees and for what counts as open, on the page of the requests and on the customer's page. It covers the approvals that are good only for a time (deletion, move, resetting the clock of a licence); the others are unchanged | Builder's tests, two faults put in on purpose: each noticed |

## Suites run on this head

| Suite | Result |
|---|---|
| Unit, architecture | 3,112 and 103 passed |
| Closing, deletion, move, mark (`Offboarding`) | 21 passed |
| Copy of all data (`PortableExports`) | 43 passed |
| Vendor's console | 46 passed |
| Moves, rights of the logins, licences, releases on the console | 19 passed |
| Test copies and restore drill | 14 passed |
| Web: the console's folder, the pages of the copy, texts of the pages | 116 passed |
| Text gate, integration shards | no failure |

Not run here: the browser tests, the full isolation suite, the install test (the builder ran it on this state, SaaS profile), the upgrade test, two installations on one machine, real S3. The scripts of the installation are part of this change: run the manual `release` workflow before the next release.
