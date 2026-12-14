# Test environments: UAT and sandbox copies of a customer (S1.63b)

A customer can have, besides production, one **UAT** copy and one **sandbox** copy (FR-KRN-TEN-05; CR-139, rulings R-750 to R-759 and R-764 in
`docs/registers/risks-and-changes.md`). A copy is a separate database made from a fresh backup of production. Before anybody can open it, every name,
contact, identifier, bank detail, free-text note and file is replaced by made-up values, it gets its own keys and logins, its stored secrets are cleared
and it may send e-mail only to the test recipients you list. A sandbox is removed on its date; a UAT copy stays until you retire it.

## What the customer needs
- The licence add-on **`platform.environments`** (`entitlement draft|apply`, or the console's entitlement page). Without it a copy is refused.
- A host name for the copy that resolves to the same proxy as production. Without one the copy gets `<production label>-uat.<rest>` or `-sandbox`.

## What the console host needs
The API host that makes copies needs the same settings as backups (`docs/runbooks/tenant-backup-restore.md`): `Backup__Folder`, `ERP_BACKUP_KEY`,
`Backup__PostgresBin` (PostgreSQL 16 client tools), `Migrations__Root`, and the console login `ConnectionStrings__ControlPlaneConsole`. A copy is restored
on the same PostgreSQL cluster as production; the cluster needs room for a second copy of the customer's database.

## Make a copy
- **Console:** Environments → **New copy** (role provisioning): customer code, UAT or sandbox, the copy's administrator (e-mail; receives the sign-in link),
  other test recipients (one per line: e-mail addresses, phone numbers or device serials; at most 50), host names (optional), and for a sandbox the days
  until it is removed (1 to 90). The progress shows the steps: register, back up production, restore, give the copy its own logins, new keys,
  **mask and check**, invite the administrator, open.
- **Command line:** `Erp.Host.Migrator tenant environment create --code acme --kind uat --admin-email tester@acme.example [--allow a@x,b@y] [--hosts acme-uat.example.com] [--days 14] --as <platform email> --otp <code>`.

If any step fails, the copy is dropped completely (its database, logins and host names) and the console shows the step and the problem's name. Production
is never changed by making a copy.

## What masking guarantees (and how to check it)
- **Fails closed.** Every column the data design classes personal or restricted, and every encrypted or blind-index column, must have a rule in a
  module's masking profile (`Access/masking-profile.json` of the kernel and HR). A column without a rule stops the copy before anything is masked.
- **Made-up values are consistent inside one copy** (the same real value always becomes the same made-up value, so joins and duplicates still behave)
  and different in every other copy (each copy has its own secret, never stored).
- **Checked afterwards.** A sample of production's real values is hashed and searched for in every text column of the copy; one hit and the copy is dropped.
- **The report** (Environments → Masking report, or `tenant environment list`) shows per table how many rows were masked or cleared, and the profile
  versions used. It never shows a value.
- Values copied into other records are masked too: approval requests keep their ids, amounts and dates but their text is replaced (so a copied request
  still routes, but a note or a proposed address reads `[masked]`); custom fields keep their numbers, dates and yes-or-no answers and lose their text;
  waiting and sent events of production are removed, so nothing of production is dispatched from the copy.
- Shipped configuration (settings, option lists, roles, templates, workflows) is copied as it is; it holds no personal data.

## Using a copy
- Its address shows a coloured banner on every page: **UAT copy** or **Sandbox**, when it was copied and, for a sandbox, when it is removed.
- People sign in with the copy's own accounts: the administrator invited by e-mail adds others. Production's passwords, sessions, API keys,
  authenticators and phones do not work in a copy (they were cleared).
- E-mail goes only to the test recipients; every other message is marked "not sent: a test copy sends only to its allow-list" in the delivery log.
  Clock machines are not polled or sent commands unless their serial is on the list.
- The licence, its usage readings and the audit anchors belong to production: the copy does not refresh the licence or publish anchors. Its own audit
  chain starts at its creation.
- An upgrade reaches copies too: plain `migrate` migrates each masked copy after production (`--tenant acme-uat` migrates one copy); a fleet run plans
  copies as non-production databases, first.

## Retire a copy
- **Console:** Environments → **Retire** with a reason; or `tenant environment retire --code acme-uat --reason "<text>" --as <email> --otp <code>`.
- The database and the copy's logins are dropped, its host names removed and any support access to it revoked. This cannot be undone.
- Sandboxes past their date are retired by the API host every 10 minutes (`Platform__SandboxExpiryMinutes`), or at once with `tenant environment expire`.
  A sandbox past its date stops answering even before that.

## Troubleshooting
| What you see | Why | What to do |
| --- | --- | --- |
| "This customer's licence has no test environments" | add-on missing | add `platform.environments` to the customer's licence |
| "already has a copy of this kind" | one UAT and one sandbox per customer | retire the old copy first |
| Failed at **mask** with a column name | a new personal column has no masking rule | a product defect: the module's `masking-profile.json` needs the rule (the test `FR_KRN_TEN_05_S163b_the_shipped_masking_profiles_cover_every_classed_and_binary_column` catches it in CI); no copy can be made until it is fixed |
| Failed at **mask** with "production values found" | the scan found a real value | a product defect in a profile; report the table name (never the value) |
| Failed at **backup** or **restore** | backup settings or disk | check `Backup__*`, `ERP_BACKUP_KEY`, free space on the cluster |
