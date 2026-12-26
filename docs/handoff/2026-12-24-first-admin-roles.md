# Handoff: the first administrator can give HR and payroll roles (CR-210)

**State:** built and tested on branch `fix/first-admin-hr-roles`, reviewed three times (`docs/reviews/CR-210-review.md`), high and medium findings of this change fixed; an older medium one is open as R-2140.

**What changed.** A tenant administrator may give a standard role (`iam.roles.source = 'module'`) to somebody else without holding its permissions. Code:
`AccessAdministrationService.cs` (`CheckGivenRolesAsync`, `AdministratorMayGiveAsync`, `GainsAsync`, `NeedsSecondPersonAsync`), its `.Changes.cs` (approval) and
`.Pending.cs` (inbox), `AccessChanges.cs` (`GrantedUnheld`). No table, endpoint, permission, setting or text was added; three event payloads gained `granted_unheld`.

**Safeguards.** Only the Tenant Admin role, for its own company; never to oneself, directly, through a group, or by joining the group while the request waits; a
sensitive role always waits for a second person, also with `iam.maker_checker.sensitive_roles` off; adding permissions, copying roles, and giving customers' own or
pack roles keep the strict rule.

**Holding is measured by reach.** `ICallerAccess.CoversReachAsync` (additive) compares company and data scope (`ScopeRule.Reaches`): used for roles given, permissions
added, scopes set and roles copied. The last three need access for **all companies**, because a role may be given for any of them.

**For the reviewer to look at.** (1) The gate's advisory lock is now taken before the check of roles given (a group's roles and members cannot change between check
and write). (2) Accepted by the product owner: one administrator can make a second account an administrator and approve from it; every step is recorded.
(3) A lone administrator still switches the setting off to appoint the second one (S1.06 Q6, unchanged; runbook `tenant-operations.md`).

**Tests:** `tests/Erp.IntegrationTests/Access/AdministratorRoleGrantTests.cs`. **Local runs on this PC's WSL are unreliable:** its clock jumps about 160 seconds
ahead for a moment every 5 seconds (two time sources disagree), which gives random 401, 404 and time-outs; rerun a failed test alone, or rely on CI.

**Also:** the runbook on `docs/windows-wsl-runbook-fixes` calls this blocker "R-622, CR-132"; those numbers belong to other rulings, use CR-210 when it merges.
