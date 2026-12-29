# G14 review: self-service and engagement (pull request #527)

Date: 2026-12-29. Reviewer: a fresh session that did not build it. The part was planned as class C and is reviewed like class B, because it touches personal data and access.

**Scope.** Head `8a254c63f8cbfd4054715ca1fb95fb5cdc76507f`; G14 is the difference against `f5e2df53` (the merge base with the shared branch of #522): 82 files.
**Method.** Read against the slice, R-3690 to R-3696, R-378, R-379 and `CLAUDE.md`; eleven attack tests of my own on the real API with PostgreSQL 16 (not committed); eight faults put into a copy to see
whether the tests notice; a page test with a lost answer; the Hijri date of every day from 1950 to 2059 worked out by the server's class and by the browser's formatter.

## Verdict on `8a254c63`: do not merge yet (the re-check at the end says: merge `206e19c1`)
No High finding. Five Medium findings and five Low ones. For R-3750 and for one further point: details with the coordinator.

## Findings

### R-3750 (Medium) Details with the coordinator
It must be repaired before the merge.

### R-3751 (Medium) Somebody who must decide may be unable to open the proof
**Cause.** The owner finds the approver with `OpenApprovalsOfAsync`, which returns only tasks assigned to that person by name. A task in a role's queue, or one decided for somebody on leave, is not in it.
**How I know (run).** The holder of a role queue without `hrm.change_requests.read` opened the task (200) and got 404 for the proof. A deputy opened the manager's task and approved it, with 404 for the
proof. With the shipped route it works only because `hr_admin` also reads every change request; a company's own route or a delegation breaks it, and the card shows an error where the proof should be.
**Repair.** Ask `IWorkflowQueries.AwaitsCallerAsync` (R-3558), which counts queues and delegation. Test both cases.

### R-3752 (Medium) With the tabular calendar every Hijri date is one day behind
**Cause.** `format.ts` uses the browser calendar `islamic-civil` for the method `tabular`. The server's `HijriDates` uses .NET's `HijriCalendar`, whose epoch is one day earlier: that is `islamic-tbla`.
**How I know (run).** 40,177 of 40,177 days differ with `islamic-civil`, none with `islamic-tbla`. Example: 1 January 2026 is 13 Rajab 1447 on the holiday page and 12 Rajab on My space.
Umm al-Qura agrees on every day from 2000 to July 2029; from August 2029 about a third of the days differ by the tables of .NET and the browser (Node 22, ICU 78), which only needs a note.
**Repair.** Use `islamic-tbla` for `tabular`, and a test that compares both methods with dates written by the server. The present test covers Umm al-Qura only.

### R-3753 (Medium) A poll or survey can be published in a form the publisher never saw
**Cause.** Drafts can now change, but `POST …/open` still takes no version. `OpenPollAsync` and `OpenSurveyAsync` also do not catch the concurrency exception.
**How I know (run).** A read an anonymous draft; B changed the question and made it named; A pressed "open": 200, everybody was asked the named question. When the change or the deletion commits between the
read and the save of "open", the request ends in an unhandled `DbUpdateConcurrencyException` (a 500; nothing is published). In the other order the correction is refused properly (409), and
`anonymous: false` is refused for a survey.
**Repair.** `open` takes the `rowVersion` the page shows and answers 409 when it is old; save through `SaveDraftAsync`. Test both orders.

### R-3754 (Medium) After a lost answer the page never says what happened
**Cause.** The new refusals use the key `errors.data.concurrency`, which has no text; the key with a text is `errors.data.concurrency_conflict`. `ChangeDialog`, `PollForm` and `SurveyForm` do not use
`useChange` and `useAnswerWords` (rule of S1.97), and nothing is read again after a refusal.
**How I know (run).** The corrected change arrived but its answer was lost. The page said "The server could not be reached. … try again."; the second press said "Something went wrong. Try again.", and so
does every further one. After closing, "Correct and send again" is still offered for a change that is already with HR. On the server only one of six copies sent at once counts, with one open task: correct.
**Repair.** The key with a text, `useChange`/`useAnswerWords`, and a new reading after a refusal or an unclear answer.

### R-3755 (Low, needs a ruling) A payslip HR attaches opens on a phone that is not approved
**How I know (run).** On a phone waiting for approval the person's own pay answered 403 `not_trusted`, and a file `payslip.pdf` that HR had put on their HR request answered 200. By R-2318 a file that
states pay asks the gate; the reviewed list calls these files "papers people hand in", which is not true of what HR or an agent adds.
**Recommendation.** `HelpdeskTicketFileOwner` and `ServiceRequestFileOwner` implement `IDeviceGatedAttachmentOwner`, with `AsksAsync` true once the record holds a file that somebody other than the requester
added. People can then still hand in papers from any phone. Proofs of a change need no gate: only the employee's side adds them.

### R-3756 (Low) Each side can delete the other's papers
**How I know (run).** The employee deleted HR's answer from an HR request, HR deleted the employee's paper, and a requester deleted an agent's reply from a ticket (204 each time). Messages of a ticket can
never be deleted. The deletion is in the change log, and a file on legal hold is refused (409).
**Repair.** Only the person who added a file deletes it. The attachment contract knows no uploader today, so either extend it or record a ruling that accepts this.

### R-3757 (Low) Sending again does not ask everything a new request asks, and can deadlock with a withdrawal
**How I know (run).** After the company closed the kind "address", a new request was refused (403) and the correction of an old one accepted (202); the slice says "the same checks as a new request". Sending
again and withdrawing at the same moment ended once in a PostgreSQL deadlock (40P01) and a 500, and once in a clean result: `ResubmitChangeAsync` locks the request's row first, the engine's withdrawal locks
the workflow first.
**Repair.** Check the kind's mode again; let the engine take its lock before the row is written, or answer the deadlock as busy.

### R-3758 (Low) The "sent back" notice of a change a manager asked for leads nowhere
**How I know (run).** Manager and employee both get the link `/me/requests`. The manager's page does not list the request; the employee sees it as sent back but cannot correct it (`canResend: false`, 404).
R-3694 names the missing button, not that the notice leads to an empty page.
**Repair.** Until the button exists, `requester_link` holds only when the requester is a subject of the request; otherwise `/sent-requests/{id}`.

### R-3759 (Low) The tests notice almost none of the access rules of this part
**How I know (run).** Faults put into a copy, all at once: the role's field rule is not asked for the proof; HR of any company handles a request's files; closed tickets take files; birthdays of other
companies and of people who left are shown, without an access-log entry; the employee may correct the manager's request; erasure leaves the new files; ticket files are not sensitive.
None of it was noticed: `SelfServiceGapTests` and `HelpdeskTests` (14), `ManagerPortalTests`, `PrivacyTests` and `FileOwnerRuleTests` (51), architecture (102), all green.
**Repair.** One test per rule, above all for another company's HR, a masked role, erasure with a legal hold, and the birthday list's company, leavers and log.

## What holds
- **Files:** a colleague, HR of another company, an auditor and a payroll manager get 404 on lists, contents and uploads. HR reads a proof but can neither add nor delete one. After the decision nothing is
  added or removed and the files are named on the request, also after a rejection. A former agent loses a ticket's files at once. The versions, restore and legal-hold addresses ask the same owner.
- **Erasure:** the files on requests and changes are destroyed; a held one stays.
- **Birthdays:** no year and no age in any answer; unknown parameters change nothing; another person's `employmentId` is 404; day 30 is in and day 31 is out; leavers are out; the switch works for the
  customer and for a company; each answer with people writes one access-log row. A role whose field rules hide dates of birth still sees day and month: that is the product owner's ruling R-378.
- **Correct and send again:** only the person who asked; six copies at once give one 202 and five 409; the approver sees the new values; the requester and the employee stay excluded as approvers.
- **`requester_link`:** only the "sent back" notice of a type that sets it changes; every other type keeps its link (read; the workflow tests are in the table).
- **Phone and server of different ages:** an older server gives no `canResend`, so the button is not shown; an older app opens the profile for `/me/requests` (read).

## What I ran
All on the reviewed head, PostgreSQL 16, no failure and nothing skipped.

| Suite | Tests |
| --- | --- |
| Build (warnings are errors), unit, architecture | clean, 2960, 102 |
| Documents group, whole (the builder stopped at 44) | 48 |
| Tenant isolation, whole (the builder did not run it), in parallel parts | all 2038 discovered cases |
| Self-service; privacy; relations (engagement, helpdesk); workflow; settings | 36; 13; 31; 84; 61 |
| Pay gate and phone endpoints; file owners, hand-written fields and baseline masking | 9; 44 |
| Web: the G14, engagement and self-service page tests; phone: profile, requests and files | 39; 42 |
| Urdu gate | 0 failures |

Not run by me: the browser tests, the whole web and phone suites, lint and size budgets, the year simulation, and every other integration namespace. They are CI's.

The size allowances named in the pull request are not judged here (R-3568).

# Re-check of the repairs, 2026-12-29

Head `206e19c1deca62c3c6905e51dd43a5a6045a78bf`; the repairs are `68671e7c` and `206e19c1`. I read them line by line and ran my attack tests again.

## Verdict: merge
All ten findings are repaired, R-3758 for the person who asked. Nothing High or Medium is left in this part. Three Low remarks remain; none of them holds the merge.

| Finding | Result (run on the real API unless it says otherwise) |
| --- | --- |
| R-3750 | Repaired. Details with the coordinator. |
| R-3751 | Repaired: the holder of a role queue, the named approver and the deputy open the proof. |
| R-3752 | Repaired: `tabular` uses `islamic-tbla`, which agreed with the server on every day from 1950 to 2059. The page test compares both methods with days the server wrote. |
| R-3753 | Repaired: an old version, or none, is refused (409). In every order of opening, correcting and deleting at once, one wins and the other gets 409; no 500, and no notice for a draft that was not opened. |
| R-3754 | Repaired (page test): a lost answer is "not known", the page is read again, the second press says that the record changed, and the button is gone after closing. |
| R-3755 | Repaired: on a phone waiting for approval the file HR added is refused like the payslip; one's own papers still open. |
| R-3756 | Repaired: deleting, replacing and restoring the other side's paper is refused on requests, tickets and changes. |
| R-3757 | Repaired: a closed kind is refused. Eight rounds of sending again and withdrawing at once ended without a deadlock, always in one clear state. |
| R-3758 | Repaired for the manager, whose notice opens the request. For the employee see N1. |
| R-3759 | Repaired: eight faults put in at once, three of the first round and five against the repairs, made eight of the 14 cases fail, each fault its own case. |

## Remarks (Low)
- **N1.** The "sent back" notice has one link for everybody. For a change a manager asked for, the employee now also gets `/sent-requests/{id}`, which answers 404 to them; before, My requests listed it. Give each
  recipient their own link.
- **N2 (read).** When the phone refuses the list of files because it is not approved, `ProofSection` shows nothing at all. Say why, as it already does when adding a file is refused.
- **N3 (read).** No page test covers a lost answer when sending again or publishing a draft.

## Condition for the merge check
On this head alone `PayGateTests` (case R2680) fails on five recruitment addresses of the starting branch, not on this part. Joined with `71bdd692` of the starting branch, which merges without a conflict, the
class is green (7 of 7). Merge the two together.

## What I ran
| Suite | Tests |
| --- | --- |
| Build, unit, architecture | clean, 3066, 102 |
| Self-service; privacy; relations; workflow | 44; 13; 79; 84 |
| Documents group, whole | 48 |
| Vault and letters; candidate retention, file owners and baseline masking; phone contracts and notifications | 62; 56; 12 |
| Pay gate, phone endpoints and devices | 39, one failure as described above |
| Tenant isolation of what the repairs touch (files, engagement, helpdesk, own pages, workflow, team, privacy, vault, leave requests) | 247 |
| Web pages concerned; phone: profile, requests and files; Urdu gate | 56; 42; 0 failures |

Not run by me on this head: the rest of the isolation suite, the browser tests, the whole web and phone suites, size budgets, the year simulation, and the other parts that came with the starting branch.
