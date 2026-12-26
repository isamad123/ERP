# Release notes 1.1 (in preparation)

## Upgrade notes
- Not applicable to customers: a development or test database migrated from `main` between #316 and the restore of `V202612121411__kernel__design_s1_74b.sql`
  refuses to migrate (`checksum_changed`). Recreate it, or have the operator correct its `meta.schema_history` row (R-1607).
- **Failed sign-ins are limited per address** (R-1801): 60 refused answers in a minute on one sign-in step, then "too many attempts" until the next minute. Before the upgrade, name every
  proxy on another machine in `ERP_TRUSTED_PROXIES`, commas between them; a proxy on the same machine is found by itself (R-2311: until now the installer's setting had no effect). Host setting `SignIn__FailuresPerAddressPerMinute` changes the number (0 switches it off when the proxy limits instead).
- Early salary release (S1.82a, CR-201): the shipped month-end payslip now shows what was already paid early and what is carried to later months. The upgrade does not change a template that already exists, so for a customer made
  before this version an administrator adds the new shipped text as a new version of the template `payslip` (English and Urdu) before the first early salary run (R-2178; `docs/runbooks/payslips.md`).
