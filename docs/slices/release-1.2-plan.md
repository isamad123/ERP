# Release 1.2 plan (started in parallel with the last work of 1.1; CR-198, R-1900 to R-1909)

> **Superseded in naming by CR-200 and R-1990 (2026-12-25): this is the rest of Release 1, shipped together with everything else. Nothing here waits for a separate release; the merge hold of R-1900 is lifted.**
Status: **product owner told the coordinator directly on 2026-12-24 to start Release 1.2 in parallel with 1.1 and to make sure nothing conflicts (R-1900).** Scope below is what the product owner already moved to 1.2; nothing new is added. Each part still gets its own slice file and, where class B, a fresh Opus review.

## How it runs without touching 1.1 (R-1900)
- Every 1.2 part is built on its own branch from the latest `main` and opens a pull request, **but no 1.2 pull request merges until Release 1.1 has shipped**; the coordinator then releases them one at a time (same rule as the redesign, R-1860).
- A 1.2 part touches only its own module area; shared files (registers, CLAUDE.md, generator, manifests) are edited in a small last commit and rebased after each 1.1 merge. Register rows use the reserved number blocks below.
- 1.1 keeps priority on the CI runners: at most **two** 1.2 build sessions at the same time until 1.1 ships.
- Migrations of 1.2 sort after every 1.1 file (a new date in `codegen-settings.yaml`, like R-639).
- Phone app work waits for the app size decision (budget to 3.3 MB, R-1861).

## Scope (all moved to 1.2 by earlier rulings)
1. **S1.80a Audit anchor speed-up (R-1816, class B).** Started 2026-12-24 (CR-197, R-1890 to R-1899).
2. **S1.76 assurance (R-1781):** a offline and contract matrix, b mobile security review and pen-test brief (incl. certificate pinning, R-1801 sign-in limit, R-1804 libraries, R-1805 location notice order), c load and scale test, d re-run after the redesign and the diet.
3. **Items moved by R-1650/R-1780:** FR-ADM-LOC-03, INT-06, ADM-INT-03, EXP-04, EXP-08, LON-06, R-182, S1.75b, S1.74d.
4. **Known 1.1 limits to close:** R-1798, locked or read-only customer rejecting waiting phone actions (found in the #365 review), R-1754 legal answer, R-1719, R-1718.
5. **The redesign (CR-195, S1.79 a to d)**, built and held; part d needs the app size decision.

## Order
S1.80a, then S1.79 parts b and c (web), then S1.76a and b (the stopped branches `claude/s176a-offline-contract` and `claude/s176b-security-review` are the starting point), then item 3 and 4 as slice files are approved, S1.76c and d last (load test re-run on the final code).
