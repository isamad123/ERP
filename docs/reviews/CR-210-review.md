# CR-210 review: a tenant administrator gives standard roles to others

Reviewed: `04123ac9` against the product owner's ruling of 2026-12-24 ("Yes, with safeguards"). Reviewer: fresh Opus session, class B, reading only (nothing built or run).
**Verdict on `04123ac9`: do not merge yet. High 2, Medium 2, Low 6.** Each high and M1 was then reproduced by a failing test and fixed; dispositions below.
Paths are under `src/Platform/Erp.Kernel.Infrastructure/Access/`.

| # | Finding | Disposition |
| --- | --- | --- |
| H1 (new) | **An administrator gains a payroll or HR role through their own requests, by approval order.** Ask to join a group that gives only roles they hold, ask for `payroll_manager` for that group, let the second administrator approve the role first and the membership second: the requester was checked again only when the stored request already used the exception. | Fixed in two steps (the first fix, `7f772bb2`, left N1 open): at an approval that gives the requester something, the requester's own access is judged (`CheckGivenRolesAsync`). The approver now sees the roles a member gets by joining. Test `Review_CR_210_H1_N1_...` (both orders, the approver with and without the role). |
| H2 (rule existed before; CR-210 made it reachable) | **An administrator who is also an employee opens all employees' records alone.** "Holding" ignored the data scope: `employee` (own records) was enough to make a role with the same permissions and scope "all", and take it. | Fixed: holding counts only over the records the caller's own access covers (`CoversReachAsync`, `ScopeRule.Reaches`), for giving roles, adding permissions, setting scopes and copying. Test `Review_CR_210_H2_...` (both orders). |
| M1 (existed before) | "Held" ignored the company: HR Admin of one company could ask for it for another, or for all, for themselves; a one-company administrator could ask to join a group giving a role for all companies. | Fixed by the same check for roles given. Test `Review_CR_210_M1_...`. A change of the role itself: N2. |
| M2 | Tests missing: pending join, pack role, marker on group events, one-company groups, edited shipped role, two changes at the same moment. | Added for the first four. An edited shipped role is covered by the register's wording (L2); simultaneous changes are not tested. |
| L1 | Runbook and acceptance script recommended switching the control off first. | Fixed: `tenant admin-grant` is the main route; the switch is the fallback with its warning. |
| L2 | "Only a role shipped with the product" includes one the customer has adjusted. | Register corrected. Only somebody who holds the added permissions, as widely, can widen it. |
| L3 | The approver is not told that the requester lacks the permissions. | Open: needs a new text in English and Urdu. The final event records it. |
| L4 | Spec 04 repeated the rule without the exception; the setting's help text does not mention it. | Spec fixed. Help text open with L3. |
| L5 | Every `employee` role needs a second administrator; requests are single and expire after 7 days. | Follows from the ruling; in the runbook and told to the product owner. |
| L6 (existed before) | Role permissions locked the role and then the gate, assignments the other way: possible deadlock. | Fixed: the gate first (`SetPermissionsAsync`). |
| L7 (existed before, found while fixing M1) | Somebody who may manage roles for the whole customer and holds a wide permission for one company can add it to a role people hold in another company. | Fixed with N2. The first text here understated it: it worked for oneself, with permissions that are not sensitive, without a second person, and by widening a scope. |

## Second look at the fixes (same reviewer, `7f772bb2` merged with `main` as `e868e3a9`)

**Verdict: do not merge yet. High 0, Medium 3, Low 1.** N1, N2 and N4 are fixed after it; N3 is open as R-2140. The reviewer read these fixes too (third look, below).

| # | Finding | Disposition |
| --- | --- | --- |
| N1 (medium) | The requester still gained the role when the approver happened to hold it. | Fixed, see H1. |
| N2 (medium, existed before) | An administrator holding a wide role for one company could make an empty role, take it for all companies, and then add those permissions to it: alone, for permissions that are not sensitive. | Fixed: adding permissions, setting data scopes and copying a role need access for **all companies** (`CoversRoleChangeAsync`), because a role may be given for any company. Test in `Review_CR_210_M1_...`. |
| N3 (medium, existed before, not made worse) | "As widely" compares company and records, not field masking. **(a)** An administrator who also holds a role that hides personal fields can make a role with the same permissions and no masking, and take it. **(b)** Field rules of a role are compared with the caller's access over all their roles, whatever the company and records: an administrator who is only also an `employee` can open the personal fields of a role that reads everybody. | **Open, risk R-2140.** Both apply at once, with no second person, when the role holds no sensitive permission (`hrm.persons.read` is not one); a sensitive role waits for a second person while the setting is on. Recorded in the change log each time. |
| N4 (low) | A switched-off data scope was still read by the check, not by the engine. | Fixed (`AccessDb.RoleScopesAsync`). No service switches one off today. |

The reviewer found that `7f772bb2` refuses no normal administration and fits S1.81c.

## Third look (same reviewer, `dee22e88` merged with `main` as `34a1490c`)

**Verdict: the code can merge once CI is green. No new high or medium; low 3.** N1, N2 and N4 are closed, and S1.81a fits.

- **L8:** the N3 text understated the risk (no second person; an `employee` role is enough for field rules). Corrected, with a risk number.
- **L9:** refused on purpose since N2: somebody who holds a role company by company, even for every company, cannot add its permissions to a role, widen a scope for them or copy it; nor can a Tenant Admin of one company. Holding the role for all companies solves it. Now in the runbook and the handoff.
- **L10 (existed before):** a held change of a role's permissions or scopes is checked again for the approver only, not for the requester, whose own access may have ended meanwhile. Open with R-2140.
- Tests for widening a scope and copying a role with one-company access: added after this look.

**Checked and found sound (first review):** direct self-grant; groups already giving an unheld role, later-dated ones included; the second person also with the setting off; nobody approves their own
request; only a current Tenant Admin role of the right company; no way for a created, copied, imported or pack role to become `module`; stored requests are written by the server
and old ones still read; other callers and writers of the role tables; event consumers.

**Not verified by the reviewer:** the tests (run by the builder and by CI), the web screens' answers in bulk assignment, the accepted risk of one administrator making a second account.

## After the third look: what CI found on `9111b5e3` (builder's note, not read by the reviewer)

Integration shard 8 failed with two tests of S1.06, both caused by this change:

- `Review_S106_6_..._an_approver_covers_the_company...`: the approver of the wrong company was still refused, but with `cannot_grant_unheld` instead of `company_not_covered`, because the new check answers first.
  Fixed in `CheckGivenRolesAsync`: only the reason of a refusal changes, never the refusal. Test unchanged.
- `Spec02_BR_FR_KRN_IAM_11_...`: it expected that somebody holding a permission for one company may add it to a role. That is what N2 closed and L9 confirmed as refused on purpose. The test now asserts the refusal,
  and that somebody holding it for all companies may add it; every other assertion is unchanged.
