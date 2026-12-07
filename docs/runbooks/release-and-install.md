# Runbook: release package and installation from scratch (S1.53b, Build item 8)

## What a release is
One archive, `erp-<version>-onprem.tar.gz`, used for on-premises and SaaS hosts alike (NFR-20: the same build serves both), plus three container images
made from it, and `SHA256SUMS` of the archive and the images. The archive holds one folder `erp-<version>/`:

| Folder or file | Contents |
| --- | --- |
| `api/`, `worker/`, `migrator/` | The three hosts (framework-dependent .NET 10, Release build). The migrator carries the migration files, access manifests and edition templates. |
| `web/` | The web application (production build within its size budgets) and `shipped-texts.json` |
| `deploy/install.sh` | Install from scratch (below); `deploy/smoke.sh` the smoke suite; `deploy/profiles/{onprem,saas}.env.example`; `deploy/systemd/` units; `deploy/containers/Dockerfile` |
| `docs/` | Release notes and go-live checklist (`docs/release/`), the operator runbooks, the security review, the restore drill report, the data classification |
| `licences/` | The NuGet and npm licence inventories (the licence gates' tables; every package passed D-09), `dependencies.md`, the allow list |
| `release-manifest.json` | Every file of the folder with its SHA-256 and size, the version, the source commit and the build time, **signed with the vendor's release key** (ECDSA P-256, the S1.03 key tools, as entitlements) |
| `VERSION` | The version |

The build is **reproducible**: the same commit gives the same archive bytes (file times are the commit's time, names sorted, owner 0, gzip without a name, the
.NET build deterministic with mapped paths). The release workflow builds it twice and compares.

## Build a release (vendor)
```
build/release/package.sh --version 1.0.0 --out out/release --key-id rel-2026-1 --private-key /vault/release-private.pem
```
Needs the .NET SDK of `global.json`, Node 22 with corepack, python3. The licence gates must pass or the build stops. Without `--key-id` the manifest stays
unsigned (a test build). The release key is created once, like the entitlement key, and kept offline:
`openssl ecparam -name prime256v1 -genkey -noout | openssl pkcs8 -topk8 -nocrypt -out release-private.pem` and
`openssl ec -in release-private.pem -pubout -out release-public.pem`; the public key is handed to every customer's operator with the first release.
The manual workflow **release** (Actions, Run workflow) does all of it on a clean runner: package twice and compare, container images, and the install test
of both profiles on a fresh PostgreSQL 16 server. With the repository secrets `RELEASE_SIGNING_KEY` and `RELEASE_KEY_ID` it signs.

Container images (from the release folder): `docker build -f deploy/containers/Dockerfile --build-arg HOST=api|worker|migrator -t erp-<host>:<version> .`
They add Chromium, QPDF, the PostgreSQL 16 client and Noto fonts to the .NET runtime; settings come from the environment, secrets are mounted.

## Check a release before installing (operator)
```
sha256sum -c SHA256SUMS                     # next to the archive
tar -xzf erp-1.0.0-onprem.tar.gz && cd erp-1.0.0
dotnet migrator/Erp.Host.Migrator.dll release verify --folder . --public-key release-public.pem
```
`release verify` prints `N files verified, signature valid (key)` or names every missing, changed or added file and exits 4. `install.sh` runs it first.

## Install from scratch
Prerequisites on the host: the ASP.NET Core 10 runtime, PostgreSQL 16 (a server and the client tools), openssl, Chromium, QPDF, ClamAV (clamd), and for
browsers HTTPS in front (`docs/runbooks/tenant-operations.md`). Then:

1. Copy `deploy/profiles/onprem.env.example` (one customer on its own servers) or `saas.env.example` (many customers created in the console) to
   `/etc/erp/erp.env` (mode 600) and fill it in. Keys left empty are made with `--generate-keys yes` and must then be copied to the operations vault.
2. `deploy/install.sh --profile onprem --env /etc/erp/erp.env --public-key release-public.pem --generate-keys yes --start yes`
   It verifies the release, creates the control-plane database and its owner login, runs `migrate`, registers the database server and the vendor's
   entitlement (and pack) keys, creates the API's least-privilege control-plane logins (`cp_api`; SaaS also `cp_console`), writes `api.env`,
   `worker.env`, `migrator.env` and the systemd units into the state folder, and with `--start yes` starts both hosts and waits for `/health`.
   Running it again is safe: every step checks what is already there.
3. Activate the first platform admin (a person, by design, R-037): the command printed at the end issues the link; open it on the console host, choose a
   password, scan the authenticator code.
4. The platform admin invites the people who run customers (console, Users): the admin role itself may not create customers (fixed role matrix,
   S1.17a); a person with the `provisioning` role does. Their activation link is e-mailed through the relay (`ERP_SMTP_*`), never shown.
   On-premises, that person provisions the customer with the vendor's signed entitlement (`M entitlement draft` for version 1, signed by the vendor):
   `M tenant provision --code <c> ... --entitlement <file> --as <their e-mail> --otp <authenticator code>` (`docs/runbooks/tenant-operations.md`).
   SaaS: they create customers in the console wizard (`docs/runbooks/platform-console.md`).
5. `deploy/smoke.sh --url http://127.0.0.1:5080 --console <console host> --customer <customer host>` must report `0 check(s) failed`.
6. Work through `docs/release/go-live-checklist-1.0.md`.

## The install test
`build/release/test/install-test.sh --archive <archive> --profile onprem|saas --pg-host ... --pg-port ... --pg-admin-user ... --pg-admin-password ...`
on a **new** PostgreSQL server: checks `SHA256SUMS`, unpacks, plays the vendor (a test entitlement key and signed entitlement) and the first platform admin
(a test authenticator, `build/release/test/platform_admin.py`), runs `install.sh`, provisions one customer with the command line, runs the smoke suite and
waits for the worker to run the customer's scheduled jobs. Evidence of the S1.53b runs: `docs/handoff/2026-12-07-S1.53b.md`.

## Upgrades
Install the new release folder beside the old one, verify it, stop the hosts, run the new migrator's `migrate` (customers one at a time, in a maintenance
window for large ones: `docs/performance/release-1.0-load-report.md`, upgrade note), point the units at the new folder and start them. The API version rule
(`docs/runbooks/api-versioning.md`) keeps integrations working across a major version for one release.
