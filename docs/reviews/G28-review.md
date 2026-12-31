# Review of G28: the authenticator app as a tick box of each user, and gifts of roles approved together (pull request #547, CR-243)

Fresh review, class B, Opus, high effort. Reviewed head `e77313785aba147703444aeb20cee0adb9e2bc15`, read as the difference to `main` (`git diff origin/main...HEAD`).
Numbers R-3969 to R-3976. Measured against `docs/slices/G28-authenticator.md`, the product owner's answer R-3417, the rulings R-3450 to R-3456, the floor rule R-1251, FR-ADM-USR-21, FR-ADM-ROL-04, FR-KRN-IAM-14 and FR-XM-32.
**Run** means reproduced with throwaway tests on the real API with PostgreSQL 16. **Read** means from the code alone. No product code was changed and no throwaway test is in the repository.
Findings about protection are named here only by number (R-2640); their details are with the coordinator.

**VERDICT: DO NOT MERGE YET.** High 0, Medium 4, Low 4.

The core holds: what one person needs is worked out in one place, the sign-in asks that place every time, ticking counts at once, an app that is set up stays in use, and the approval of several gifts is really the single approval, once for each.

## Findings

| No | Severity | Where | What happens | Proposed repair |
|---|---|---|---|---|
| **R-3969** | Medium, run; also in `main` | Kernel, access | Details with the coordinator (R-2640). | |
| **R-3970** | Medium, run | Kernel, sign-in | Details with the coordinator (R-2640). | |
| **R-3971** | Medium, run | Kernel, access | Details with the coordinator (R-2640). | |
| **R-3972** | Medium, read | Kernel, joining with `main` | Details with the coordinator (R-2640). The join itself has no conflict in the code, so nothing points to it. | |
| **R-3973** | Low, run | Kernel, access | Details with the coordinator (R-2640). | |
| **R-3974** | Low, run | Kernel, sign-in | Details with the coordinator (R-2640). | |
| **R-3975** | Low, read | Kernel, access | Details with the coordinator (R-2640). | |
| **R-3976** | Low, run and read | `AuthenticatorDemand`, `UserConsoleService.BoxAsync`, tests | **Small things of display and tests.** (a) A box that is ticked again for somebody who has held a powerful role for long gives no days: the older reason counts, so the person sets the app up at the next sign-in, while the window says they get time. (b) A second step by e-mail, where the customer allows it, satisfies the box, whose name says "authenticator app"; and the user's page leaves out the day it must be set up by when the only second step is one the customer no longer allows. (c) Two of four faults put in on purpose are not noticed, see below. | (a) Let the days run from the ticking when it is ticked by hand, or say so in the window. (b) Say it in the help of the box; ask the page the same question as the sign-in. (c) One case for each. |

## Faults put in on purpose

Four faults at once, against the 11 cases of `AuthenticatorBoxTests`. Two are noticed: a request to untick that no longer compares the reasons, and an approval of several gifts that no longer compares the confirmed number. **Two are not** (R-3976 c): that nobody approves the unticking of their own box, and that the approver needs the right to reset second steps as well as the right to approve. Both rules work today; one case each keeps them.

## What was tried and holds

- **Every way in:** password, activation link, reset link, change of an expired password, second step, set-up at the sign-in and the phone all end in the one step that asks the demand of the person. A remembered browser is never accepted for somebody who holds a powerful role now, whatever they held when it was remembered. Support sessions, API clients and the vendor's console do not use the box; the console always asks an authenticator.
- **The first sign-in:** the days count from the activation, so a new account that starts ticked can sign in and set the app up. The person sets it up with their own password; nobody does it for them.
- **An unticked person with an app** is still asked for its code; only the person, or an administrator who resets the second step, removes it.
- **The box on other ways:** the generated address takes it only when an account is made and only as ticked; a "no" in an import file is the start value; a change of a person by any other way refuses it. The database refuses an unticked box without its reasons.
- **The settings** that say what the box starts with, and the number of days, loosen only with a second administrator (`SecurityFloors`), also for a role.
- **What is powerful** is measured by the shipped role Employee, never by the customer's copy: a sensitive right added to the customer's Employee, Business User or Approver makes that role powerful, its gift waits, and the box of its holders ticks.
- **Approving together:** each request goes through the single approval in a transaction of its own: own request, own gain, companies, rights held, segregation of duties under its lock. Sent twice at the same moment: every request was decided once, the other answer says "not pending" (run with six). Requests of another kind refuse the whole call before anything is decided. The page shows each gift with person, role, company, dates, who asked and why, chooses nothing beforehand and names each answer.
- **The upgrade:** the values of single people become ticked boxes with their old date, so nobody gets new days; it is said once, a second run says and changes nothing. Nobody is locked out: whoever must set up the app is led through it at the sign-in.

## Run on this head

`AuthenticatorBoxTests` 11, `SharedAdministrationTests` 13, `AdministratorRoleGrantTests` 14, `IdentityTests` 19: all passed. No run of the required checks was listed by GitHub for this head; they must be green before the merge. The page sizes (R-3568) are the coordinator's. The long suites of the builder were not repeated, and the printed lines of `migrate` were read, not run.
