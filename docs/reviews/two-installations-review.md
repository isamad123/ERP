# Review of CR-229: production and test on one Ubuntu 24.04 server (#502)

**Reviewed head:** `cf03842a7a8809836622c1e2fbcd7e1f8f90c2ff`. Class B (keys and logins). Fresh review; the reviewer built nothing of it. Rows R-3208 to R-3219.

**Verdict: DO NOT MERGE YET.** Three high and five medium findings. The design is right (a system user, database server, keys and folders for each installation; refusals before anything is changed), and an ordinary single
installation is unchanged. But the runbook as written leads to a backup nobody can open (H1), and in two ways the separation does not hold yet when somebody has taken over `test` (H2, H3).

This repository is public. For open weaknesses (H2, H3, M4, M5, L1) this document gives the subject only; how, where and the remedy went to the coordinator in the reviewer's last message. They can be written out here once repaired.

## What was run
A new Ubuntu 24.04 machine with systemd in a container, the package built from the reviewed head, and the runbook followed by hand: steps 1 (SSH), 3, 4, 5, 6, 7 (without Let's Encrypt), 8 and 9, a restart of the machine.

| Check | Result |
| --- | --- |
| SSH step: root and passwords refused, the new user gets in; a wrong key shows itself while the first window is open | passed |
| Both installations installed, healthy, and back after a restart | passed |
| Sixteen keys and passwords searched for in the journal, all logs, the installer's output, unit settings and files everybody can read | not one found |
| Files of one installation read by the system users of the other | none with content |
| Certificate proof path: served for the configured names only, an unknown name gets no answer | passed |
| Backup, trial restore, the scheduled backup | passed; the trial fails, as it should, with a wrong key |
| The builder's `two-instances-test.sh` on a second clean machine | passed, 94 checks (machine without a disk speed limit and without the browser's AppArmor rules) |
| Single installation: `install-test.sh`, on premises and SaaS | passed, both |
| Single installation: `upgrade-test.sh`, SaaS | way back after a failed upgrade passed; the comparison after the upgrade stops at one table: see "Not from this change" |
| Private addresses, domains or names of the owner in the change | none |

## Findings
### High
- **H1. The vault copy is made before the keys exist** (`single-server-ubuntu.md`, steps 5, 6 and 8). Step 5 says "copy the settings to the vault now". At that moment `ERP_SECRETS_KEY`, `ERP_BACKUP_KEY` and the owner's password are
  still empty: `install.sh --generate-keys yes` makes them in step 6, and the storage login is added in step 8. No later step says to copy again; only one line of the installer's output does. Run: a restore with the step 5 copy fails
  (`the secret store of the backup does not open`). Whoever follows the steps loses everything with the machine, although the backups are good, and the monthly trial does not notice, because it uses the key on the machine.
  *Recommendation:* the copy as the last act of step 8, with a check that the key is in it, and a trial that uses the vault's copy. The command itself writes binary data through `>`: Windows PowerShell 5.1 is known to spoil
  that (not run), so make the file on the server and fetch it with `scp`, or say "WSL or Linux only".
- **H2. Separation of the running services** (`instances.sh`, `instance.conf`). Not closed in every moment. Run. Details with the coordinator.
- **H3. "Test can never fill the machine's disk"** (`instance.sh`, runbook "Sizes" and step 12) is not true yet. Run. Details with the coordinator.

### Medium
- **M1. The whole machine depends on test's disk** (`instance.sh:51`). The line in `/etc/fstab` has no `nofail`. Run: with `test.img` missing, the next start ends in emergency mode: production, its database, nginx **and SSH** are down, and only
  the provider's console helps. The runbook itself suggests that `test` "leaves the machine" to make room, but has no steps for it. *Recommendation:* `nofail` (tried: production comes back, only test stays off), and a section
  "Remove test for good" (services, timer, `fstab`, image, users, nginx, inner firewall).
- **M2. A second customer's address never gets a certificate** (`proxy.sh`, the last loop; runbook step 7, "One more customer"). Run: once a certificate exists, `proxy.sh --customers a,b` says `https is open for a,b` and prints no
  certbot command, but the certificate holds only `a`; browsers refuse `b`. *Recommendation:* compare the names in the certificate with the names asked for. Check also that certbot does not stop at a question when a session runs it.
- **M3. Nobody has run this on a virtual machine yet, as far as the pull request shows.** The job `two-installations` has never run on GitHub. A container does not show the browser's AppArmor rules, the memory protection and the disk
  speed limits as a rented server has them. *Recommendation:* start the workflow `release` on this branch and put the run number into the pull request before the owner's session begins.
- **M4. An operator program and the rule R-3219** (`migrator.sh`). The rule does not hold in one case. Run. Details with the coordinator.
- **M5. The limits of `test`** (runbook "Sizes", "can never starve"). They can be left in one way. Run. Details with the coordinator.

### Low
- **L1.** Three smaller points of separation (`backup.sh`, `proxy.sh`). With the coordinator.
- **L2.** `install.sh` does not refuse a settings file **without** `ERP_INSTANCE` on a machine that has named installations. Run: exit 0, and the running `test` is broken, because its folders then belong to another user.
- **L3.** The daily check does not notice when the inner firewall is not loaded, and the hosts start without it. Run: rules removed, no line about it.
- **L4.** `backup.sh` and `restore.sh` do not look at the free space first. For `prod` the work folders lie on the disk of the production database, so a trial restore can fill it. The 50 GB rule in the runbook is the only guard.
- **L5.** The installer's closing hint for a named installation starts the operator program directly, not through `migrator.sh`, against R-3219.
- **L6.** `mail-setup.md` shows the relay's password typed into a command line: it stays in the shell's history. Read it with `read -rs`.
- **L7.** Missing words for the session that follows the runbook: how it uses a key with a passphrase (`ssh-agent`), and what an SFTP store needs (root's key, the host's fingerprint).

### Nits
- `check.sh` says "switched off on purpose" for `prod` too. For production that deserves a `LOOK`.
- The installer prints `find: write error` beside its refusal of a folder others can change.
- `machine.sh` stops with no reason shown on a machine without IPv6, because Ubuntu's nginx does not start there (seen on the test machine).

## Not from this change (main)
- **The upgrade rehearsal fails on `main`'s own content.** `itg.import_templates: 5 rows before, 9 now; 1 old rows changed`. S1.87 (`3f00fe4f`) gives customers of an earlier release the new column "pay group" in the employee import, on
  purpose, but `EXPECTED` in `build/release/test/upgrade/snapshot.py:57` still says that old rows stay as they are. #502 touches neither. The table needs a `changes` line that names the row and the columns, with the reason; then the rehearsal must run to
  its end again. Every other table and total was the same or as expected; the steps after the comparison did not run.

## Is the runbook understandable?
Yes: short, in order, every step says what must come out, and it is honest about one machine and a day of lost work. H1, M1 and M2 are the places where following it exactly goes wrong.

## Steps nobody has carried out, as far as this review can see
A rented server and its provider's first login; the outer firewall switched on (only its rules were made here); real DNS names and certificates of Let's Encrypt and their renewal; a store at another provider; a real mail relay;
the console through the tunnel from a Windows computer; Ubuntu's own nightly updates of the database; an update of `prod` by step 11; a loss of `prod` (the test rebuilds `test`); days of work at the sizes named "estimated".
