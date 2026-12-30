# Runbook: release package and installation from scratch (S1.53b, Build item 8)

## What a release is
One archive, `erp-<version>-onprem.tar.gz`, used for on-premises and SaaS hosts alike (NFR-20: the same build serves both), plus three container images
made from it, `SHA256SUMS` of the archive and the images, and **`SHA256SUMS.sig`, the vendor's signature of `SHA256SUMS`** (ECDSA P-256 with SHA-256,
the same kind of key as the S1.03 entitlement key; `SHA256SUMS.key-id` names the key). The archive holds one folder `erp-<version>/`:

| Folder or file | Contents |
| --- | --- |
| `api/`, `worker/`, `migrator/` | The three hosts (framework-dependent .NET 10, Release build). The migrator carries the migration files, access manifests and edition templates. |
| `web/` | The web application (production build within its size budgets) and `shipped-texts.json` |
| `deploy/install.sh` | Install from scratch (below); `deploy/smoke.sh` the smoke suite; `deploy/tenant-backup.sh`, `tenant-restore.sh` and `put-in-service.sh` (tenant-backup-restore.md); `deploy/profiles/{onprem,saas}.env.example`; `deploy/systemd/` units; `deploy/containers/Dockerfile`; `deploy/server/`, `instances.sh` several installations on one machine (`single-server-ubuntu.md`) |
| `docs/` | The release notes, the go-live checklist and the acceptance script (`docs/release/`; the vendor's own ledgers and test plans stay out, R-2395), the operator runbooks, the security review, the restore drill report, the data classification |
| `licences/` | The NuGet and npm licence inventories (the licence gates' tables; every package passed D-09), `dependencies.md`, the allow list |
| `release-manifest.json` | Every file of the folder with its SHA-256 and size, the version, the source commit and the build time; covered by the signed `SHA256SUMS` through the archive (the per-file check after unpacking) |
| `VERSION` | The version |

The build is **reproducible**: the same commit gives the same archive bytes (file times are the commit's time, names sorted, owner 0, gzip without a name, the
.NET build deterministic with mapped paths). The release workflow builds it twice (the second time from a fresh clone at another path, so nothing is reused) and compares, and signs only afterwards: an ECDSA signature differs on every
run, so it is never inside the archive (review S1.53b finding 2). One thing breaks this: the .NET logging generator writes the classes that use
`[LoggerMessage]` in a random order, so a project keeps the attribute in one class at most and other classes use `LoggerMessage.Define` (R-1880, an architecture test).

## Build a release (vendor)
```
build/release/package.sh --version 1.0.0 --out out/release --key-id rel-2026-1 --private-key /vault/release-private.pem
```
Needs the .NET SDK of `global.json`, Node 22 with corepack, python3, openssl. The licence gates must pass or the build stops. With `--key-id` it ends with
`build/release/sign.sh` (which can also be run later, after a comparison or after the images are added to `SHA256SUMS`); without it the build is unsigned
(a test build). The release key is created once, like the entitlement key, and kept offline:
`openssl ecparam -name prime256v1 -genkey -noout | openssl pkcs8 -topk8 -nocrypt -out release-private.pem` and
`openssl ec -in release-private.pem -pubout -out release-public.pem`; the public key is handed to every customer's operator with the first release.
The manual workflow **release** (Actions, Run workflow) does all of it on a clean runner: package twice and compare, container images, and the install test
of both profiles on a fresh PostgreSQL 16 server, checking the signature first. With the repository secrets `RELEASE_SIGNING_KEY` and `RELEASE_KEY_ID` it
signs with the vendor's key; otherwise, and always for a version named `-rehearsal`, with a throw-away key (a test build), so the signed path is always exercised.

Container images (from the release folder): `docker build -f deploy/containers/Dockerfile --build-arg HOST=api|worker|migrator -t erp-<host>:<version> .`
They add Chromium, QPDF and the PostgreSQL 16 client to the .NET runtime (fonts are embedded in the product); settings come from the environment, secrets are mounted. The images are not reproducible (base images by tag, packages unpinned): their checksums in `SHA256SUMS` identify the images built, they do not prove a rebuild.

## Check a release before installing (operator)
Before unpacking, with only openssl and the vendor's public key you received with the first release (never one shipped beside the archive):
```
openssl dgst -sha256 -verify release-public.pem -signature SHA256SUMS.sig SHA256SUMS     # "Verified OK"
sha256sum -c SHA256SUMS --ignore-missing                                                  # the archive (and images) you downloaded: OK
tar -xzf erp-1.0.0-onprem.tar.gz && cd erp-1.0.0
```
No code of the release runs for this check, so a changed release cannot vouch for itself (review S1.53b finding 1). After unpacking, `install.sh` checks every
file against `release-manifest.json` (`release verify`: `N files verified` or every missing, changed or added file, exit 4). For an upgrade, check the new
folder with the migrator already installed: `dotnet <installed>/migrator/Erp.Host.Migrator.dll release verify --folder <new folder> --unsigned yes`.

## Install from scratch
**Production and test on one Ubuntu 24.04 server:** `single-server-ubuntu.md`, which replaces the steps below. The settings file then names the installation (`ERP_INSTANCE`).

Prerequisites on the host: the ASP.NET Core 10 runtime, PostgreSQL 16 (a server and the client tools), openssl, Chromium, QPDF, ClamAV (clamd), and for
browsers HTTPS in front (`docs/runbooks/tenant-operations.md`). Then:

1. Copy `deploy/profiles/onprem.env.example` (one customer on its own servers) or `saas.env.example` (many customers created in the console) to
   `/etc/erp/erp.env` (mode 600) and fill it in, with **two** platform administrators, two different people (`ERP_PLATFORM_ADMIN_*`, `ERP_PLATFORM_ADMIN2_*`; R-3471): a new installation stops without the second,
   because one alone could never have a licence, a customer's status or a release changed. An upgrade without them goes on and `migrate` says when only one is active. Keys left empty are made with `--generate-keys yes` and must then be copied to the operations vault.
2. As root: `deploy/install.sh --profile onprem --env /etc/erp/erp.env --generate-keys yes --start yes`
   It checks every file against the manifest, creates the control-plane database and its owner login, runs `migrate`, registers the database server and the vendor's
   entitlement (and pack) keys, creates the hosts' least-privilege control-plane logins (`erp_cp_api` in `cp_api`, `erp_cp_worker` in `cp_worker` (R-578) and `erp_cp_console` in `cp_console`: SaaS for the console's customer actions, on premises for the licence upload and the consented online steps, R-1379), writes `api.env`,
   `worker.env`, `migrator.env` (values single-quoted, mode 600; a value for the first two that holds a single quote is refused before anything is changed, the administrator's name may hold one, R-2501) and the systemd units into the state folder, creates the service user (`ERP_SERVICE_USER`,
   default `erp`) and gives it the secret, file, backup and log folders (the settings files and units, and the folder they stand in, belong to root: load `migrator.env` as root, R-3328), and with `--start yes` starts both hosts as that user and waits for `/health`.
   Passwords never appear on a command line. The hosts are started as the systemd units start them, with the settings of their own file and nothing of this script's environment (R-2406). An installation that has a key store never gets a
   new `ERP_SECRETS_KEY` or `ERP_BACKUP_KEY`: when one is missing in the settings file, the script stops.
   The credential of the database administrator stands in the **operator's own store** beside the settings file (`/etc/erp/operator.store`, root only) under `ERP_OPERATOR_SECRETS_KEY`, which the script makes at the first
   run or upgrade and writes into the settings file: copy it to the operations vault. Neither the store nor the key is in the settings of a host (X2, R-3340). Only the migrator keeps the control-plane owner login; the worker uses `erp_cp_worker` (R-578).
   Running it again is safe: every step checks what is already there.
   S1.74a2: it writes `Deployment__Mode` from the profile (`DEPLOYMENT_MODE`); on premises it stops unless the release carries the vendor's licence keys (`licence trust`,
   R-1255), and before migrating it stops when a customer's maintenance ended before this release's date (`release maintenance-check`, R-1258).
3. Activate the two platform admins (two people, by design, R-037): the script prints one command for each at the end, which issues the link; each opens their own on the console host, chooses a
   password, scans the authenticator code.
4. The platform admin invites the people who run customers (console, Users): the admin role itself may not create customers (fixed role matrix,
   S1.17a); a person with the `provisioning` role does. Their activation link is e-mailed through the relay (`ERP_SMTP_*`), never shown.
   On-premises, that person provisions the customer with the vendor's signed entitlement (`M entitlement draft` for version 1, signed by the vendor):
   `M tenant provision --code <c> ... --entitlement <file> --as <their e-mail> --otp <authenticator code>` (`docs/runbooks/tenant-operations.md`).
   SaaS: they create customers in the console wizard (`docs/runbooks/platform-console.md`).
5. `deploy/smoke.sh --url http://127.0.0.1:5080 --console <console host> --customer <customer host>` must report `0 check(s) failed`.
6. Work through `docs/release/go-live-checklist-1.md`.

## The proxy in front (S1.76b, R-2311)
The product counts failed sign-ins, careers and report calls and phone set-ups **per caller address**, and tests API keys against their allowed addresses. Behind a proxy it learns the caller's address from the header
`X-Forwarded-For`, and only from a proxy it was told to trust.
- The API listens only on its own machine (`ERP_API_URLS=http://127.0.0.1:…`, the default): the installer trusts the proxy on that machine by itself, also when others are named. The installer prints the list it trusts.
- **Every** proxy or load balancer on another machine goes in `ERP_TRUSTED_PROXIES`, addresses or ranges with commas. The installer warns when it finds none at all; it cannot see one you forgot, and then all callers count
  as that proxy's one address. Name exact addresses of your own proxies: anything named can claim any address.
- Several proxies in a row work when each is named: the product follows `X-Forwarded-For` from its end for as long as the sender is a named proxy, and takes the first address that is not.
- **The outermost proxy must write the header itself.** nginx passes on what the caller sent unless told otherwise, and then every caller chooses their own address. In nginx, on the outermost proxy:
  `proxy_set_header X-Forwarded-For $remote_addr;` and on each one behind it `proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;`
- **Check it, both parts:** (1) one wrong sign-in from outside; the sign-in log (Audit) shows the caller's address, not a proxy's. (2) the same with a made-up header; the log must show the real address again, never `198.51.100.99`:
  `curl -s -o /dev/null -w '%{http_code}\n' -H 'X-Forwarded-For: 198.51.100.99' -H 'Content-Type: application/json' -d '{"login":"go-live-check","password":"wrong"}' https://<customer host>/api/iam/auth/sign-in`

## The install test
`build/release/test/install-test.sh --archive <archive> --profile onprem|saas --pg-host ... --pg-port ... --pg-admin-user ... --pg-admin-password ...`
on a **new** PostgreSQL server: checks `SHA256SUMS`, unpacks, plays the vendor (a test entitlement key and signed entitlement) and the two platform admins
(a test authenticator, `build/release/test/platform_admin.py`), runs `install.sh`, provisions one customer with the command line, runs the smoke suite, does the console's work on the
installed system (`console_steps.py`: a second person approves, a licence changes with the shipped signing command, the customer is suspended and resumed, a masked test copy is made, retired and made again) and
waits for the worker to run the customer's scheduled jobs. Evidence of the S1.53b runs: `docs/handoff/2026-12-07-S1.53b.md`.

`build/release/test/on-ubuntu-vm.sh --archive <archive>` boots a new virtual Ubuntu 24.04 server and runs `two-instances-test.sh` on it: two installations on one machine (CR-229; job `two-installations` of the workflow).

## Upgrades
Always: **the databases first, the hosts after.** The old hosts work on an upgraded database; the new hosts do not work on one that is not upgraded (R-2392).

**One customer on its own servers** (rehearsed with data, S1.76d: `docs/release/rehearsal-1-round-1.md`):
1. Unpack the new release beside the old one (never over it) and check it as above. Take a backup (`tenant-backup-restore.md`) and copy `api.env`, `worker.env` and `migrator.env`.
2. Stop the hosts. Run the new release's `deploy/install.sh --profile onprem --env /etc/erp/erp.env --generate-keys yes --start no` with the settings file of the first installation:
   it upgrades the control plane and the customer, and writes the settings files and units for the new folder. A large customer needs a time window
   (`docs/performance/release-1.0-load-report.md`, upgrade note).
   An installation from before R-3328 gets its settings files and units handed over to root by this run; nothing to do by hand.
   The first upgrade to a release with the operator's store (X2, R-3340) moves the database administrator's credential there and says so (`cluster <name>: … taken out of the hosts' store`). Then give the administrator
   a new password (`alter role`, the same in `ERP_PG_ADMIN_PASSWORD`, and `install.sh` once more) and copy the settings file to the vault again. **Going back to an older release after that:** its console and its commands look
   for the credential where they kept it: run the old folder's `cluster add` once with the old settings files.
3. Read the lines `REVIEW role` (`holds` a right to look at, or `lacks` rights, a reach or a field rule the ready-made role now has because its pages need them), `REVIEW setting` (a company where an approval is off that a new right of a ready-made role leans on), `REVIEW` of a database server, `REVIEW import template`, `REVIEW document template`, `REVIEW choice` (a text or an entry of a list the customer changed, so the release left it alone, R-3308), `REVIEW` of a store and `WARNING` it prints, copy the units, start the hosts, run `deploy/smoke.sh`.
   A store that carries the mark of another installation, or was not marked because it already holds files, is settled **before anybody closes a customer** (`customer-leaves.md`, "Once, before the first customer leaves").
4. If it went wrong, first read the reason `install.sh` printed: with the cause removed, the same command goes on where it stopped. A failed upgrade leaves the customer closed (503, maintenance). To go back instead:
   `tenant-backup-restore.md`, "When a customer must go back to a backup", with the old folder and the copied settings files; the script comes from the **new** folder. Keep both until the customer has worked for some days.

**Many customers:** `install.sh ... --control-plane-only yes` prepares the new release without touching a customer; then `docs/runbooks/fleet-releases.md`. It writes the settings files and units into `<ERP_STATE>/release-<version>/`, so an old host that restarts keeps reading its own.

The API version rule (`docs/runbooks/api-versioning.md`) keeps integrations working across a major version for one release.

## The upgrade rehearsal
`build/release/test/upgrade/upgrade-test.sh --old <archive> --new <archive> --profile onprem|saas --packs packs --entitlement-key <test key> --pg-host ... ` on a **new** PostgreSQL server (about 10 minutes): installs the
old release, fills a fictional customer through its API and worker, lets an upgrade **fail** and goes back from it, upgrades it, compares every table, every number series, 19 totals, every payslip PDF and what the people see, lets the
customer go on working, restores both backups, and tries the way back twice more: under the old release and with the new hosts staying. A table may change only when `snapshot.py` names it (`EXPECTED`) with the reason, and only in the rows and
columns it names; the customer's own roles, lists, texts and layouts never. A new release that changes something else adds its line there after somebody has looked. `snapshot.py prove` damages a copy to check the comparison itself.
**An old commit is packaged again only with `NuGetAudit=false`** (R-2391): a security warning published after it stops its build; the shipped programs are the same. Better: keep the archive of every release.
