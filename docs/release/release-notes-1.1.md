# Release notes 1.1 (in preparation)

## Upgrade notes
- Not applicable to customers: a development or test database migrated from `main` between #316 and the restore of `V202612121411__kernel__design_s1_74b.sql`
  refuses to migrate (`checksum_changed`). Recreate it, or have the operator correct its `meta.schema_history` row (R-1607).
- Early salary release (S1.82a, CR-201): the shipped month-end payslip now shows what was already paid early and what is carried to later months. The upgrade does not change a template that already exists, so for a customer made
  before this version an administrator adds the new shipped text as a new version of the template `payslip` (English and Urdu) before the first early salary run (R-2178; `docs/runbooks/payslips.md`).
