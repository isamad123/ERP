# Fresh review of G15, recruitment (CR-245, pull request #512)

Head reviewed: `80b238b386340ac7a5098372bae341df08c443e2`, against `claude/pensive-thompson-5rhpe1`. Class B. The reviewer built nothing of it. Numbers R-3572 to R-3580.

**Verdict: DO NOT MERGE YET.** High 1, Medium 4, Low 4.

The ordinary hire of an outside candidate works as asked. The faults are in the **move of an own employee** (R-3572, R-3573, R-3574, R-3576) and in what the page says after a **lost answer** (R-3575).

"Run" means the reviewer made it happen; "read" means it was only read in the code.

| No | Grade | Where | What happens | What would settle it |
|---|---|---|---|---|
| **R-3572** | High, run | `Recruitment/OfferService.Hire.cs:273` and `:359` | **The pay of a promotion stays when the promotion is refused.** An own employee accepts an offer; HR records it as a promotion, which waits for its approval. The pay is asked for at once and does not depend on it. The payroll manager approves the pay while the promotion waits, then the promotion is refused: the event is cancelled, the salary row stays in force from the offer's day and the offer says "assigned". Nothing tells anybody. R-3531 rules only that the offer stays marked as hired ("HR ends it by hand"); it does not mention pay, and HR has no right over salaries. | Ask for the pay when the move is approved, or refuse the pay approval while the move waits and withdraw the request when it is refused; or a ruling of the product owner, with a warning to both approvers. |
| **R-3573** | Medium, run | `Recruitment/OfferService.Hire.cs:233` to `:248` | **A moved employee keeps the old position and the old manager.** The move sends only what has a value, and an empty value means "leave as it is" for a change of employment. A request without a position moved the person to the new department with the position of the old one, so that place stays taken in the staffing count. The page sends `clear: ["managerEmploymentId"]` when HR takes the manager away; the server drops it and the old manager stays (approvals then go to them). The form is not shown the old position or manager. | For a move, pass on `clear`, and empty position, grade and place that belong to the old department unless the request or HR names new ones; show on the page what stays. |
| **R-3574** | Medium, run | `Recruitment/OfferService.Hire.cs:440`, `OfferService.cs:870` to `:874` | **The offer says "assigned" although its pay was never given.** An own employee already has a raise recorded from a later day. The move goes through, the pay fails (`compensation_not_later`), and because *some* salary starts after the offer's day the offer shows "The pay was assigned"; asking again is refused with "already hired". The hire page had said "Open the offer and ask again". The refusal also comes after the move, against R-3528 ("refused before anybody is hired"). | Recognise the pay of this offer itself (its own request or assignment), and check the date before the move. |
| **R-3575** | Medium, run | `web/.../hr/employee-hire.tsx:136`, `:159`; `hr/employee-offer-pay.tsx:44`, `:51` | **A lost answer is told as a refusal.** The hire is carried out, its answer is lost, and the page says "The request was not accepted. Try again, or ask HR administration." The second press says "Someone else changed this record." The bank details typed in the same form were never sent and nobody is told. "Ask payroll for the pay again" does the same. This is against R-2810 and R-3080 (no clear answer is "not known"; use `useChange` and `useAnswerWords`). The server is right: one employment in every case. The words of the hire page are older than G15, but G15 makes this the page for hires from offers, and the second dialog is new. | Say that it is not known, read the offer again, and when it is hired open the employee and say that the bank details are missing. |
| **R-3576** | Medium, run | `Recruitment/OfferService.Hire.cs:248` to `:252` | **An own employee who applied on the careers page can be neither hired nor moved.** Only an application made from the staff page links the candidate to the employment. For anybody else who works here the hire as the same person is refused (`already_employed`) and the move too (`not_internal`). The only way left on the page is "different person", which makes a second record of the same human being. It was a dead end before G15 as well, but the slice promises the move (item 4), and "own people first" now puts the same job on both pages. | Let HR name the employee when the hire is refused as already employed, and move that employment. |
| **R-3577** | Low, run (twice), read (both) | `Recruitment/ApplicationFlow.cs:178`; `PipelineService.cs:485` | **The rejection message can go twice.** Reject, reopen (a mistake), reject: two messages; R-3534 says once. The candidate is not told of the reopening. When a move into a stage sets off the automatic rejection, "moved to stage X" and "not chosen" are queued in the same step. | Send it once per application, or rule that a new rejection may be told again; no stage message when the same step rejects. |
| **R-3578** | Low, run | `OfferHireRoleTests`, `PostingAudienceTests`, `RecruitmentFormsTests` | **Nine faults put in on purpose were noticed by none of the 82 tests run against them** (nine recruitment classes, the three new ones among them; unit, isolation and the other recruitment classes were not run against them): the message sent to an erased candidate; no message when a pipeline rule rejects; no refusal of one's own pay in the request from an offer; places of people already hired counted twice (R-3535); an old salary taken as the pay of the offer; an own employee of another company moved; the city and the identity number's last digits answered without the field rule; a closing day before the public day on a published job. The code is right today; nothing keeps it so. Four other faults were noticed at once, see below. | A test for each. The slice asks for one per repair. |
| **R-3579** | Low, read | `web/.../recruitment/recruitment-offers.tsx:116` | **Changing a draft offer can change its text unasked.** When the text it was made with has been switched off, the form takes the first other one, and saving anything stores that. | Keep the text it has, or ask for a new one. |
| **R-3580** | Low, run | `tests/WebAnswers` | **The hire page is tested only with answers typed by hand**, not with a real answer of the server (rule of G22, R-3440). The browser scenario covers the hire of an outside candidate; the move of an own employee has never been run in a browser. | A stored real answer for `GET offers/{id}/hire`, both kinds, and a browser scenario for the move. |

## Tried and right
- **Shipped roles, each another person:** HR hires by the name of the structure; the pay waits although the company switched off the second person for payroll; a payroll manager sees the amount and approves. HR cannot read or give the salary, or approve the request.
- **Who sees the amount of a waiting request:** only the payroll manager. HR, payroll officer, auditor, line manager and recruiter do not. HR and the recruiter see the amounts of the offer itself, as before; HR's reads are in the access log. The hire form answers no amount.
- **Hiring twice:** four calls at the same moment, then the same call again, then again with the new version: one employment and one pay request.
- **Careers page:** a job for own people is in no list, page or feed; it appears at midnight of its day in the company's time zone. Reading showed the same gate, form token, consent and call limits as before for every public address; no public address was added and the introduction is shown as text.
- **Rejection message:** title only, never the reason; not after a withdrawal; not while switched off; the code leaves out an erased candidate.
- **Texts:** English and Urdu complete (gate: 27,488 texts, 0 failures). Script and handlers are removed from an advert.
- **Migration (read):** additive; an old host can go on writing.

## Checks run on this head
| Check | Result |
|---|---|
| Solution build | 0 errors |
| Unit, architecture | 2,931 and 102 passed |
| Recruitment integration | 106 passed, the performance tests left out. In the first run one test failed because the reviewer's own trial had switched off the approval of moves for the shared test customer; its class passed in a clean run (5 of 5) |
| Tenant isolation: recruitment, offers, applications, internal jobs, careers | 36 and 81 passed |
| Web: lint, types, unit | clean; 2,325 passed |
| Web production build and size budgets | passed |
| Browser files `offer-hire` (2 scenarios) and `careers` (3) | passed |
| Generator drift, text gate | clean |
| Faults put in on purpose | 4 noticed (pay not held; structure not checked first; public day ignored; message switch ignored), 9 not noticed (R-3578) |

Not run: the rest of the integration and isolation suites, the year simulation, the phone tests, the upgrade rehearsal, the secret scan. `HrContractRegistrationTests.S193_GHR_06` is left out as told: it comes from the coordinator's branch. No CI was started.

## Dispositions (build session, 2026-12-29)
All nine are repaired on `claude/g15-recruitment`; the register rows R-3572 to R-3580 say how. R-3572 took the second way of the table: the approval of the pay is refused while the move waits, and the request ends when the move does. R-3576: HR names the employee before anything is typed or after the refusal. R-3578 has a test for each of the nine faults. Found on the way and repaired: the form of a move asked for the kind of employment, a field it does not show, whenever the hiring request named none.

## Re-check of the repairs (same fresh reviewer, 2026-12-29)

Head: `a6668c3b856e60baea6dc2634dac93e5d022abe0`. Only the repairs and what they touch were looked at.

**Verdict: MERGE**, after the join with `main` described at the end. No High, no Medium, one Low remark left.

| No. | State | What was seen |
|---|---|---|
| R-3572 | closed | The pay of a promotion cannot be approved while the promotion waits. Refused, sent back or withdrawn, the promotion takes the request for the pay with it; the old salary stands and the offer says that the move was refused. The approver of the pay sees what it goes with. A change that was sent back cannot be sent again as it is, so asking again from the offer never gives two promotions. |
| R-3573 | closed | Position and grade of the old job end, the place of work ends when the department changes, and a manager HR takes away is taken away. |
| R-3574 | closed | The offer knows its own pay and its own request. A later raise is said before anything is recorded, and HR can name a later day. |
| R-3575 | closed | No clear answer is told as "not known"; the offer is read before anything is sent again; bank details are never added to somebody else's hire, and the page says so. |
| R-3576 | closed | HR names the employee, only within the records HR may read. Naming yourself, or an employee of another company, is refused. |
| R-3577 | closed | One rejection message per application, and never beside the message of the new stage. |
| R-3578 | closed | All nine faults of the first review are noticed now (list below). |
| R-3579 | closed | The draft asks for another text and takes none unasked. |
| R-3580 | closed | The hire page is tested with stored real answers, and the move of an own employee is a browser scenario. |

**Low, does not hold up the merge (under R-3578):** two of my new faults in `web/apps/web/src/modules/hr/employee-hire.tsx` go unnoticed: the guard against a second press taken out (line 173), and a lost answer for the bank details told as "failed" (line 137, `emp.hire.bankUnsure`). Both lines are right today; a test for each would keep them so.

### Faults put in on purpose
- **Server, 13 of 13 noticed.** The nine of the first review: an erased candidate is written to; asking for one's own pay; hired people counted twice; any salary taken for the pay of the offer; the city, and the identity number, shown without the right; a closing day before the public day; no message after a rejection by rule; an employee of another company moved. Four new ones: the pay approved while the move waits; the request kept when the move ends; the rejection told twice; the old position kept.
- **Web, 5 of 7 noticed:** a lost answer told as a refusal; no look before sending again; bank details left out without a word; bank details added to somebody else's hire; a text taken unasked. The other two are the remark above.

### Checks run on this head
| Check | Result |
|---|---|
| Build | 0 warnings, 0 errors |
| Unit, architecture | 2,937 and 102 passed |
| Recruitment integration (whole namespace) | 119 passed |
| Employments, bulk update, restructure, compensation, increments, privacy, employee import, worker login, contract registration and others the repair touches | 142 passed |
| Tenant isolation: offers, applications, internal jobs; careers, second-person requests, employment events, compensation | 36 and 29 passed |
| Web types and lint | clean |
| Web unit | 2,334 of 2,335 in the full run; the one left (`labels.test.tsx`, not touched here) ran out of its 5 seconds while the machine was busy and passes alone (10 of 10) |
| Browser `offer-hire` and `careers` | passed |
| Generator, text gate | no drift, 0 failures |
| Web build with size budgets | **fails by 0.1 KB: group `administration` 283.1 of 283 KB**, see below |

**The size check** is as the builder said: this branch changes no file that the group counts. `main` (`32c6e2ef`) has raised that allowance to 284 KB since, so the join should settle it.

### Before the merge: `main` has moved
While this was being checked `main` went to `32c6e2ef`, and the branch now conflicts with it in six files: `ci.yml`, `CLAUDE.md`, the two release lists, `web/apps/web/src/api/recruitment-offers.ts` and `web/apps/web/src/modules/hr/employee-hire-steps.tsx`. **The joined state was not tested here**; this verdict is about `a6668c3b`.
- Five of them are two lines side by side: keep both (in `recruitment-offers.ts` `payItems` and main's `allNumbered` for `list`; in `ci.yml` `offer-hire` and `pickers`).
- `employee-hire-steps.tsx` needs care: main turned department and branch into `RecordPicker`, this branch shows most of these fields only when no offer fixes them (`!fixed`, `fixed !== 'move'`). Keep the conditions and use the pickers inside them. Taking main's side whole would ask HR again for what the offer fixes.
- After the join: the web build with its budgets, `employee-hire-offer.test.tsx`, `employees.test.tsx`, `recruitment-offers.test.tsx`, and the browser files `offer-hire` and `pickers`. With a join done like that and these green, no new review is needed.
