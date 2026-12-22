# Release notes 1.1 (in preparation)

## Upgrade notes
- Not applicable to customers: a development or test database migrated from `main` between #316 and the restore of `V202612121411__kernel__design_s1_74b.sql`
  refuses to migrate (`checksum_changed`). Recreate it, or have the operator correct its `meta.schema_history` row (R-1607).
