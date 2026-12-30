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
`Backup__PostgresBin` (PostgreSQL 16 client tools), `Migrations__Root`, the file store (`Files__*`, `docs/runbooks/file-store.md`) and the console login `ConnectionStrings__ControlPlaneConsole`. The commands
`tenant environment …` read the same settings of the file store from `migrator.env` (`install.sh` writes them) and do nothing without them. A copy is restored
on the same PostgreSQL cluster as production; the cluster needs room for a second copy of the customer's database.

## Make a copy
- **Console:** Environments → **New copy** (role provisioning): customer code, UAT or sandbox, the copy's administrator (e-mail; receives the sign-in link),
  other test recipients (one per line: e-mail addresses, phone numbers or device serials; at most 50), host names (optional), and for a sandbox the days
  until it is removed (1 to 90). The progress shows the steps: register, back up production, restore, give the copy its own logins, new keys,
  **mask and check**, invite the administrator, open.
- **Command line:** `Erp.Host.Migrator tenant environment create --code acme --kind uat --admin-email tester@acme.example [--allow a@x,b@y] [--hosts acme-uat.example.com] [--days 14] --as <platform email> --otp <code>`.

If any step fails, the copy is dropped completely (its database, logins and host names); if that is not possible either, the row goes on saying "creating" and can be retired again. The console shows the step and the reason in words; when the check found something, also the tables and
columns, never a value. The reason stays on the page of the last attempt. Production is never changed by making a copy. If the host stops in the middle, nothing of the half-made copy can be opened:
make it again (what was left is removed first) or retire it. While somebody makes or retires a copy, a second attempt answers "in progress" and changes nothing.

## What masking guarantees (and how to check it)
- **Fails closed.** Every column the data design classes personal or restricted, and every encrypted or blind-index column, must have a rule in a
  module's masking profile (`Access/masking-profile.json` of the kernel and HR). A column without a rule stops the copy before anything is masked.
- **Made-up values are consistent inside one copy** (the same real value always becomes the same made-up value, so joins and duplicates still behave)
  and different in every other copy (each copy has its own secret, never stored).
- **Checked afterwards.** A sample of production's real values is hashed and searched for in every text column of the copy; one hit and the copy is dropped.
  An e-mail address, a number, a full name and any other whole value is searched for everywhere. A single **word** of a name (Habib, Punjab) is no sign by itself where the text names a
  thing or a business: the bank "Habib Bank", a unit, a course. Those columns are named in the masking profiles under `nobody`. `things`: a single word does not count, two neighbouring words of one
  person's name do. `businesses` (companies, banks, schools, employers, places, streets): names are not compared at all, so a business called after a person keeps its name in the copy. Everywhere else one word is
  enough to refuse the copy. A **user name** made of letters only ("zarmeena") counts as a word of a name, not as a whole value, in these columns; one with a digit, a dot or an `@` is searched for everywhere.
  **A new text column that names a thing goes on the list only when nobody can be named in it; in doubt it gets a rule instead.** A column people write in their own words (description, note, reason, instruction, body,
  message, help) needs a rule, or a reason of its own under `nobody.reasons`; the profile is refused without it (R-3506).
- **The report** (Environments → Masking report, or `tenant environment list`) shows per table how many rows were masked or cleared, and the profile
  versions used. It never shows a value.
- Values copied into other records are masked too: approval requests keep their ids and amounts, their text is replaced (so a copied request
  still routes, but a note or a proposed address reads `[masked]`); the dates in one record move together by the same number of days, as dates of birth do, and whole numbers of seven digits or more
  get other digits; custom fields keep their yes-or-no answers, their dates move, their numbers get other digits and their text is lost;
  waiting and sent events of production are removed, so nothing of production is dispatched from the copy.
- Shipped configuration (settings, option lists, roles, templates, workflows) is copied as it is; texts in which somebody may have typed a person's name (announcements, a course's trainer, job descriptions, articles, notices,
  task instructions, questionnaires, notes and reasons, the settings an administrator writes as a text) read `[masked]`, and saved views and the customer's own wording of the product's texts are removed. A test copy shows the
  shipped wording.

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
- The database and the copy's logins are dropped, its files, keys and stored secrets deleted, its host names removed and any support access to it revoked. This cannot be undone. The row stays in the
  list as history, and a new copy of the same kind can be made at once, with new keys and the same address.
- Sandboxes past their date are retired by the API host every 10 minutes (`Platform__SandboxExpiryMinutes`), or at once with `tenant environment expire`.
  A sandbox past its date stops answering even before that.

## Troubleshooting
| What you see | Why | What to do |
| --- | --- | --- |
| "This customer's licence has no test environments" | add-on missing | add `platform.environments` to the customer's licence |
| "already has a copy of this kind" | one UAT and one sandbox per customer | retire the old copy first |
| Failed at **mask** with a column name | a new personal column has no masking rule | a product defect: the module's `masking-profile.json` needs the rule (the test `FR_KRN_TEN_05_S163b_the_shipped_masking_profiles_cover_every_classed_and_binary_column` catches it in CI); no copy can be made until it is fixed |
| Failed at **mask**, "may still hold a real person's value", with a list of tables and columns | the check found a value, or a word, of a real person there | first look at the customer's own data: a person's name typed where a thing is named (a unit called after somebody). Correct it in production or keep the refusal. Otherwise it is a gap in a profile: report the names of the columns (never the value) |
| "in progress" | somebody else, or another host, is making or retiring this copy | wait and look again |
| Failed at **backup** or **restore** | backup settings or disk | check `Backup__*`, `ERP_BACKUP_KEY`, free space on the cluster |
