# Release notes 1.1 (in preparation)

## Upgrade notes
- Not applicable to customers: a development or test database migrated from `main` between #316 and the restore of `V202612121411__kernel__design_s1_74b.sql`
  refuses to migrate (`checksum_changed`). Recreate it, or have the operator correct its `meta.schema_history` row (R-1607).
- **Failed sign-ins are limited per address** (R-1801): 60 refused answers in a minute on one sign-in step, then "too many attempts" until the next minute, counted per customer; a phone or browser the person has used before still gets in (R-2321: browsers get the cookie `__Secure-erp_kb`; one that has not signed in since the upgrade counts as new); 20 requests a minute for a password link. Before the upgrade, name **every**
  proxy or load balancer on another machine in `ERP_TRUSTED_PROXIES`, commas between them; the proxy on the same machine is trusted by itself, also beside others (R-2311, R-2320: until now the installer's setting had no effect).
  The outermost proxy must write `X-Forwarded-For` itself (`docs/runbooks/release-and-install.md`). Host settings `SignIn__FailuresPerAddressPerMinute` and `SignIn__PasswordLinksPerAddressPerMinute` (0 = off when the proxy limits instead).
- **Own pay on a phone** (R-2318): a letter that states the salary asks for the password first, like payslips; other systems that read pay with a **phone's** session get the same refusal. Browsers and API clients notice nothing.
- Early salary release (S1.82a, CR-201): the shipped month-end payslip now shows what was already paid early and what is carried to later months. The upgrade does not change a template that already exists, so for a customer made
  before this version an administrator adds the new shipped text as a new version of the template `payslip` (English and Urdu) before the first early salary run (R-2178; `docs/runbooks/payslips.md`).
