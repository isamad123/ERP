# Runbook: vendor platform console (S1.17a)

The console is where vendor staff sign in to manage the platform: platform users and roles, and the platform audit. Customers,
entitlements and lifecycle actions arrive with part S1.17b. It runs in the API host (architecture reference section 3; ruling Q1)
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
(delete on credentials and authenticators, for a sign-in reset) and select and insert on `cp.platform_audit`. Every other control-plane
table stays read-only or closed to it.

## Sign-in rules (fixed, ruling Q4)
- Password and a current authenticator code, always. No e-mail code, no remembered browser.
- Five wrong passwords or codes lock the account for 15 minutes (the console and the command line count together).
- A session ends after 15 minutes without a request and 8 hours after sign-in, whatever happens. Every request checks the session
  again, so a disabled person is signed out at once.
- Passwords: at least 10 characters, three of capital letters, small letters, digits, symbols.

## First platform admin
1. `M migrate` creates the first platform admin from `ERP_PLATFORM_ADMIN_EMAIL` and `ERP_PLATFORM_ADMIN_NAME` (not yet able to sign in).
2. `M platform admin-link --email <that e-mail> --host <console host name>` prints a one-time activation link (72 hours). Give it to the
   person privately. They open it on the console host, scan the QR code with an authenticator app, choose a password and enter the first code.
3. The command works only while **no** platform admin can sign in. Later admins and every other person are added in the console
   (Platform users, "Add platform user"), which shows the link once.

Recovery of an admin who lost their authenticator or password: another platform admin uses "Reset sign-in" in the console. When nobody
else can (a single admin, or all of them locked out), on the migrator host:
`M platform admin-link --email <their e-mail> --host <console host> --recover yes --reason "phone replaced"`. It works even while other
admins can sign in; their password, authenticators and sessions are removed, a new link is printed, and the audit row records the
recovery and the reason. Host access with `ERP_SECRETS_KEY` is the root of trust of the platform (R-100, R-101). Nobody can change, disable or reset
their own account, and the last platform admin who can sign in cannot be demoted or disabled.

## Roles (one per person, ruling Q3)
| Role | May |
| --- | --- |
| `platform_admin` | platform users and roles, the platform audit, approvals (S1.17b), customer Super Admin recovery |
| `provisioning` | create, suspend and resume customers, first-administrator links, mail connectors, pack publication |
| `licensing` | entitlements (apply; approvals of others' changes in S1.17b) |
| `support` | the platform audit, backups and restores |
| `read_only` | the customer list (S1.17b) and the platform audit |

## The command line under the same rules (R-037, ruling Q5)
Commands that change customers or entitlements need `--as <platform e-mail> --code <current authenticator code>` of a person whose role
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
