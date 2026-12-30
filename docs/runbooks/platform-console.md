# Runbook: vendor platform console (S1.17a, S1.17b)

The console is where vendor staff sign in to manage the platform: platform users and roles, the platform audit, the customer list, the provisioning wizard,
entitlement changes, suspend and resume, legal hold, backups and the requests that wait for a second person (S1.17b). It runs in the API host (architecture reference section 3; ruling Q1)
and answers **only** on the host names in `Platform__HostNames`. It never answers on a customer's host name, and customer pages and
endpoints never answer on a console host name. The console shows no customer business data.

## Settings of the API host

| Setting | Meaning |
| --- | --- |
| `Platform__HostNames` | Console host names, comma separated (for example `console.vendor.example`). Empty: the console is off. A name that is not a host name stops the start. Never also register it as a customer domain. |
| `Platform__Audience` | Optional; audience of console tokens (default `erp-platform-console`). Must differ from `Auth__Audience`. |
| `Web__Root` | The web build folder; it holds `platform.html`, the console's page, next to `index.html`. |

Console tokens are signed with the console's own ES256 key (secret store folder `platform/console-token-signing/`), never with the
customer key; a customer token is refused by every console endpoint and a console token by every customer endpoint. Authenticator
secrets of vendor staff are encrypted with the platform field key (`platform/field-key-v1`). `M migrate` creates both keys; the API
refuses to start with console host names but no key. Serve the console over HTTPS on port 443 only (activation links carry the host name without a port): its refresh token is a `Secure`, `HttpOnly`,
`SameSite=Strict` cookie (`__Secure-erp_prt`, path `/api/platform/auth`). Optionally, run a separate API host on a private network for
the console names only.

`M migrate` also grants the API's control-plane login (role `cp_api`) what sign-in and user administration need: select, insert and
update on `cp.platform_users`, `cp.platform_credentials`, `cp.platform_mfa_devices`, `cp.platform_sessions`, `cp.platform_tokens`
(delete on credentials and authenticators, for a sign-in reset), select, insert and update on `cp.platform_requests` (S1.17b), select, insert, update and delete on
`cp.platform_saved_views` (S1.17b), select and insert on `cp.platform_audit` and select on `cp.fleet_runs` and `cp.fleet_run_tenants` (S1.63a: the fleet dashboard reads with it). Every other control-plane table stays read-only or closed to it. The role `cp_console` (S1.17b) is the second login
for the customer actions: select, insert and update on the customer, domain, database, module version, entitlement and usage tables and, from S1.63a, on `cp.fleet_runs` and `cp.fleet_run_tenants` (fleet runs execute in the console's background, R-670), insert on the licence events and the audit, never delete.

## Sign-in rules (fixed, ruling Q4)
- Password and a current authenticator code, always. No e-mail code, no remembered browser.
- Five wrong passwords or codes lock the account for 15 minutes (the console and the command line count together).
- A session ends after 15 minutes without a request and 8 hours after sign-in, whatever happens. Every request checks the session
  again, so a disabled person is signed out at once.
- Passwords: at least 10 characters, three of capital letters, small letters, digits, symbols.

## The two platform admins
**An installation starts with two, two different people** (R-3471): whatever one asks for (a licensing person, a licence, suspending a customer, a release, a move) another one approves, and there is no way
round that. `migrate` prints how many are active, and a warning while it is only one.
1. `M migrate` creates both from `ERP_PLATFORM_ADMIN_EMAIL`, `_NAME` and `ERP_PLATFORM_ADMIN2_EMAIL`, `_NAME` (not yet able to sign in; `install.sh` asks for both). The second one is made only while fewer than two
   are active, so it never brings back somebody who left. An older installation with one admin: set the two `ERP_PLATFORM_ADMIN2_*` values, run `migrate`, then print the link.
2. `M platform admin-link --email <that e-mail> --host <console host name>` prints a one-time activation link (72 hours). Give it to the
   person privately. They open it on the console host, scan the QR code with an authenticator app, choose a password and enter the first code.
3. The command works without `--recover` while **no** platform admin can sign in, and for an admin `migrate` made who never activated: the second one, also after the first signed in. Give each link only to its
   owner. Later admins and every other person are added in the console
   (Platform users, "Add platform user"). Since S1.17b the activation link of a person added or reset in the console is **e-mailed to that person** through
   the operator relay and never shown (see "Mail" below); adding or resetting a `platform_admin` or `licensing` person waits for a second admin (Requests).

**Nobody approves a person's requests whose account they made, reset or sent a new link to by that person** (S1.17a, R-360). So the first admin is not offered "Send the link again" for the second one while nobody
else could approve: a lost or expired link is printed again **on the server** (step 2), which bars nobody (G31, R-3507). If it happened all the same (a link sent before this update), the way back is:
1. the person whose link was sent again signs in and asks for a **third** platform admin (Platform users, "Add platform user"); the first one approves that. This works, because the bar holds in one direction only;
2. the third person activates and approves what the first asks for. Keep the third admin: without them the first one's requests would wait for nobody again.

Recovery of an admin who lost their authenticator or password: another platform admin uses "Reset sign-in" in the console. When nobody
else can (a single admin, or all of them locked out), on the migrator host:
`M platform admin-link --email <their e-mail> --host <console host> --recover yes --reason "phone replaced"`. It works even while other
admins can sign in; their password, authenticators and sessions are removed, a new link is printed, and the audit row records the
recovery and the reason. Host access with `ERP_SECRETS_KEY` is the root of trust of the platform (R-100, R-101). Nobody can change, disable or reset
their own account, and the last platform admin who can sign in cannot be demoted or disabled.

## Roles (one per person, ruling Q3)
| Role | May |
| --- | --- |
| `platform_admin` | platform users and roles, the platform audit, approving requests (people, suspend, resume, entitlement changes), legal hold, customer Super Admin recovery, **starting an approved deletion** of a customer who left (`platform.tenants.delete`) |
| `provisioning` | create customers (the wizard), **ask** to suspend or resume, to close, delete or move a customer, start an approved move, first-administrator links, mail connectors, pack publication |
| `licensing` | draft and ask for entitlement changes, apply the issuer's signed file, approve **another person's** entitlement change |
| `support` | the platform audit, backups ("back up now", history) and restores (the command line) |
| `read_only` | the customer list, a customer's page, the requests and the platform audit |

## The command line under the same rules (R-037, ruling Q5)
Commands that change customers or entitlements need `--as <platform e-mail> --otp <current authenticator code>` (S1.53b, R-541; `--code` is still taken where the customer is named with `--tenant`) of a person whose role
allows the command (see `M help`, marked `[as]`): `tenant provision`, `tenant suspend|resume`, `tenant backup|restore`,
`tenant admin-activation-link`, `tenant admin-role-repair|admin-grant|admin-revoke`, `entitlement apply`, `mail sender|server|clear`,
`pack publish`, `audit verify`. Without them, or with a wrong or reused code, or a role that may not, the command stops with exit code 2.
Every attempt is in `cp.platform_audit` as `platform.cli` (success, refused or failed). A code works once: wait for the next one between
two commands. The check protects against mistakes and against people without host access; whoever holds the migrator host and its secret
key can compute any person's code, so keep that access to the few people trusted with every customer (R-101). The set-up commands stay host-only, as before (`migrate`, `cluster add`, `signing-key add`, `auth-key rotate`,
`platform admin-link`, and the maintenance and read commands); they are recorded against `ERP_PLATFORM_ACTOR`.

## Platform audit
Every sign-in, failure, session end, activation, user change, refusal and command is a row of `cp.platform_audit` (append-only) with the
person (none for an unknown e-mail: the e-mail typed is in the details), the caller's address, the request's correlation id
(`X-Correlation-Id` of the answer) and the outcome. Read it in the console (Platform audit; filters by dates, action, outcome, customer).


## Customers, wizard, entitlements, lifecycle and requests (S1.17b)
The console never shows a customer's business data: everything on these pages is read from the control plane.

**Settings of the API host for these pages**

| Setting | Meaning |
| --- | --- |
| `ConnectionStrings__ControlPlaneConsole` | A second control-plane login (member of the role `cp_console`, created by `migrate` when it may create roles; give the API host a login `in role cp_console`) for creating customers, applying entitlements, suspend, resume, legal hold and backup records. Without it the console uses the sign-in login, which in production must stay read-mostly (R-099, R-360). |
| `Migrations__Root` | Folder of the migration scripts (`src/...` layout as the migrator's `ERP_MIGRATIONS_ROOT`); default `migrations` next to the host. Needed to create a customer and to apply an entitlement that adds a module. |
| `Backup__Folder`, `ERP_BACKUP_KEY`, `Backup__PostgresBin` (or `ERP_PG_BIN`, as the migrator's) | Where "back up now" writes, the key (base64 of 32 random bytes) and the folder of the PostgreSQL 16 tools (the tools must match the server's major version); without folder and key the console says "backups are not set up". |
| `Mail__Smtp__Host`, `Mail__Smtp__Port`, `Mail__Smtp__Security`, `Mail__Smtp__Username`, `Mail__Smtp__PasswordRef`, `Mail__From` | The operator relay (as the worker's, docs/runbooks/mail-setup.md): the API host now sends the activation link of a platform person and the first administrator's invitation. |
| `Platform__OnCallEmail` | S1.63a (R-678): the platform's on-call address. A customer a fleet release put into maintenance, a stopped release and a failed rollback are e-mailed there through the operator relay (codes only, never a customer value). Without it nothing is sent; the fleet page and the audit still show it. |
| `Platform__Offboarding__LegalKeepDays` | G19 (R-3373): full days the law wants the data of a customer who left to be kept (`ERP_LEGAL_KEEP_DAYS` for `install.sh`). No default: while it is not set, nothing can be deleted. |
| `FileExchange__Root` | G19: the exchange folder of the worker host, here too, so that a deletion finds the customer's folder. Needed only where customers exchange files through a shared folder. |
| `Platform__SmokeTest__BaseAddress` | Optional: where the smoke test calls instead of the customer's own address (for a private balancer; the customer's host name is sent in the Host header). |

**Mail.** The activation link of a platform person (added, reset or "send the link again") goes to that person's e-mail address only. If no relay is set up or it
refuses, the person is still saved, the console says the e-mail could not be sent, and a platform admin uses "Send the link again" later. The link is in no answer, no log and no
audit row. The host-only `platform admin-link` is the only place that prints a link.

**Customer list** (`/customers`): name, code, status, region, cluster, edition, modules, users, storage, licence state, version, last activity and health, with filters, sort,
saved views (your own) and CSV (the export is in the platform audit). Licence state is worked out on the UTC date; health follows `CustomerHealth` (R-359).

**Provisioning wizard** (`/customers/new`, role `provisioning`): details, cluster, edition and entitlement, domain, first administrator, then review and create. The edition
templates are placeholders written out in full; the issuer signs one offline (`entitlement sign`, docs/runbooks/tenant-operations.md) and the signed file is pasted in the last step. The console's own
host name is refused as a customer domain. The run shows each step; when a step fails the page says which and the same call ("Retry") resumes it. At the end the first
administrator's invitation is e-mailed and the smoke test runs (domains reach the customer, database answers, health and sign-in page answer on its address, invitation sent); it can be run again from the API (`POST /api/platform/customers/{code}/smoke-test`).

**Entitlement change** (customer page, Entitlements, role `licensing`): fill only what changes (effective date, modules, limits, add-ons, edition, end date, maintenance date), show the difference, ask. A platform admin or another
licensing person approves (never the asker). The text gets its licence number (`licence_id`) when the change is asked for, so the number is approved too, and `entitlement sign` keeps it (R-3503): sign the
text of the request, never the text of the preview. The approved payload is then signed offline by the issuer and the signed file is sent on the Requests page ("Apply the signed file"); it is applied only when it carries exactly the
approved payload and a registered key signed it. A future effective date makes the new version `scheduled`; the hourly licence loop activates it. History lists who asked, approved and applied each version.

**Requests** (`/requests`): the open requests, mine, or all recent ones. A request ends after seven days. Approving needs the role (people and suspend or resume: platform admin; entitlement change: licensing or platform admin), never your own request,
never one about your own account, and never one asked by the person who created or reset your account. Refusals say which rule applied and are in the audit.

**Lifecycle:** suspend and resume are asked for by `provisioning` with a reason and approved by a platform admin; legal hold on or off is a platform admin's own action with a reason; "back up now" (role `support`) runs in the background and shows in the backup history.
**Leaving and moving** (G19): the tabs "Leaving" and "Server" of a customer: `docs/runbooks/customer-leaves.md`, and "Moving a customer" in `tenant-operations.md`.

## Fleet releases (S1.63a)
The fleet page (`/fleet`, permission `platform.fleet.read`) and its runbook: `docs/runbooks/fleet-releases.md`.
