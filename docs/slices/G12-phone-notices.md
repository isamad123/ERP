# G12. Notices and alerts on the phone

Model: Sonnet 5.6, medium effort. Class C. Release 1. Numbers: CR-252, R-3640 to R-3649. Base: the coordinator's branch with G1 (#518).
Lines of `docs/release/release-1-gaps.md`: B46, B52, B57, B62, B78, B79, B80, B81, B136.
Requirements: FR-HRM-NTF-01, -02, -04, -06, -07, -09, -10; FR-KRN-NTF-04; FR-HRM-MUX-12; FR-HRM-WSP-05; FR-HRM-ERL-01; FR-HRM-SSP-12; FR-HRM-LON-07, EXP-06.

## Build

### First half: the choice of alerts and the page of notices (B79, B80, and the administrator's part of B81)
1. A person switches phone alerts off by kind (preference channel `push`). Mandatory notices and the in-app list are unchanged.
2. Quiet hours hold phone alerts as well as e-mails, until they end. Mandatory notices are not held. (R-3640)
3. Kinds become: approvals, my requests, documents, pay, time and attendance, work tasks, learning and performance, news, system.
   A person's earlier choice for "system" still holds for a new kind until they choose for that kind, so nobody starts to get what they had switched off. (R-3641)
   The server sends the names of the kinds in English and Urdu, so the phone needs no text of its own for them.
4. The phone has a page of notices: the list newest first, unread marked, open one (its text, mark read, open its screen), mark all read, older ones.
   Online only; nothing more is kept on the phone than the home card keeps today.
5. An administrator's notification rule may name "phone alert" on the web page of rules.

### Second half: the new notices (B81, B57, B52, B46, B78, B136, B62)
6. These go to phones too: a request waiting for approval or escalated, more information asked, a request returned, approved or rejected; task notices; an HR request answered or changed; a flagged or decided check-in.
   The alert carries one of a few general titles ("Something waits for your approval"), never the event's own words, a name, an amount, a case, a position or a reason. (R-3642)
7. An approver is reminded once when half of the time to the step's deadline has passed. A step without a deadline has no reminder. (R-3643)
8. The recruiter is told of a new application from the careers page and of an accepted or declined offer. (R-3644)
9. HR is told, at most once a week for each kind of complaint, when nobody is left to take it in. (R-3645)
10. A person is told when a day they worked has no check-in or no check-out. (R-3646)
11. Ruled 2026-12-29: same-day reminders to check in and out, to the person only, off until the company sets the minutes. Job `hrm.attendance_punch_reminders` every five minutes. (R-3649)
11. Payroll is told when a loan or an approved claim waits to be paid; the person is told when it was paid. No amounts. (R-3647)
12. The notice of a changed HR request shows the names of the kind and the status, in the reader's language. (R-3648)

## Not built (no recommendation in the lines: the owner's call)
- Timed reminders to check in or out (B78, FR-HRM-NTF-02 "attendance reminders", NTF-10): when to remind, and whom, is a company rule the specification does not give.
- A comment box on the web page of attendance exceptions (noted under B57, not part of its wish).
- Digests (NTF-12).

## Tests
Integration tests cite the FR ids; phone unit tests and a contract scenario for the notices page and the preferences; web test for the preference page and the rule channel.
