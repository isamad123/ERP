# Runbook: production and test on one Ubuntu 24.04 server (CR-229, R-3208 to R-3219, R-3320 to R-3328; CR-240, R-3390 to R-3397, R-3740 to R-3749)

For the person, or the assistant session on the owner's computer, that sets up one rented server with **two separate installations**: `prod` for real customers and `test` for trying things out. Every step is a command
to run over SSH. Steps 3 to 11 are the scripts of the release package (`deploy/server/`), and `build/release/test/two-instances-test.sh` runs the same scripts from the first step to the rebuild after a loss.

## What the owner must have ready
Prices are rough classes of December 2026, without tax; look at the provider's own page before ordering.

| What | In plain words | About, a month |
| --- | --- | --- |
| **The server** | One rented virtual server: 6 processors, 12 GB of memory, 200 GB of disk, Ubuntu 24.04, x86-64. You get an address of numbers (IP) and a first password | 7 to 15 € |
| **Names in the DNS** | A domain of your own (you probably have one) and the login of the place where its entries are kept. Before step 7, four entries of the type A point to the server: for example `app`, `console`, `test`, `test-console` | 1 to 2 €, the domain |
| **A mail account for sending** | A "relay" (SMTP) of a mail provider with your domain set up in it (they tell you which DNS entries: SPF, DKIM); two logins, one for production and one for test. A server that sends mail by itself lands in the spam folder | 0 to 20 € for 10,000 e-mails |
| **Backup storage elsewhere** | Storage at **another provider** than the server's, S3-compatible or SFTP, in three separate places (production, production's continuous copy, test). To begin with 100 GB; "What the copies cost" in step 8a says how to plan. If the provider offers "object lock" or "versions", switch it on | 1 to 10 € up to 1 TB; look whether the provider asks money for each request or for downloads |
| **A vault for keys** | A password manager that also keeps files, with a second person who can open it when you cannot. Not on the server, not at the backup's provider. **Without what lies in it, no backup can ever be opened** | 0 to 10 € |
| **An hour for each of these** | You order, you pay, you accept the terms (Let's Encrypt's, too), you keep the keys; the session does the rest | |

**Read first**
- **One machine is one point of failure.** When it breaks, or restarts for updates, test and production stand still together. That is the price of one server; the backup at another provider (step 8) is what saves the data.
- **The provider's snapshots are not the backup.** They live at the same provider and there are few. Use one just before a larger change (step 11), and delete it afterwards.
- **Where the server stands decides in which country salaries and identity numbers lie.** Clear that with the customers' contracts and a lawyer before ordering; moving later means a new server.
- **Size:** made for 12 GB of memory, 6 processors and 200 GB of disk. "Sizes" at the end says what is measured and what is estimated.

**Rules for a session that does this**
- Never print `erp.env`, `backup.env`, `api.env`, `worker.env`, `migrator.env` or a private key, and never copy one into a chat, a ticket or the repository. To see which lines are filled in: `sudo sed -E 's/=.+/=(set)/' /etc/erp/prod/erp.env`.
- The addresses, the server's IP and the names of people stay out of the repository, which is public.
- Ask the owner before anything in step 11 that touches `prod`, and before every deletion in step 12.
- After each step write down what was done and its last line. Stop at the first line that says `stopped`, `failed` or `LOOK`.

## 0. What is needed before the start
| What | Who | Note |
| --- | --- | --- |
| The server: Ubuntu 24.04 LTS, x86-64, with its IP address and first password | Owner | An SSH key can often be given at the order: do that |
| The names, the mail account, the storage, the vault | Owner | The table above. In this runbook the names are `app.example.com` and `console.example.com` for production, `test.example.com` and `test-console.example.com` for test. The console's name is not a customer's |
| The release: `erp-<version>-onprem.tar.gz`, `SHA256SUMS`, `SHA256SUMS.sig`, `release-public.pem` | Build team | From the workflow **release**. Check the signature on your own computer: `release-and-install.md`, "Check a release before installing" |
| Two licence key pairs, one for each installation | Owner, on their own computer | Below |

The licence keys sign what a customer may use. Whoever has the private half can give themselves everything, so it is made and stays on the owner's computer (in WSL or Linux) and in the vault; only `…-public.pem` goes to the server:
```bash
for i in prod test; do
  openssl ecparam -name prime256v1 -genkey -noout | openssl pkcs8 -topk8 -nocrypt -out ent-$i-private.pem
  openssl ec -in ent-$i-private.pem -pubout -out ent-$i-public.pem
done
```

## 1. Secure the machine (about 15 minutes)
**Keep the first window open until a second one has got in with the key.** From the owner's computer (PowerShell, WSL or Linux):
```bash
ssh-keygen -t ed25519 -f ~/.ssh/erp-server            # the owner types a passphrase, never a session
ssh-add ~/.ssh/erp-server                              # the passphrase is asked once; a session on this computer can then use the key and never sees the passphrase
ssh-copy-id -i ~/.ssh/erp-server.pub root@<server>    # PowerShell: type $HOME\.ssh\erp-server.pub | ssh root@<server> "mkdir -p .ssh; cat >> .ssh/authorized_keys"
```
`ssh-add` needs the "agent": in WSL and Linux `eval "$(ssh-agent)"` once in each window; in Windows, once as administrator, `Set-Service ssh-agent -StartupType Automatic; Start-Service ssh-agent`.
On the server, as root. The new user may do everything without a further password: the key with its passphrase is the lock, and a session could not type a second one.
```bash
adduser --disabled-password --gecos "" erpadmin && usermod -aG sudo erpadmin
echo 'erpadmin ALL=(ALL) NOPASSWD:ALL' > /etc/sudoers.d/erpadmin && chmod 440 /etc/sudoers.d/erpadmin && visudo -c
install -d -m 700 -o erpadmin -g erpadmin /home/erpadmin/.ssh && install -m 600 -o erpadmin -g erpadmin /root/.ssh/authorized_keys /home/erpadmin/.ssh/
printf 'PermitRootLogin no\nPasswordAuthentication no\nKbdInteractiveAuthentication no\nAllowUsers erpadmin\nX11Forwarding no\nMaxAuthTries 3\n' > /etc/ssh/sshd_config.d/10-erp.conf
sshd -t && systemctl reload ssh
```
In a **second** window: `ssh -i ~/.ssh/erp-server erpadmin@<server> sudo id` must answer `uid=0(root)`. Only then close the first one. Then the updates and the outer firewall:
```bash
sudo apt-get update && sudo apt-get -y full-upgrade
sudo apt-get install -y ufw && sudo ufw default deny incoming && sudo ufw allow OpenSSH && sudo ufw allow 80/tcp && sudo ufw allow 443/tcp && sudo ufw --force enable
sudo timedatectl set-timezone UTC && sudo reboot
```
From outside only 22, 80 and 443 answer: databases, both API ports and ClamAV listen on the machine itself. Port 80 stays open for the certificates and sends everything else on to https.

## 2. Bring the release to the server
From the owner's computer, after the signature was checked there:
```bash
scp -i ~/.ssh/erp-server erp-<version>-onprem.tar.gz SHA256SUMS SHA256SUMS.sig release-public.pem ent-prod-public.pem ent-test-public.pem erpadmin@<server>:
```
On the server. Each installation has the programs in a folder of its own, so that one can be updated without the other; root owns them, and the installer refuses a folder somebody else could change.
```bash
openssl dgst -sha256 -verify release-public.pem -signature SHA256SUMS.sig SHA256SUMS && sha256sum -c --ignore-missing SHA256SUMS
for i in prod test; do sudo mkdir -p /opt/erp/$i && sudo tar -xzf erp-<version>-onprem.tar.gz -C /opt/erp/$i; done
cd /opt/erp/prod/erp-<version>
```
Every `deploy/…` below is run from that folder unless another one is named.

## 3. The programs both share
`sudo deploy/server/machine.sh` (5 to 15 minutes; most of it is the download of the virus signatures). It installs and sets up:

| Program | From | Why this one |
| --- | --- | --- |
| ASP.NET Core 10 runtime, PostgreSQL 16, nginx, ClamAV, nftables | Ubuntu 24.04, main part | Ubuntu's free security updates until 2029 |
| QPDF, certbot, restic | Ubuntu 24.04, universe part | Community updates; none of them listens to the outside |
| **Google Chrome** | Google's own package source | Prints letters and payslips. **Ubuntu's `chromium` is only a snap**: it needs a home folder and a login session, which a service has not. Free of charge, not open source; it is not part of the product |

ClamAV is shared: it is asked about one file at a time, keeps none and knows no login. It gets at most 2 GB. No database server is started yet. Work for `cron` and `at` is taken from root only.

## 4. A place for each installation
```bash
sudo deploy/server/instance.sh --instance prod --size production --pg-port 5432 --api-port 5080
sudo deploy/server/instance.sh --instance test --size test       --pg-port 5433 --api-port 5180 --volume-gb 40
```
| | prod | test |
| --- | --- | --- |
| Everything of it | `/srv/erp-prod` | `/srv/erp-test`, a disk of its own of 40 GB |
| Settings and keys (root only); what the hosts are given: `settings/` in it | `/etc/erp/prod` | `/etc/erp/test` |
| Programs | `/opt/erp/prod/erp-<version>` | `/opt/erp/test/erp-<version>` |
| System users: hosts, database | `erp-prod`, `erp-prod-db` | `erp-test`, `erp-test-db` |
| Services | `erp-api-prod`, `erp-worker-prod`, `postgresql@16-prod` | `erp-api-test`, `erp-worker-test`, `postgresql@16-test` |
| Share of the machine | `erp_prod.slice` | `erp_test.slice` |

Each has a PostgreSQL server (cluster) of its own **under a system user of its own**. Two servers under Ubuntu's usual user `postgres` would not be separate: a database administrator can read every file of the user the server
runs as (R-3209). The new keys and passwords stand in `/etc/erp/<name>`; they are never shown. Temporary files and the database's log stand in the
installation's own folder, too, so they count to its own disk. Both ports are below 32768: the limits let each installation listen on its own two ports and on no other fixed one.

## 5. Fill in the settings
`sudo nano /etc/erp/prod/erp.env`, then the same for `test` with **other** values:

| Line | prod | test |
| --- | --- | --- |
| `ERP_REGION` | a short word, for example `eu-1` | the same |
| `ERP_CONSOLE_HOST` | `console.example.com` | `test-console.example.com` |
| `ERP_AUTH_ISSUER` | `https://app.example.com` | `https://test.example.com` |
| `ERP_PLATFORM_ADMIN_EMAIL`, `_NAME`, `ERP_OPERATOR_EMAIL` | the owner | the owner |
| `ERP_PLATFORM_ADMIN2_EMAIL`, `_NAME` | a second person the owner trusts | the same person |
| `ERP_SMTP_HOST`, `_PORT`, `_USERNAME`, `_PASSWORD`, `ERP_MAIL_FROM` | the relay | the relay's second user, a sender with "test" in it |

Port 465 needs `ERP_SMTP_SECURITY=ssl`, 587 `starttls`. The installer puts the relay's password into the encrypted secret store, where the hosts read it. Then the public halves of the licence keys:
```bash
for i in prod test; do sudo install -m 600 ~/ent-$i-public.pem /etc/erp/$i/ent-public.pem; done
```
A setting the file does not know (push messages, for example) goes into `/etc/erp/<name>/hosts-extra.env` (mode 600), one `Name__Part=value` a line; both hosts read it at the next start, and no installation overwrites it.

## 6. Install both
```bash
sudo /opt/erp/prod/erp-<version>/deploy/install.sh --profile saas --env /etc/erp/prod/erp.env --generate-keys yes --start yes
sudo /opt/erp/test/erp-<version>/deploy/install.sh --profile saas --env /etc/erp/test/erp.env --generate-keys yes --start yes
sudo deploy/smoke.sh --url http://127.0.0.1:5080 --console console.example.com
sudo deploy/smoke.sh --url http://127.0.0.1:5180 --console test-console.example.com
```
Each must end with `API healthy` and `0 check(s) failed`. **The installer stops, before it changes anything, when the two would share something:** a folder, a key, a password, a database server, a port, the console address, the
issuer or the licence key. It also shuts them off from each other: no system user of one can open the database or the API port of the other, or take its place while it restarts (`/etc/erp/instances.nft`, and `only-ports` in front of
every program in its unit).

## 7. The addresses
nginx stands in front. **Why nginx and not Caddy** (both have a free, permissive licence): nginx is in Ubuntu's main part with free security updates until 2029, while Ubuntu's Caddy is an old one in the community part, and a current
Caddy needs one more foreign package source on this machine. Caddy would fetch certificates by itself; here `proxy.sh` and certbot do it. Once for each installation; giving the e-mail address accepts the terms of Let's Encrypt, so the owner decides:
```bash
sudo deploy/server/proxy.sh --instance prod --console-allow none --email <owner's e-mail>
sudo deploy/server/proxy.sh --instance test --console-allow none --email <owner's e-mail>
```
- **The customers' addresses are not typed here.** Every 15 minutes the server looks up in the control database which addresses the installation serves or waits to verify, opens them, fetches a certificate for each and drops the ones that were
  removed (`erp-proxy.timer`). So at first only the console opens; a customer's address follows by itself after the customer was created. At once instead of within 15 minutes: `sudo deploy/server/proxy.sh --auto yes`.
- **No other name gets anything.** A name that merely points to this machine gets no answer and no certificate. An address that belongs to a customer of `prod` is never given to `test`.
- **A name without https** is listed with its reason, there and in the daily check: usually its DNS entry does not lead here yet (nothing is asked for until it does), or Let's Encrypt refused; then it is tried again after 1, 4, 9 and 24 hours.
- **One certificate for each address,** also for those under your own domain. A single one for `*.example.com` would need the login of your DNS on this server, and whoever took over the server could then change every name you have. With many
  customers under your domain (Let's Encrypt gives 50 new certificates a week for one domain) a wildcard can be fetched elsewhere and handed over: `--cert <file> --key <file>`; every address it covers uses it, and you renew it.
- **The console is closed to the internet.** It answers only through an SSH tunnel to the server. On the owner's computer add one line to the hosts file (`C:\Windows\System32\drivers\etc\hosts` or `/etc/hosts`):
  `127.0.0.1 console.example.com test-console.example.com`, start the tunnel and open `https://console.example.com/platform.html`:
  ```bash
  ssh -i ~/.ssh/erp-server -N -L 127.0.0.1:443:127.0.0.1:443 erpadmin@<server>      # Linux and WSL need sudo for port 443
  ```
  With a fixed internet address, `--console-allow <address>[,<range>]` opens the console for it, too. `--customers-allow <address>` closes the customers' pages to everybody else: useful for `test`; `all` opens them again. One path of the
  console's name is open to everybody: the question of a phone which address belongs to a company code (`mobile-setup.md`).
- **The caller's address** is written into `X-Forwarded-For` by nginx, never taken from the caller, and the product believes only the proxy on this machine (R-2311). Do the two checks of "The proxy in front" (`release-and-install.md`)
  once from outside.
- **The proxy's log** holds no query (activation links carry a token there), no offer link, and no line at all for the anonymous-report page. No upload or download is put down on the disk by nginx.

**The two administrators** of each installation, two people: the command below prints a link that is good once; once for each address. What one asks for, the other approves. The owner opens it through the tunnel, chooses a password and scans the code with an authenticator app. A session gives the link only to
the owner and does not open it.
```bash
sudo deploy/server/migrator.sh prod platform admin-link --email <owner's e-mail> --host console.example.com
```
Then the same for the second administrator, who opens their own link (go-live list, G9), and a person with the role `provisioning`, who makes the customers (`platform-console.md`). **`migrator.sh <name> …` is the way to every operator command of the other runbooks:** it
loads the right settings and leaves the secret store in the right hands. A file it makes (`--out`) comes where you ask for it, over no other file.

## 8. Backups to another place
**1. Where they go.** In `/etc/erp/prod/backup.env` and `/etc/erp/test/backup.env` fill in `RESTIC_REPOSITORY`, a different one for each (`s3:https://<provider>/<bucket>/prod` or `sftp:<user>@<host>:/prod`), and the storage's login. **Each installation has
a storage login of its own** that reaches its own places and no other (the scripts refuse the same one twice). An installation set up with a release older than this step 8a gets a new login, new places and a new password once, after its update. The password is there already. For SFTP the server's root needs a key of its own: `sudo ssh-keygen -t ed25519 -N '' -f /root/.ssh/id_ed25519`, give the `.pub` half to the provider, then `sudo ssh <user>@<host>` once and compare the fingerprint it
shows with the one on the provider's page before you say `yes` (a wrong one means that somebody stands in between).

**2. The first backup of each:** `sudo deploy/server/backup.sh --instance prod --init yes`, then `test`.

**3. The settings and keys go into the vault: now, as the last act, when all of them exist.** The command refuses while a key is missing. (`operator.store`, X2: the credential of the database administrator, which the
hosts do not get; the first upgrade to a release with it makes it and its key, so make a new copy then: the daily check asks for one.)
```bash
sudo deploy/server/settings-copy.sh prod test      # makes one file in your home folder, for you alone, and names it
```
Fetch it **as it is** with `scp`, on the owner's own computer: `scp -i ~/.ssh/erp-server erpadmin@<server>:erp-settings-<date>.tar.gz .` (never through `ssh … > file` in PowerShell: that spoils the file). Put it into the vault. Then delete both
copies, the one on the server and the one on the computer.

**4. Prove it: bring the file back from the vault** (`scp` the other way) and restore a trial with it. This is the only proof that the backup can be opened without this server:
```bash
sudo deploy/server/restore.sh --instance prod --trial yes --vault-copy ~/erp-settings-<date>.tar.gz
sudo deploy/server/restore.sh --instance test --trial yes --vault-copy ~/erp-settings-<date>.tar.gz
rm ~/erp-settings-<date>.tar.gz
```
**After every change of a settings file do 3 and 4 again.** The daily check says so until it is done.

**5. Every day:** `sudo deploy/server/backup.sh --instance prod --schedule 21:30` (UTC; 02:30 in Pakistan), `test` at 22:30.
- **In it:** the control database, every customer database, the logins, the files and the secret store, encrypted before they leave the server. Kept: 14 days, 8 weeks, 12 months.
- **Not in it:** the keys that open the secret store. They are in the vault, never beside the backup. Without the vault the backup is worthless, by design.
- **The trial restore** fetches the backup, restores every database into a temporary server, compares the number of rows of every table with the numbers noted at the backup, and opens the secret store. It touches nothing in service, and does not begin when it would
  leave less than a tenth of the disk free. Do it **every month** (without `--vault-copy` when no setting changed); the daily check reminds after 40 days.
- **With this alone, at most a day of work can be lost.** That is accepted while you try things out. **Before the first real customer works on `prod`, step 8a is switched on, too** (the owner's decision, R-3369; go-live list, G6).
- Somebody who takes over the server can also delete the backups it may write. Use the provider's object lock or versions (step 8a says more).
- People who were erased in the product still stand in the backups until these end, at most 12 months. Tell the customers so.

## 8a. The continuous copy: minutes instead of a day
The daily backup stays. Beside it, `prod` sends its work of the last five minutes to the other provider, day and night: the database's log, the files and the secret store, encrypted before they leave the server. **When the server is lost, about 5 minutes of work
are lost, at most about 10.** Every moment of the last 14 days can be brought back.

**Switch it on** (needs no restart and nobody has to stop working):
1. In `/etc/erp/prod/backup.env` fill in `RESTIC_REPOSITORY_CONTINUOUS`: **another place** than the daily backup's, for example `s3:https://<provider>/<bucket>/prod-continuous`. Login and password are the ones that stand there already.
2. ```bash
   sudo deploy/server/continuous.sh --instance prod --start yes --base-at 23:15 --mail prod
   sudo deploy/server/restore.sh --instance prod --trial yes --at latest          # prove it
   ```
   The first copy reads all databases and files once and takes as long as they need to travel (100 GB at 100 Mbit/s: more than two hours). The window may be closed meanwhile: the timers go on with it, and for the first six hours no alarm comes. `--base-at` is the time (UTC) of the daily base copy: a quiet hour, not that of the daily backup.
3. The settings file changed, so: the vault again (step 8, points 3 and 4).

**What happens by itself**
- **Every 5 minutes** a copy. **Every day** a new base copy, from which a restore starts. Whatever is older than 16 days is given up at the other place and cleaned away once a week, so people who were erased in the product are gone from here after about 23 days at the latest.
- **An e-mail within the hour when it stops:** every 15 minutes somebody looks whether the last complete copy is younger than 30 minutes. The e-mail holds the last messages; a second one comes after a day, and one when it works again.
- **The other provider does not answer:** people go on working. The log waits on the server, up to 10 GB and never into the last tenth of the disk; beyond that it is thrown away, so that the database never stops because of its backup. When the provider
  answers again, the copy goes on by itself: what waited is carried off, and if something was thrown away, a new base copy is made. The moments between the first piece thrown away and that base copy cannot be brought back; a restore that is asked for one refuses and names the last moment it can bring back. Until then the loss would be larger; the e-mail
  says since when, and why log was thrown away.
- **The daily check** shows until when the copy reaches, and reminds of the trial after 40 days. Do both trials every month: this one and the one of step 8. They are two different ways, so one mistake does not spoil both.

**When the e-mail came:** `sudo journalctl -u erp-copy-prod -u erp-base-prod --since -2h` says why. 
| It says | What to do |
| --- | --- |
| the other place does not answer; the login ended; the storage is full | Repair that at the provider, then `sudo systemctl start erp-copy-prod` |
| more than 10000 MB waited to be copied | Nothing, when the provider answers again. Did one day write that much without an outage (a large import)? Also nothing: a new base copy follows by itself |
| less than a tenth of the disk was free | Make room (step 12); no base copy begins before |
| the repository is already locked | A run that was cut short left its lock; the next run takes it away by itself, at the latest half an hour later |
| the place is damaged | Name a new, empty one in `backup.env` and run the command of point 2 again: the list of base copies begins anew there. The old place still opens with the old line until you delete it. Then the vault again (step 8, points 3 and 4) |

If nothing of that helps: switch it off and on, `continuous.sh --instance prod --stop yes`, then the command of point 2. `--stop yes` also ends it for good; the daily check then goes on saying that the production has no continuous copy.

**What it needs on this machine** (measured 2026-12-29 on 4 processors, a storage on the same machine, so without the way through the internet):

| | Duration | Memory | Processor |
| --- | --- | --- | --- |
| A copy with nothing new, 50,000 files | 2 s | 50 MB | 1 s |
| A copy after a hard hour: 1.5 GB of log and 50,000 new files (1 GB) | 13 to 17 s | 110 MB | 23 s |
| A base copy of 1.2 GB of databases (2.1 GB: 23 s) | 19 s | 80 MB | 26 s |
| A trial of 2.1 GB of databases and 1 GB of files | 45 s | not measured | not measured |

It has the lowest share of processor and disk, and at most 1.5 GB of memory. Worked out from that, not measured on such a machine: on 6 processors and 12 GB an ordinary day should not feel it, and a base copy of 50 GB takes about 10 to 15 minutes, or as long as the way through the internet needs. The log that waits here
for two days needs some hundred MB to a few GB of the disk.

**What the copies cost.** You pay for the place they take. Plan, for `prod`:

| | Takes about |
| --- | --- |
| Continuous copy | once the databases, compressed (half their size), and once the files; for each of 16 days what changed: 0.1 to 2 GB of log, and between a tenth and all of the compressed databases (in the test, changing one row in a thousand all over a table meant storing all of it again) |
| Daily backup | the databases compressed, up to 34 times, and once the files |

For 5 GB of databases and 10 GB of files that is 100 GB at most, about 1 €; for 50 GB and 100 GB it can become 1 to 2 TB, 5 to 25 € a month. Look at the real figure after a month: `sudo bash -c 'set -a; . /etc/erp/prod/backup.env; RESTIC_REPOSITORY=$RESTIC_REPOSITORY_CONTINUOUS restic stats --mode raw-data'`.
The copies make some 5,000 requests a day at the storage; most providers ask nothing or a few cents for that. A download (trial, restore) can cost money, too.

**Against somebody who took over the server:** as in step 8, the login can also delete. With "versions" and "object lock" at the provider for 14 days or more, what was deleted can be brought back. A login that may not delete at all does not suit here: each copy
removes its own small lock, and old copies must go.

## 8b. One customer goes back to the minute before a mistake
Somebody deleted the wrong thing at 10:14 and it cannot be repaired in the program. **Everything this customer entered after that minute is lost or must be entered again**, so read "When a customer must go back to a backup" in `tenant-backup-restore.md` first (bank
files, numbered documents) and ask the owner. Times are UTC: 10:14 in Pakistan is 05:14.
```bash
sudo psql -h /run/erp-prod-db -U postgres -d erp_control_plane -c "select t.code, d.database_name from cp.tenants t join cp.tenant_databases d on d.tenant_id = t.id"     # which database
sudo deploy/server/restore.sh --instance prod --trial yes --at "2026-12-29 05:13" --bring-back <database>
```
**When it refuses because work before that moment is missing**, it names the moment the copy does reach: run it again with exactly that moment, fraction of the second included, and tell the customer what is lacking. `--at latest` takes the last moment there is; its lines say which one that was.
A line "… is left out" names a database whose deletion was cut short; nobody can open it, and nothing is lost.

Nobody notices that yet: the copy stands beside the one in service, and the last lines say its name (`erp_r_…`). It needs free disk for all databases once and this one a second time. Then, in an agreed quiet moment, stop both hosts and change over (all customers of
`prod` are offline for a minute):
```bash
sudo systemctl stop erp-api-prod erp-worker-prod
sudo bash -c '. /etc/erp/prod/erp.env; export ERP_PG_ADMIN_PASSWORD; deploy/put-in-service.sh --code <code> --restored <erp_r_…> --pg-host 127.0.0.1 --pg-port 5432'
sudo systemctl start erp-api-prod erp-worker-prod
```
Files stay as they are: a file handed in later lies there without a record, harmless; one deleted meanwhile must be fetched from the backup.

## 9. The daily check
`sudo deploy/server/check.sh` lists disk, memory, services, ClamAV, backups, trial restores, the vault's copy, addresses, certificates and the separation of the two, and ends with the number of things to look at.
`sudo deploy/server/check.sh --schedule 04:30 --mail prod` does it every day and writes to `ERP_OPERATOR_EMAIL` when something is wrong, and **every Monday in any case: no e-mail on a Monday means that the check itself is broken.**

## 10. Try it for real
On `test` first, then on `prod`: make a customer in the console, run `deploy/smoke.sh … --customer <its address>`, sign in, print a letter or payslip, upload a document (it must become "clean"), receive an e-mail. Then the go-live list
(`docs/release/go-live-checklist-1.md`), part G. **Never put real people's data into `test`:** use invented people. A masked copy of a customer is made inside `prod` (`environments.md`).

## 11. Updating: test first, then production
1. Bring the new release to the server (step 2) and unpack it for `test` only. The old folder stays.
2. ```bash
   sudo deploy/server/backup.sh --instance test
   sudo systemctl stop erp-api-test erp-worker-test
   sudo /opt/erp/test/erp-<new>/deploy/install.sh --profile saas --env /etc/erp/test/erp.env --generate-keys yes --start yes
   ```
   Then `smoke.sh` with a customer, and some days of use. `prod` works on undisturbed: another folder, another database server.
3. For `prod`: read the release notes, agree on an evening, take a snapshot at the provider, unpack the release for `prod`, and the same three commands with `prod`. Read the lines `REVIEW` and `WARNING` it prints.
4. It went wrong: `release-and-install.md`, "Upgrades", step 4, and `tenant-backup-restore.md`, "When a customer must go back to a backup". `put-in-service.sh` asks for `--pg-port` on this machine: 5432 is prod, 5433 is test.
5. After a good week delete the snapshot and the folder of the release before the last one.

**Ubuntu's own updates** come every night by themselves, the database and the browser included; a service may be gone for some seconds. The machine never restarts by itself: when the check says that an update waits for a restart, choose an
evening and run `sudo reboot`; everything starts again by itself. Once a month: `sudo systemctl restart erp-api-prod erp-worker-prod` (and test), so that the hosts use the newest .NET runtime.

## 12. When the disk fills
The check warns at 80 percent. `test` cannot fill the machine: it has its own 40 GB. Look first: `df -h / /srv/erp-test; sudo du -xh --max-depth=3 /srv/erp-prod /var /opt | sort -h | tail -20`.

| May go | How |
| --- | --- |
| Old packages and logs | `sudo apt-get clean; sudo journalctl --vacuum-size=300M` |
| Releases no longer in use | delete `/opt/erp/<name>/erp-<old>`; which one is in use: `systemctl show -p WorkingDirectory erp-api-<name>` |
| Copies of databases from trials (`erp_r_…`) and replaced ones (after `erp_rb_…` came into service) | List with sizes: `sudo psql -h /run/erp-prod-db -U postgres -c "select datname, pg_size_pretty(pg_database_size(datname)) from pg_database order by 2"`. Which one a customer uses says the control database (`cp.tenant_databases`), never the name. Ask the owner, then `drop database …` |
| Backups made by hand in the console | `/srv/erp-<name>/state/backups`, once they are at the other place |
| A left-over `restore-work` | `/srv/erp-<name>/restore-work`, when no restore is running |

**Never delete** anything in `/srv/erp-*/db` (the folder `pg_wal` least of all) or `/srv/erp-*/state/files`. When a database server stopped because the disk was full: make room, then
`sudo systemctl start postgresql@16-<name>` and restart its two hosts; nothing confirmed is lost. More room for `test` (here 60 GB), while it runs:
```bash
sudo fallocate -l 60G /var/lib/erp-volumes/test.img && dev=$(findmnt -no SOURCE /srv/erp-test) && sudo losetup -c $dev && sudo resize2fs $dev
```
More room for `prod`: a larger disk at the provider, or `test` leaves the machine. Think of it when the production databases reach **50 GB**: a trial restore needs the size of all databases once more for a while.

## 13. Switch test off and on
```bash
sudo systemctl disable --now erp-api-test erp-worker-test postgresql@16-test && sudo systemctl disable --now erp-backup-test.timer
sudo systemctl disable --now erp-copy-test.timer erp-base-test.timer      # only when step 8a was done for test, too
sudo systemctl enable --now postgresql@16-test erp-api-test erp-worker-test  && sudo systemctl enable --now erp-backup-test.timer
sudo systemctl enable --now erp-copy-test.timer erp-base-test.timer       # as above
```
Off, it needs no memory and no processor, only its 40 GB. Do that on payroll days or when production needs the room. The check then says "switched off on purpose". (A switched-off `prod` is a thing to look at.)

**Remove test for good.** Everything of it goes: databases, files, keys, programs, addresses, certificates, its 40 GB. Its backups at the other place and its settings in the vault stay until you delete them there. Ask the owner first.
```bash
sudo deploy/server/backup.sh --instance test
sudo /opt/erp/prod/erp-<version>/deploy/server/remove.sh --instance test --yes-delete test
```
It refuses `prod`, and it refuses while the last backup is older than a day. Later a new `test` starts with step 4.

## 14. The machine is gone
**The old machine must never write again:** switch it off at the provider for good, and change the storage's login. If it came back, both would write into one place under one name, and nobody could tell the copies apart. Order a new one and point the names to it. Steps 1 to 3 as above (with the release that was in use: the backup names it), then, for each installation:
1. Bring the settings from the vault with `scp` and put them back: `sudo install -d -m 700 /etc/erp/<name> && sudo tar -C /etc/erp -xzf erp-settings-<date>.tar.gz <name>`. For an SFTP storage, root's new key goes to its provider first (step 8).
2. `instance.sh` as in step 4, with the same ports. It keeps the settings that came back.
3. `sudo deploy/server/restore.sh --instance <name> --rebuild yes --at latest` when step 8a was switched on (without `--at latest`: the last daily backup), then `install.sh` as in step 6, then steps 7 to 9, and step 8a again. If it says that a store carries the mark of another installation: it is the mark of the lost machine; take it over (`customer-leaves.md`, "After a restore"). People sign in with their passwords and authenticators of before.

The test does exactly this with `test`, both ways. How long it takes depends on the databases: about 25 MB a second (`sizing-guide.md`) plus the download.

**An image or snapshot of the provider instead of the backup:** the copy is taken for the original. While the original still runs, or may start again, the copy gets its own bucket and folders in `erp.env` (`file-store.md`) and other addresses **before its first start**.

## A new customer with their own domain
Every customer has one **first address**: it stands in the links of all e-mails, and the phone finds it by the company code. More can be added. All of them open the same company.

**A. The address is known when the customer is created** (`hr.customer.example` in the customer's own domain, or `customer.example.com` in yours):
1. The customer (or you) makes a DNS entry of the type **A** for the name with the server's IP address; with a second entry of the type AAAA only if the server has such an address and answers there. A `CNAME` to `app.example.com` works as well.
   Check: `dig +short hr.customer.example` answers the IP address. If the customer has a "CAA" entry in the DNS, it must allow `letsencrypt.org`.
2. Create the customer in the console's wizard (`platform-console.md`) with this name as the **first** one under "domain" (by command: `tenant provision … --host hr.customer.example[,more]`, the first one counts).
3. Within 15 minutes the certificate is there, or at once with `sudo deploy/server/proxy.sh --auto yes`: `https is open for hr.customer.example`. Then `sudo deploy/smoke.sh --url http://127.0.0.1:5080 --console console.example.com --customer hr.customer.example`
   and open the page in a browser. Do this **before** the first administrator uses the link in their invitation.

**B. A domain is added later** to a customer who works already. Platform role `provisioning`:
```bash
sudo deploy/server/migrator.sh prod tenant domain add    --tenant <code> --host hr.customer.example --as <your e-mail> --otp <code of your authenticator>
# the customer makes the DNS entry, as in A 1
sudo deploy/server/proxy.sh --auto yes                                                          # opens the way for the check; the certificate comes, too
sudo deploy/server/migrator.sh prod tenant domain verify --tenant <code> --host hr.customer.example --as <your e-mail> --otp <the next code>
```
`verify` asks `http://hr.customer.example/.well-known/erp-domain/<token>` and must say `verified, served from now on`; the proxy answers this address over plain http, also before there is a certificate. `tenant domain list` shows what a customer
has, `tenant domain remove` ends a domain; its certificate goes at the next run. A removed name is never served again.

**C. Another address becomes the first one:** links in e-mails and the company code of the phone name it from then on. It must be served already (B). The old one stays in service, so links sent before and phones set up before go on working; it can be removed later
like any other.
```bash
sudo deploy/server/migrator.sh prod tenant domain make-first --tenant <code> --host hr.customer.example --as <your e-mail> --otp <code>
```

## Sizes
**Measured** (2026-12-28, both installations on one machine with 4 processors, one small customer each, nobody working):

| | prod | test |
| --- | --- | --- |
| PostgreSQL | 190 MB in use (370 MB with files it has read) | 120 MB (300 MB) |
| API | 290 MB | 285 MB |
| Worker | 320 MB | 260 MB |

ClamAV with all signatures: 1,010 MB. Two documents printed at the same moment: 680 MB for some seconds. Both together at rest: about 3 GB.

**Estimated** for days of work, not measured on such a machine:
| | Rest | Busy | Limit set |
| --- | --- | --- | --- |
| prod: PostgreSQL (`shared_buffers` 2 GB, 200 connections, `work_mem` 16 MB), API, worker, printing | 0.8 GB | 5 to 6.5 GB | at most 8 GB; 5 GB are kept for it when memory is short |
| test: PostgreSQL (384 MB, 100 connections), API, worker, printing | 0.7 GB | 1.5 to 2 GB | stopped at 2.5 GB, and 1 GB of swap |
| ClamAV | 1.0 GB | 1.2 GB | 2 GB |
| Ubuntu, nginx, file cache | 0.5 GB | 1 GB | |

- **`test` can never starve `prod`:** a program of `test` that wants more memory than its limit is stopped, and only that one; `test` gets at most 2 of the 6 processors, and 1 part of the time to 25 of `prod` when both want it; its disk
  is a file of fixed size, read and written at 100 and 50 MB a second at most. The test proves memory and disk space by really using them up.
- **How many people?** An estimate from the load test (`docs/performance/release-1.0-load-report.md`, 10,000 employees on 4 processors with 15 GB): up to about 1,000 employees over all customers should run without thought on this machine,
  some thousands are to be measured first. 200 connections are enough for about four customers at full load (23 for each customer and host); before the sixth customer raise `max_connections` in
  `/etc/postgresql/16/prod/conf.d/erp.conf`, or lower `Tenancy__MaxPoolSizePerTenant` in `hosts-extra.env`.
- **Disk, 200 GB:** Ubuntu and programs 10, swap 4, logs 1, `test` 40; about 145 for `prod`, of which 20 percent stay free. Rule for databases: 40 to 47 MB for each 1,000 employees and month, before files (`sizing-guide.md`).
- **Changing a limit:** edit `/etc/systemd/system/erp_<name>.slice`, then `sudo systemctl daemon-reload`. Database settings: `/etc/postgresql/16/<name>/conf.d/erp.conf`, then `sudo systemctl restart postgresql@16-<name>`.
  `instance.sh` never overwrites either.

## What this does not give
A second machine that takes over (with the copies a new one must be set up first: some hours); protection against somebody who is root on the server (root sees both installations, and both share the machine's kernel: when they must be separate from each other's
administrators too, they need two machines); an e-mail when the whole machine is down (use an outside watcher on `https://app.example.com/health`; it asks nothing about people).
