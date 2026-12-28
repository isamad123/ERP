# Runbook: production and test on one Ubuntu 24.04 server (CR-229, R-3208 to R-3219)

For the person, or the assistant session on the owner's computer, that sets up one rented server with **two separate installations**: `prod` for real customers and `test` for trying things out. Every step is a command
to run over SSH. Steps 3 to 11 are the scripts of the release package (`deploy/server/`), and `build/release/test/two-instances-test.sh` runs the same scripts from the first step to the rebuild after a loss.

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
| Four names that point to the server's IP address (DNS, type A) | Owner | Below: `app.example.com` and `console.example.com` for production, `test.example.com` and `test-console.example.com` for test. Each further customer gets a name of its own |
| A mail provider's relay: host, port, user, password; a second user for test | Owner | A server that sends mail by itself is refused by most mail systems |
| Storage at **another** provider for the backups (S3-compatible or SFTP), two separate places | Owner | About a tenth of the database size per month at first; switch on "object lock" or versions if offered |
| A vault: a password manager in which files can be kept | Owner | For the settings files and keys. Not on this server and not at the backup's provider |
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
ssh-keygen -t ed25519 -f ~/.ssh/erp-server            # with a passphrase
ssh-copy-id -i ~/.ssh/erp-server.pub root@<server>    # PowerShell: type $HOME\.ssh\erp-server.pub | ssh root@<server> "mkdir -p .ssh; cat >> .ssh/authorized_keys"
```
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

ClamAV is shared: it is asked about one file at a time, keeps none and knows no login. It gets at most 2 GB. No database server is started yet.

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
runs as (R-3209). The new keys and passwords stand in `/etc/erp/<name>`; they are never shown.

## 5. Fill in the settings
`sudo nano /etc/erp/prod/erp.env`, then the same for `test` with **other** values:

| Line | prod | test |
| --- | --- | --- |
| `ERP_REGION` | a short word, for example `eu-1` | the same |
| `ERP_CONSOLE_HOST` | `console.example.com` | `test-console.example.com` |
| `ERP_AUTH_ISSUER` | `https://app.example.com` | `https://test.example.com` |
| `ERP_PLATFORM_ADMIN_EMAIL`, `_NAME`, `ERP_OPERATOR_EMAIL` | the owner | the owner |
| `ERP_SMTP_HOST`, `_PORT`, `_USERNAME`, `_PASSWORD`, `ERP_MAIL_FROM` | the relay | the relay's second user, a sender with "test" in it |

Port 465 needs `ERP_SMTP_SECURITY=ssl`, 587 `starttls`. The installer puts the relay's password into the encrypted secret store, where the hosts read it. Then the public halves of the licence keys:
```bash
for i in prod test; do sudo install -m 600 ~/ent-$i-public.pem /etc/erp/$i/ent-public.pem; done
```
**Copy the settings to the vault now, and after every change.** Without `ERP_SECRETS_KEY` no backup can be used. On the owner's computer, never in a chat; put the file into the vault and delete it:
```bash
ssh -i ~/.ssh/erp-server erpadmin@<server> 'sudo tar -C /etc/erp -cz prod test' > erp-settings.tar.gz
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
issuer or the licence key. It also shuts them off from each other: no system user of one can open the database or the API port of the other (`/etc/erp/instances.nft`).

## 7. The addresses
nginx stands in front. **Why nginx and not Caddy** (both have a free, permissive licence): nginx is in Ubuntu's main part with free security updates until 2029, while Ubuntu's Caddy is an old one in the community part, and a current
Caddy needs one more foreign package source on this machine. Caddy would fetch certificates by itself; here certbot does it, and renews them by a timer.
```bash
sudo deploy/server/proxy.sh --instance prod --customers app.example.com  --console-allow none
sudo deploy/server/proxy.sh --instance test --customers test.example.com --console-allow none
```
The first time each prints two `certbot certonly …` commands: run them with the owner's e-mail address (they accept the terms of Let's Encrypt, so the owner decides), then both `proxy.sh` commands again: `https is open for …`.
- **The console is closed to the internet.** It answers only through an SSH tunnel to the server. On the owner's computer add one line to the hosts file (`C:\Windows\System32\drivers\etc\hosts` or `/etc/hosts`):
  `127.0.0.1 console.example.com test-console.example.com`, start the tunnel and open `https://console.example.com/platform.html`:
  ```bash
  ssh -i ~/.ssh/erp-server -N -L 127.0.0.1:443:127.0.0.1:443 erpadmin@<server>      # Linux and WSL need sudo for port 443
  ```
  With a fixed internet address, `--console-allow <address>[,<range>]` opens the console for it, too. `--customers-allow` does the same for the pages of `test`.
- **The caller's address** is written into `X-Forwarded-For` by nginx, never taken from the caller, and the product believes only the proxy on this machine (R-2311). Do the two checks of "The proxy in front" (`release-and-install.md`)
  once from outside.
- **The proxy's log** holds no query (activation links carry a token there), no offer link, and no line at all for the anonymous-report page. No upload or download is put down on the disk by nginx.
- **One more customer:** its name points to the server; `proxy.sh` with all names, `--customers app.example.com,other.example.com`; the printed certbot command (it adds the name to the certificate); `proxy.sh` again.

**The first administrator** of each installation: the command below prints a link that is good once. The owner opens it through the tunnel, chooses a password and scans the code with an authenticator app. A session gives the link only to
the owner and does not open it.
```bash
sudo deploy/server/migrator.sh prod platform admin-link --email <owner's e-mail> --host console.example.com
```
Then a second administrator for each (go-live list, G9) and a person with the role `provisioning`, who makes the customers (`platform-console.md`). **`migrator.sh <name> …` is the way to every operator command of the other runbooks:** it
loads the right settings, leaves the secret store in the right hands and can write only there and into the folder it is called from (`cd /root` first when a command makes a file).

## 8. Backups to another place
In `/etc/erp/prod/backup.env` and `/etc/erp/test/backup.env` fill in `RESTIC_REPOSITORY`, a different one for each (`s3:https://<provider>/<bucket>/prod` or `sftp:user@host:/prod`), and the storage's login. The password is there
already: it belongs in the vault with the rest (step 5). Then for each:
```bash
sudo deploy/server/backup.sh  --instance prod --init yes          # the first one
sudo deploy/server/restore.sh --instance prod --trial yes         # is it any good?
sudo deploy/server/backup.sh  --instance prod --schedule 21:30    # every day, UTC (02:30 in Pakistan); test: 22:30
```
- **In it:** the control database, every customer database, the logins, the files and the secret store, encrypted before they leave the server. Kept: 14 days, 8 weeks, 12 months.
- **Not in it:** the keys that open the secret store. They are in the vault, never beside the backup. Without the vault the backup is worthless, by design.
- **The trial restore** fetches the backup, restores every database into a temporary server, compares the number of rows of every table with the numbers noted at the backup, and opens the secret store. It touches nothing in service. Do it
  **every month**; the daily check reminds after 40 days.
- **At most a day of work can be lost.** For payroll days run it once more by hand, or take a second time of day. A continuous copy (minutes instead of a day) is not set up here; the go-live list, G6, asks for it, so the owner decides
  for the first real customer.
- Somebody who takes over the server can also delete the backups it may write. Use a storage login that may not delete, or the provider's object lock (then clean up from another computer).
- People who were erased in the product still stand in the backups until these end, at most 12 months. Tell the customers so.

## 9. The daily check
`sudo deploy/server/check.sh` lists disk, memory, services, ClamAV, backups, trial restores and certificates, and ends with the number of things to look at.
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
sudo systemctl enable --now postgresql@16-test erp-api-test erp-worker-test  && sudo systemctl enable --now erp-backup-test.timer
```
Off, it needs no memory and no processor, only its 40 GB. Do that on payroll days or when production needs the room. The check then says "switched off on purpose".

## 14. The machine is gone
Order a new one and point the names to it. Steps 1 to 3 as above (with the release that was in use: the backup names it), then, for each installation:
1. Put its folder back from the vault: `/etc/erp/<name>` with `erp.env`, `backup.env`, `ent-public.pem`: `sudo tar -C /etc/erp -xz < erp-settings.tar.gz`; the folder belongs to root with the rights 700.
2. `instance.sh` as in step 4, with the same ports. It keeps the settings that came back.
3. `sudo deploy/server/restore.sh --instance <name> --rebuild yes`, then `install.sh` as in step 6, then steps 7 to 9. People sign in with their passwords and authenticators of before.

The test does exactly this with `test`. How long it takes depends on the databases: about 25 MB a second (`sizing-guide.md`) plus the download.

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
| test: PostgreSQL (384 MB, 100 connections), API, worker, printing | 0.7 GB | 1.5 to 2 GB | slowed at 2.2 GB, stopped at 2.5 GB, and 1 GB of swap |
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
A second machine that takes over; a continuous copy of the databases; protection against somebody who is root on the server (root sees both installations, and both share the machine's kernel: when they must be separate from each other's
administrators too, they need two machines); an e-mail when the whole machine is down (use an outside watcher on `https://app.example.com/health`; it asks nothing about people).
