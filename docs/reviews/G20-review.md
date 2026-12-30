# Review of G20: continuous backup copy (CR-240)

# Second re-check of 2026-12-30, head `2755927c59cf9b8ad08a5b9ec92243391eb94380`

**Verdict: merge.** Both findings of the first re-check are repaired; nothing new was found. The verdict is about G20 only: the branch is joined with #532 (`71bdd692`), which is not in `main` yet, so merging #525 brings #532 with it. #532 has its own reviews and was not looked at here.

| No. | State | How it was tried (run) |
| --- | --- | --- |
| R-3877 (a restore gave back less and said it passed) | Repaired | The three cases again, with `--bring-back`: table below |
| R-3878 (a database marked as deleted stopped everything) | Repaired | Two marked ones, one with a blank in its name: trial, daily trial, `--bring-back` of another database and daily backup name them, leave them out and pass. Marked and needed (the one asked for, one a customer uses, the control database): refused with its name |

| Asked for | Written until then | First re-check | Now |
| --- | --- | --- | --- |
| A moment inside a gap | 1, 2 | 1, "passed" | refused, names the moment it reaches to the fraction of a second; asked for exactly that: row 1 |
| The same after the new base copy | 1, 2 | not tried | refused, the same moment |
| `latest` right after a gap | 1, 2, 3 | 1, "as of latest" | row 1, a line that work after that moment is missing, "as of" the moment that really came back |
| A moment whose last piece was not handed over | 1, 2 | 1, "passed" | refused; after the next complete copy: rows 1 and 2 |
| `latest`, copies in order | all | all | all, "as of" the moment of the copy |

**What the repairs touch, tried again:** two base copies within the hour with one copy an hour left; more than half of the limit waiting; a moment after the last work; wrong password; wrong and missing `ERP_SECRETS_KEY`; a rebuild over a place in use; two gaps one after the other (refused, with the last good moment). All in order.

**Runs**
| What | Result |
| --- | --- |
| Sections 10a and 10b alone, unchanged, with stand-in hosts | 64 checks pass. Three runs before it passed 10a and the new R-3877 checks too, and stopped later only because my stand-in had no store for the daily backup; no random failure in four runs |
| The same with two faults of my own: every copy says it is complete; the restore does not ask | both noticed |
| Release run 52680695054 on this commit (looked at) | seven jobs green, 245 checks on a real virtual machine, the new cases among them |

**Not run:** the whole `two-instances-test.sh` by me (the run above is on the same commit and on a real machine), the .NET suites, a real provider, large sizes, the required CI checks.

---

# Re-check of 2026-12-29, head `1cea5e044322085fd641b2b51fd38422072d86d2`

**Verdict: do not merge yet.** All ten findings are repaired as described below, each tried again. One repair (R-3748, point 1) opened a new hole of medium weight. It is small to close. One low finding is new, too.

## New finding (Medium): a restore passes, although work before the moment asked for is missing
(Belongs to R-3748; the numbers up to R-3749 are used up, the coordinator gives it one.)
- **Cause.** When the log ends before the moment asked for, `restore.sh` now asks `whole`: was the last piece that is there replayed? If yes, it takes the moment as reached ("nothing was written in between"). But a copy can itself lack the end of the log, and then the last piece that is *there* is not the last one *written*:
  1. log was thrown away at the end of a long outage, or because the disk was nearly full (the first copy afterwards);
  2. the last piece was not handed over within a minute. That copy goes out all the same and is reported as failed, but the restore uses it like any other.

  Neither the gap nor the missing piece is noted in the copy (`about`), so the restore cannot know.
- **How I know: run,** both cases, with `--bring-back`:

| Case | Asked for | Written until then | Came back | Answer |
| --- | --- | --- | --- | --- |
| Limit reached, storage back, one copy | a moment inside the gap | rows 1, 2 | row 1 | code 0, "as of <the moment asked for>" |
| The same | `latest` | rows 1, 2, 3 | row 1 | code 0, "as of latest" |
| Last piece not handed over | a moment after row 2 | rows 1, 2 | row 1 | code 0, "as of <the moment asked for>" |

  The only trace is the line "the last work in it was confirmed at …" with an earlier time. The first head refused the first and the third case ("the log reaches until … only"); `latest` was wrong there, too (read).
- **What it means.** Step 8b then puts a customer's database into service that lacks confirmed work, and says the opposite. This happens just after a fault, when restores are needed.
- **Repair.** Write into `about` whether the copy is complete, and the gap when there was one. When the log ends before the goal and the copy is not complete: take the next complete copy if it holds the log without a hole, else refuse and name the moment it does reach. `--at latest` must say
  that moment, not "latest". Test: leave the limit low, ask for a moment inside the gap; stop the archiver, copy, ask for a moment after the last commit.

## New finding (Low): one invalid database stops every restore and every daily backup
- **Cause.** PostgreSQL marks a database invalid before it drops it. When the moment asked for lies inside a drop, or a drop was cut short in the running server, that database stays with `datconnlimit = -2` and lets nobody in. `restore.sh` reads every database in full and `backup.sh` counts the rows
  of each: both then fail as a whole.
- **How I know: run.** `two-instances-test.sh` itself failed on it: "erp_r_acme_… cannot be read in full … Use DROP DATABASE to drop invalid databases", in section 10a, where the database brought back is dropped in the same second as the next copy. So the release test fails at random. With an invalid database in the
  running server: trial, `--bring-back` of another database and daily backup all refused.
- **Repair.** Leave databases with `datconnlimit = -2` out, with a line that names them; refuse only when it is the control database, the one asked for, or one a customer uses. In the test, two seconds between the drop and the copy.

## The findings again
| No. | State | How it was tried |
| --- | --- | --- |
| R-3740 | Repaired | Tried again; details with the coordinator |
| R-3741 | Repaired | Limit left low, storage away, folder full, storage back, only the timers' units: the folder is emptied, a new base copy and a complete copy follow by themselves |
| R-3742 | Repaired | The share stopped during a copy: no lock left. After a kill, also of a run that has the place alone: the next runs work and clean. The lock of a living program stays. The daily check asks when the place was last cleaned |
| R-3743 | Repaired | Older place, on and off: `archive_command = /bin/true`, no piece waits |
| R-3744 | Repaired | The folder belongs to root; the database user can lay no link there |
| R-3745 | Repaired | Endless file: refused, nothing left behind, on the installation's own disk. A pipe nobody writes into: ended |
| R-3746 | Repaired | First copy cut short: timers and watch are there, no lock, no false alarm in the first six hours, an e-mail after eight; the timer's next run completes it |
| R-3747 | Repaired | New place as the runbook says: works. Wrong password: one sentence. Steps 13 and 14 read |
| R-3748 | Point 2 repaired, point 1 see above | Two base copies within the hour, thinned to one copy an hour: the moment comes back. Also with more than half of the limit waiting |
| R-3749 | Repaired | A production without a copy counts once a place is filled in or a customer works there. Section 10b notices all six faults I put in (below) |

## What was run for the re-check
| What | Result |
| --- | --- |
| Package of this commit | built |
| Release run 52536867567 on this commit (not mine; looked at) | all seven jobs green, 233 checks on a real virtual machine |
| `two-instances-test.sh` with it, in a container | first run: stopped in section 10a by the low finding above. Second run, with two seconds of pause after that drop and nothing else changed: 231 checks passed in 22 minutes |
| Sections 10a and 10b alone, unchanged and with six faults of my own | unchanged 53 checks pass; each of these is noticed: moment noted too late, incomplete copy counts as complete, log dropped too early, base copies deleted at once, no hourly copies, and the one for R-3740 |
| `TenantDomainTests`, `PlatformCommandLineTests`; architecture tests | 11 of 11; 102 of 102 |

Small and no reason to wait: the scripts now refuse the same storage login twice, the daily backup included. Where both installations share one today, the daily backup stops with that sentence after the update until step 8 is done. It belongs in the release notes.

---

# First review

**Reviewed:** pull request #525, head `1c328775e597019c2afb45e5d12c9f5d9b10394a` against `main` (`ba07a7f1`), 2026-12-29. Fresh review (class B: keys, logins, backups); the reviewer built none of it. No product code was changed.
**Verdict: do not merge yet.** Two high findings (R-3740, R-3741) and six medium ones (R-3742 to R-3747). The design is sound (PostgreSQL's own log and base copy, carried by restic); what fails is mostly what happens after a fault.

"Run" = seen in a trial; "read" = from the source only.

## Findings

| No. | Weight | In one sentence |
| --- | --- | --- |
| R-3740 | **High** | Details with the coordinator |
| R-3741 | **High** | Once the waiting log has reached its limit, the copy never starts again by itself, also when the storage answers |
| R-3742 | Medium | A copy cut short leaves a lock at the storage: from then on nothing is cleaned there, every check says "ok" |
| R-3743 | Medium | Switched off on a place made by the release before, the log piles up on the database's own disk until the database stops |
| R-3744 | Medium | Root writes and reads through a folder that belongs to the database server's user (against R-3219) |
| R-3745 | Medium | A service user of `test` can make root fill the machine's disk, and so stop `prod` |
| R-3746 | Medium | The first copy is ended after 30 minutes; with many files it cannot be switched on, and a second try is refused |
| R-3747 | Medium | The runbook's way out of a damaged storage does not work |
| R-3748 | Low | Two cases in which a moment of the last 14 days does not come back, or comes back with less than was said |
| R-3749 | Low | Tests that do not notice a fault, and small gaps of the check and the runbook |

### R-3740 (High): details with the coordinator

### R-3741 (High): a full folder is never emptied, so the copy never goes on
- **Cause.** `continuous.sh --run copy` deletes only pieces older than the base copy before the last one. After an outage the folder `log-out` is full of younger ones, so it stays at its limit, and `keep-log` throws every further piece away, the ones
  a new base copy needs among them. `--run base` then ends with "log was thrown away meanwhile", notes no base copy, and nothing ever becomes old enough to be deleted. The same happens without any outage when one or two days write more than 10 GB of log
  (a large import, an upgrade), and when the disk has less than a tenth free because of these pieces.
- **How I know: run.** Limit 60 MB in place of 10 GB, storage away, 120 MB of log written, storage back. Five rounds of what the timers run: each copy "succeeds", each base copy fails, 74 MB wait, gap yes, no complete copy. `--start yes` again fails, too.
  Only `--stop yes` and then `--start yes` helps; the runbook does not say so. It says "goes on by itself, with a new base copy" (step 8a), as does R-3393.
- **Why the test is green.** Section 10a sets the limit from 1 back to 10,000 MB before it looks whether the copy recovers: it takes away the very state it wants to test.
- **What it means.** The alarm does come, every day. But the production stays without a continuous copy until somebody finds the way out, and each hour a base copy of all databases is sent for nothing.
- **Repair.** When there is a gap and the copy just made holds the waiting pieces, delete all pieces it sent before the new base copy begins. That copy must then be kept from the hourly thinning (a tag of its own), because later ones no longer hold these
  pieces. Test: leave the limit low, bring the storage back, start only the two units, expect a complete copy. The e-mail should say why log was thrown away (limit, or the disk nearly full); today that stands in the database's log only.

### R-3742 (Medium): a lock left at the storage stops the cleaning, and nobody is told
- **Cause.** restic 0.16.4 (Ubuntu 24.04) does not remove its lock when it is ended by a signal. That happens at a restart of the machine, at the time limit (`RuntimeMaxSec`), at `--stop`, and in a crash. Later copies do not mind; `forget` and `prune` need
  the place for themselves and refuse. Nothing in the scripts or the runbook removes such a lock (`restic unlock`).
- **How I know: run.** The installation's share was stopped during a copy, as a restart does: one lock left. The next copy: fine. The next daily base copy: exit code 1, "repository is already locked … the `unlock` command can be used"; the same 90 minutes later, and after `restic unlock` all is well. `check.sh`: "ok" for the
  copy, "ok" for the base copy, "ok" for the watch.
- **What it means.** From the first unlucky restart nothing is deleted at the storage any more: the cost grows, and people who were erased stay longer than the 16 days R-3392 promises. A lock left by a job that has the place for itself (`check` and `prune`, on Sundays) stops
  the copies, too (run: the next copy fails, after `restic unlock` it works); the alarm then comes, and the way out stands only in restic's own line. After a first start that was cut short, `--start yes` is refused for the same reason (run).
- **Repair.** `restic unlock` at the beginning of each base copy, under both locks of this machine: it removes only locks that are stale (a dead process of this machine, or half an hour old). Note the last successful cleaning and let the daily check ask for it. Say in the
  runbook that erased data goes with the weekly cleaning, so after up to about 23 days: `forget` alone removes no data.

### R-3743 (Medium): switching off fills the database's disk on an older place
- **Cause.** `--stop yes` deletes `z-erp-continuous.conf`. New places have `archive_command = '/bin/true'` in `erp.conf`; a place made by the release before has not, and `instance.sh` never changes an existing `erp.conf`. There `archive_mode` stays on until the
  next restart with an empty `archive_command`: PostgreSQL then keeps every piece.
- **How I know: run,** on a place without the two lines, switched on with the restart the script asks for, then off: `archive_mode=on`, `archive_command=` empty, all 12 pieces written afterwards waiting in `pg_wal`. The script had said "no continuous copy any more".
- **Repair.** Write `archive_command = '/bin/true'` into that file instead of deleting it. Test it on a place without the two lines.

### R-3744 (Medium): root follows what the database server's user can lay down
- **Cause.** `/etc/postgresql/16/<name>/conf.d` belongs to `erp-<name>-db`. `--start yes` runs, as root, `cat z-erp-continuous.conf`, `> z-erp-continuous.conf.new`, `mv` and `chown` there, and appends to `pg_hba.conf` in the folder above.
- **How I know: run.** With a link in the place of `….conf.new`, root overwrote a file of root's and gave it to the database user; with a link in the place of `….conf`, root copied a file only root may read to where the database user reads it. From inside the
  server's own unit the link cannot be laid (`/etc` is read-only there; run), so it takes a program of that user outside the unit.
- **Repair.** Make the new file in a folder of root's and move it into place; never read the old one through a link (`runuser` as the server's user, or refuse when it is not an ordinary file). Or let the folder belong to root, readable for the server's group.

### R-3745 (Medium): `test` can fill the machine's disk
- **Cause.** The secret store is read with `runuser … cat` into `/var/lib/erp-backup/<name>.continuous/work`: on the machine's disk, without a limit of size, for up to 30 minutes. The service user owns the folder of the secret store and may put a link there.
- **How I know: run.** `erp-test` linked its secret store to `/dev/zero`: 6.6 GB on the machine's disk after 5 seconds. At that speed 145 GB are full in about two minutes, every five minutes again. The separate disk of `test` exists to make this impossible.
- **Repair.** Put the work folder on the installation's own disk (`/srv/erp-<name>/…`, root's, mode 700, as `backup.sh` does) and stop at a sensible size (`head -c`, then refuse).

### R-3746 (Medium): the first copy has 30 minutes
- **Cause.** The files travel with `--run copy`, whose limit is 1,800 seconds; only the base copy has six hours. The timers are written after the first copy. The runbook says that the first copy "takes as long as they need to travel" and plans with 100 GB of files: at 100 Mbit/s that is more than two hours.
- **How I know: run** with a small limit and a slowed upload: "Terminated", no timer, no watch, no complete copy, one lock left; `--start yes` again ends at the lock (R-3742). The same threatens later after one large import of files.
- **Repair.** Six hours for the first copy, and for one after a long outage; write timers and watch before it.

### R-3747 (Medium): the runbook, followed word by word, ends in a refusal
- **Damaged storage (run).** "Name a new one in `backup.env` and run the command of point 2 again" ends with "the other place does not answer": the script makes a new store only while its own list of base copies is empty. `--stop yes` first helps. Repair the script (another place = a new list) or the text.
- **Wrong or missing password at a restore (run).** `restore.sh --at …` ends with 20 lines of a Python error; restic's own sentence stands above them. On the day the machine is lost, that must be one clear sentence. A wrong or missing `ERP_SECRETS_KEY` is answered well, and nothing is changed.
- **When the e-mail came** names neither a full folder (R-3741) nor a lock (R-3742).
- **Step 14** does not say that the old machine must stay off, or the storage's login be changed: if it comes back, both write into one place under one name, and `--at latest` takes whichever was last (read).
- **Step 13** does not name the timers of the continuous copy when it was switched on for `test` (read; the test disables them itself).

### R-3748 (Low): a moment that does not come back as promised
1. **The refusal names a moment that loses the last work (run).** "The log reaches until 10:19:25 only … Take that moment": the last row was confirmed at 10:19:25.597. `--at "10:19:25"` passes, and that row is missing. Name the next full second, or `latest`.
2. **Two base copies within one hour (run)** (`--start yes` run again near 23:15, or the repair after a gap): after three days only one copy an hour is left, and it holds the log since the base copy before the last one. A moment before both, in the same hour, can then not be
   reached: "could not locate required checkpoint record". Repair: count only base copies at least two hours apart when pieces are dropped.

### R-3749 (Low): what the tests do not notice, and small gaps
- **Faults put in on purpose, section 10a of the test (run):** unchanged 22 checks pass; "the database keeps its log for ever instead of throwing it away" is noticed. **Not noticed, 22 checks pass each time:** the moment of a copy is noted
  after it instead of before (the copy then claims work it does not hold); a copy without its last piece of the log counts as complete; the check for thrown-away log at the end of a base copy is missing; the log since the last base copy only is kept; every older copy and base
  copy is deleted at the storage at once. The last one needs a test above all: it is the promise of 14 days. Sections 12a and 12b were not run with these faults.
- **A production without a continuous copy** (switched off, or forgotten after a rebuild) is a "note" that does not count: the Monday e-mail says "everything in order" (run). That is right before the first real customer only. Let it count once the copy had been on, or once a customer works there.

## What was looked at and is in order
- **Encrypted before it leaves (run, read).** Log, base copies, files and secret store leave only through restic. The place holds nothing readable. `ERP_SECRETS_KEY` and `ERP_BACKUP_KEY` are not in it. The password is in `backup.env`, which goes into the vault; the daily check asks for a new copy after `RESTIC_REPOSITORY_CONTINUOUS` was filled in.
- **No key in sight (run).** Password and login were searched in all command lines during a base copy and a copy, in the units, in the journal, and as `nobody` in `/etc`, `/var`, `/srv` and `/run`: not found.
- **Two installations (run, read).** Place, lock files, timers, notes and share are named by the installation. The same place in another spelling is refused, because each has its own password.
- **The storage does not answer (run).** People go on working; the pieces wait; beyond the limit they are thrown away and none stays in `pg_wal`.
- **The alarm (run).** It comes after 30 minutes, once, and says when it is over. With the watch's timer dead, the daily check says so; with both dead, the missing Monday e-mail does.
- **Going back (run).** To a moment and to `latest`; a rebuild over a place in use is refused; the secret store is opened with the key before anything is put in place.
- **Retention (read).** `--keep-within` counts from the newest copy, not from today: after a long standstill the last good copies stay.
- **A copy by hand beside the timer** waits and is made afterwards (run). A second base copy ends at once (read).
- **`tenant domain make-first` (run, read).** Only an address of this customer that is served; UAT and sandbox addresses are untouched; audited; the old one stays served and can be removed.

## What was run
On Ubuntu 24.04 in containers with systemd (4 processors, PostgreSQL 16.16, restic 0.16.4), with the product's own `instance.sh`, `continuous.sh`, `keep-log`, `restore.sh`, `backup.sh`, `check.sh`; the hosts were stand-ins where only the copy was looked at.

| What | Result |
| --- | --- |
| Package of this commit (`build/release/package.sh`) | built |
| `two-instances-test.sh` with this package | passed, 192 checks in 18 minutes (in a container; the two checks that need a real machine are left out) |
| Section 10a of it alone, unchanged and with six faults | 22 checks; one of six faults noticed (R-3749) |
| `TenantDomainTests`, `PlatformCommandLineTests` | 11 of 11 |
| Architecture tests | 102 of 102 |
| Own trials: folder full, lock left, switched off on an older place, planted links, endless file, first copy cut short, new place, wrong keys, moments | as in the findings |

**Not run:** a real provider; sizes above 1.5 GB; a real virtual machine (no `/dev/kvm` here); the required CI checks (`[skip ci]`).
