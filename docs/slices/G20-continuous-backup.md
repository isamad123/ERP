# G20 Continuous backup copy to another provider (CR-240, Release 1)
Status: **APPROVED** (standing ruling CR-083; the product owner's decision R-3369 of 2026-12-28; part G20 of `docs/slices/release-1-gaps-parts.md`). Register numbers R-3390 to R-3399.
Release: 1.        Class: **B** (keys, all data of all customers). A fresh review before the merge.        Model: **Opus, high effort**.
Requirements: NFR-17 (recovery point 15 minutes, recovery time 4 hours, files included); go-live checklist G6.
Builds on: CR-229 (named installations, `build/release/server/`), R-3214 (the daily backup), R-3219 (root follows nothing a service user can write).

## Goal (plain language)
When the server is lost at 16:20, the work of the customers until about 16:15 comes back from another provider, not only that of last night. When somebody deletes something by mistake at 10:14, one customer can go back to 10:13.
When the copying stops, a person gets an e-mail within the hour.

## Decisions
| | Question | Recommendation (stands, CR-083) |
| --- | --- | --- |
| Q1 | Which program? | **PostgreSQL's own base copy and log, carried by restic**, the program that carries the daily backup already (BSD-2-Clause). pgBackRest (MIT) was looked at: it runs as the database server's user, so the storage's login and the encryption password would be readable from inside the database server, and it can carry neither the files nor the secret store. With restic only root reads both (R-3390) |
| Q2 | How often? | Every 5 minutes the server closes the open piece of the log and the new pieces, the changed files and the secret store go out together. At most about 10 minutes are lost while the storage answers (R-3391) |
| Q3 | Base copy | Every day; read once in full, but only what changed is stored. A restore needs one base copy and at most a day of log |
| Q4 | How long? | Any moment of the last 14 days. The daily backups stay beside it (14 days, 8 weeks, 12 months): they are made in another way, so one fault does not spoil both (R-3392) |
| Q5 | The storage does not answer | Production goes on. The log waits on the server's disk, up to 10 GB and never into the last 15 percent of the disk; beyond that it is thrown away, an e-mail says so, and a new base copy is made by itself when the storage answers again. The database never stops because of its backup (R-3393) |
| Q6 | Where? | A place of its own at the storage, never that of the daily backup or of another installation; named in `backup.env`. No provider's name or address in the code |
| Q7 | For whom? | Installations with a name on Ubuntu 24.04. Meant for `prod`; possible for `test` |
| Q8 | The first address of an existing customer | One operator command makes an address that is served already the first one; the old one stays served (R-3396) |

## Build
1. `server/keep-log`: the program PostgreSQL gives each finished piece of its log to. Puts it, compressed, into `/srv/erp-<name>/log-out`; throws away instead of filling the disk (Q5). It knows no login and no key.
2. `server/continuous.sh`: `--start yes` (checks, first base copy, timers), `--stop yes`, and what the timers run: `--run copy` every 5 minutes, `--run base` every day.
3. `server/restore.sh --at <time>|latest`: with `--trial yes` in a database server of its own beside the running one: base copy verified against its own list, log replayed to the moment, every page checked, every database read in full,
   secret store opened with the key. With `--bring-back <database>` it puts that one database as of then beside the one in service, for `put-in-service.sh`. With `--rebuild yes` on a new machine.
4. The alarm: `check.sh --watch` every 15 minutes: an e-mail when the last complete copy is older than 30 minutes, again every day, and one when it is over. The daily check shows the copy, the base copy and the last trial.
5. `instance.sh`: what the copy needs from the database server, so switching it on later needs no restart.
6. The set-up scripts for one server, small repairs: the search for the addresses has a time limit and the daily check knows when it last ended; an operator program's writable folders are checked from the inside before it starts.
7. `tenant domain make-first --tenant --host` [as], with tests.
8. Runbook: switching on, what it costs, going back one customer, the lost machine; go-live checklist G6.

## Rules
- The storage's login and the password are read by root only; everything is encrypted before it leaves the machine.
- Nothing a service user can write is followed, sourced or executed by root (R-3219).
- `install.sh` is not touched (part X2 works on its secret store).

## Acceptance (in `two-instances-test.sh`, on real Ubuntu 24.04)
- Rows written before a moment are there after going back to it, later ones and a deletion are not.
- A database server is killed and its disk deleted; the installation comes back from the storage alone with the work up to the last copy, and a person signs in.
- With the storage gone, production answers, the alarm's e-mail comes, and the copy goes on by itself afterwards; also after log was thrown away.
- The database server's user cannot read the storage's login or password; the storage holds nothing readable.
- Measured: memory, processor and duration of a copy and of a base copy, written into the runbook.
