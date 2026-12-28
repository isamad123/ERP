# What is missing in Release 1: the list for the product owner

Made on 2026-12-28 on the finished version (`main` 6d8228df, after S1.100 and S1.94b). For the product owner. Joined on the same day with the reports of five chapters of the functionality document (R-3410): payroll and tax, attendance, administration, security, self-service and phone.

## How to read it

| Group | Meaning | Lines |
| --- | --- | --- |
| **A** | Must have: a role cannot do its daily work, or pay, data or access is wrong. Built in Release 1 | **24** |
| **B** | People would really have to work around it. Built in Release 1 | **123** |
| **C** | Nobody is stopped. Release 1.3, each with its reason. "You decided it" = ruled before; "Proposed" = please look at it once | **185** |
| **D** | Somebody outside the program must act. On the go-live checklist | **43** |
| | **Together** | **375** |

A and B are built in Release 1, C goes to Release 1.3 and D to the checklist (R-3260). **Nothing has to be answered line by line. Please read the C lines marked "Proposed" (150) and name those you want in Release 1 after all;** 35 C lines you decided before.

For the build: the A and B lines are put into parts to build, with where to start, in `docs/slices/release-1-gaps-parts.md`; the column "Part" names the part.

Beside these: 25 known faults of the leave chapter, which are being repaired now (under Leave), and 9 functions that work but that no automatic test checks (at the end).

**A number never changes.** New lines get the next free number; a line that moved to another group keeps its number and says "(now A)" or "(now B)".

Size: small = up to a day of one session, medium = one slice, large = several slices.

## How it was made

- Every requirement that was not marked as done in the list of the first rehearsal (152) was read again in the program: 15 of them are finished in the meantime.
- 100 requirements marked as done were checked clause by clause, chosen from those with "must" and many parts. **43 of the 100 were not completely done.** The sample was the hardest part of the list, so this is not the rate for all; but it means that more gaps of kind B and C are likely among the requirements nobody has looked at in this way.
- The open lines of the register (581) and the handoff notes since 9 December (120) were compared with the program. No address of the server is left "undecided".
- What each ready-made role may do was compared with what every page asks of the server. A1 and A14 were tried on a running system, and the main lines of group A were read a second time by somebody else than the finder. The other lines come from reading the program, not from trying it.
- Five chapter reports were written by using the running program. Their 170 differences were compared with this list; the new lines of groups A and B were looked up in the program before they were taken over. Which difference is which line stands in `release-1-gaps-chapters.md`.
- Open points of security and privacy are not in this public file; the coordinator has them (R-2640).

## Group A in short

- **A1** (Security and sign-in) Somebody who holds only the ready-made roles for employees, managers, HR, payroll or finance sees no messages in the program (no bell, no list, no choice of e-mails, also not on the phone) and cannot save any list or report as a file. The administrator must give the role "Business User" as well, and nothing says so. HR administrators cannot open "Sent for approval" either, so they cannot answer a question about their own request.
- **A2** (People) HR cannot record where an employee works, their cost centre or the expected end date on any page or import file. Without the work location the provincial social security cannot be worked out and that employee's pay stays incomplete.
- **A3** (People) In a company with more than 200 employment records, many pages know only the first 200 employee numbers. HR cannot put anybody else into a roster one by one, correct their attendance, record that they leave, draft a letter, ask for a document, start onboarding, enter leave for them or give them a task: the page says the number is unknown. Rosters and lists to choose from show numbers without names, and beyond the first 200 only the beginning of an internal number.
- **A4** (People) HR cannot enter a headcount budget (approved number of posts per unit): the unit is required, but the form does not let anybody choose one.
- **A5** (Leave) HR can open the leave account only of the first 20 employees by number; the search box sends what is typed but the server ignores it. So opening balances, corrections and taking back an entry are impossible for everybody else on the pages.
- **A6** (Payroll) Payroll cannot make a bank payment file from the pages: the page asks for the internal number of the company's bank account, and no page shows that number.
- **A7** (Payroll) Approved overtime, lateness deductions, hours of unpaid leave, unpaid absence and leave paid out reach the pay only if the salary has a line whose formula uses them. If that line is missing, payroll pays or deducts nothing and gives no warning.
- **A8** (Payroll) Pay groups paid weekly, every two weeks or twice a month can be set up, but monthly amounts are not divided: with the Pakistan values the full monthly old-age contribution is taken in every pay period, and nobody is warned.
- **A9** (Payroll) Whether a pay part counts for tax is a word somebody types by hand (for example taxable). If it is missing or misspelt, or a salary has no income tax line at all, no tax is taken and nobody is warned.
- **A10** (Loans and expenses) Nobody can create a loan or advance type on the pages: the pay component for the instalments and the loan policy are required, but the form shows both as empty fields that cannot be filled in. A new customer therefore cannot use loans.
- **A11** (Loans and expenses) Employees cannot be paid back for expense claims through the pages: each expense category needs a pay component, but the form shows that field empty and does not let anybody fill it in.
- **A12** (Compensation) HR cannot set up an insurance plan with a deduction from pay: the list of pay components stays empty for the HR role, and no other role may create plans. An employee is told to add receipts to a medical claim, but no page has a place for them, so HR decides without seeing proof.
- **A13** (Documents) No letter can state a salary: the salary certificate says the salary is on an "attached statement" that does not exist, and offer, appointment and increment letters carry no amount. Nobody can add it, because the letter designer offers no salary field.
- **A14** (Employee relations) No customer can use employee-relations cases at all: no shipped role may set up kinds of case, open a case or audit them, and an administrator may not put a right into a role that they do not hold themselves. So disciplinary cases, grievances and anonymous reports cannot be started.
- **A15** (Field tasks) If one of the people chosen has leave, a weekly day off or a holiday before the due date, the page for giving out a task breaks with an error and the task cannot be given out. There is also no warning about shift hours.
- **A16** (Payroll) The checklist before a payroll run breaks for everybody: "Readiness" on the payroll calendar shows only "Something went wrong", for every month. One of its seven answers ("not set up", for the comparison with the old system) has no text on the page, and every new customer has this answer.
- **A17** (Payroll) Nobody can make a list of bonuses: the page needs the bonus rules, which only HR may read, and HR may not open the page. The payroll officer and the payroll manager see "This could not be loaded".
- **A18** (Attendance) HR cannot open a roster as soon as its checks find a short rest or a second shift on one day: the page shows only "Something went wrong". HR can neither correct nor publish that roster.
- **A19** (Attendance) On the page a shift can be given only to everyone of the department or company. Chosen people, a grade or a group cannot be picked, and somebody who joins later cannot be put on a roster that is already published, so that person has no plan.
- **A20** (Attendance) The live attendance page and "My team" call people on a flexible shift late from the start of the shift, although only the core hours count. The result of the day is right, so the two contradict each other.
- **A21** (Attendance) When a published roster is changed for a day that is over, the result of that day stays as it was until HR works it out again by hand. Nobody is told, and payroll takes the old result.
- **A22** (Security and sign-in) An administrator can neither approve a waiting phone nor let a blocked one in again: the page says of every phone that a request waits for a second person, which is not true, and leaves the button out. Payslips stay closed on such a phone.
- **A23** (Attendance) After somebody checks in or out with the phone, their page "My attendance" on the web shows only "Something went wrong" for the rest of the day. The same happens after a corrected punch.
- **B25** (now A) (Payroll) If attendance of a closed month is corrected so that a deduction for lateness should not have been made, the leave or money taken for it is not given back and nobody is told. The deduction cannot be waived either, because the month is closed; only an entry by hand in the leave account helps.

## Security and sign-in

A: 2 · B: 3 · C: 9 · D: 1

| No. | What is missing | Who feels it | Size | Part, who, or why later | Where from |
| --- | --- | --- | --- | --- | --- |
| **A1** | Somebody who holds only the ready-made roles for employees, managers, HR, payroll or finance sees no messages in the program (no bell, no list, no choice of e-mails, also not on the phone) and cannot save any list or report as a file. The administrator must give the role "Business User" as well, and nothing says so. HR administrators cannot open "Sent for approval" either, so they cannot answer a question about their own request. | everybody | small | **G1.** Tried on a running system: every one of these roles is refused; the rights are missing in the ready-made roles. | FR-HRM-ROL-01, FR-KRN-NTF-01, R-3254 |
| **A22** | An administrator can neither approve a waiting phone nor let a blocked one in again: the page says of every phone that a request waits for a second person, which is not true, and leaves the button out. Payslips stay closed on such a phone. | administrator, employee | small | **G22.** | FR-KRN-SYN-01, FR-KRN-SYN-12, FR-HRM-MOB-25, FR-HRM-MOB-28 |
| **B1** | A hardware security key cannot be used as second sign-in step. The second step can be demanded of everybody or of all powerful roles, but on no page of one chosen role or person. | administrator, every user | medium | **G17.** An authenticator app and a code by e-mail exist; SMS also needs a paid provider. | FR-KRN-IAM-02, CR-009 |
| **B112** | The ordinary role Employee counts as a powerful one, because it holds rights over a person's own pay, loans and claims. So the strict rules for administrators hold for everybody: a password of 14 characters and an authenticator app within seven days. | every employee | medium | **G26.** Codes by e-mail can be allowed, or the rule switched off, but then for administrators too. The product owner decides (R-3417). | FR-ADM-USR-20, FR-ADM-USR-21, FR-ADM-SEC-01 |
| **B117** | "Who can do what" gives no answer for one HR record, for example one employee: the administrator may ask but may not read the record, and HR may read it but may not ask. | administrator, HR | small | **G26.** Without a record the page works. | FR-ADM-ROL-05 |
| **C1** | A company cannot tie the app to its own server certificate; the usual check of certificates works. | administrator | medium | **You decided it.** The product owner decided: built when a customer asks. | FR-HRM-MSEC-01, R-2313 |
| **C2** | Roles cannot be saved as a package for another installation on a page. | vendor, administrator | medium | **You decided it.** Decided by the product owner; the server can do it already. | R-2643 |
| **C3** | The program does not notice when one account signs in from two far-apart places within a short time. | administrator | medium | **Proposed.** Locking after wrong passwords, limits per address and the notice of a new phone are there; places need an outside address list. | FR-HRM-MOB-29, R-643 |
| **C4** | The rules for fingerprint, manipulated phones and new phones hold for the whole customer; they cannot differ by company or role. Screenshots are always blocked, and nobody can allow them or set a rule for copying. | administrator | medium | **Proposed.** Number of phones, trust, lock and session times can differ by role; a person has one session for all companies. | FR-HRM-MSEC-14, R-2314, R-861, R-635 |
| **C5** | On the page, access can be limited by company, branch, unit, team or own records, but not by a property such as grade or kind of employee; that works only through the programming interface. | administrator | small | **Proposed.** The limits people use every day are all on the page. | FR-KRN-IAM-12 |
| **C6** | Rules about who may not do two things together cannot be written for whole roles or for one company only. Administrators get no message when such a warning is recorded. | administrator | medium | **Proposed.** The same can be said with single rights, and the page shows the warnings. | FR-ADM-ROL-08, FR-KRN-IAM-15, R-847 |
| **C7** | Administrators can mark built-in fields as sensitive, but not the fields a customer added. | administrator | medium | **Proposed.** The field can still be hidden by role on the field security page. | FR-ADM-SEC-05 |
| **C8** | The list of who looked at sensitive data does not show the reason the person typed. | auditor | small | **Proposed.** Left out on purpose: the reason may say something confidential. |  |
| **C9** | An auditor cannot open the letters given to employees. | auditor | small | **Proposed.** Letters are shown only to HR and to the person, for privacy. |  |
| **D1** | The test of the app and the servers by an outside security firm has not been ordered. Our own review and the paper for the firm are ready. | vendor | medium | **Product owner orders it; outside security tester.** Checklist A3, F1. | FR-HRM-MSEC-16, NFR-05, R-2316, R-2640, R-203, R-001 |

## People

A: 3 · B: 16 · C: 13 · D: 1

| No. | What is missing | Who feels it | Size | Part, who, or why later | Where from |
| --- | --- | --- | --- | --- | --- |
| **A2** | HR cannot record where an employee works, their cost centre or the expected end date on any page or import file. Without the work location the provincial social security cannot be worked out and that employee's pay stays incomplete. | HR, payroll, manager | medium | **G3.** The server keeps all three; only the fields on the hire, change and transfer pages and in the import are missing. | FR-HRM-EMP-02 |
| **A3** | In a company with more than 200 employment records, many pages know only the first 200 employee numbers. HR cannot put anybody else into a roster one by one, correct their attendance, record that they leave, draft a letter, ask for a document, start onboarding, enter leave for them or give them a task: the page says the number is unknown. Rosters and lists to choose from show numbers without names, and beyond the first 200 only the beginning of an internal number. | HR | medium | **G2.** Every customer with more than 200 people meets it in the first week; other pages already search correctly. | FR-HRM-EMP-02, GHR-01, R-3255, R-321 |
| **A4** | HR cannot enter a headcount budget (approved number of posts per unit): the unit is required, but the form does not let anybody choose one. | HR | small | **G2.** The page exists and cannot do its one task; companies that plan by posts are not touched. | FR-HRM-POS-01, R-3256 |
| **B2** | Changing anything but the pay group for many people at once (unit, manager, grade, work location) works only on an old page where HR must type internal numbers of every record. | HR | small | **G3.** The server can do it; the new page only needs the other fields. | FR-HRM-EMP-12, R-2595 |
| **B3** | HR cannot record an employee's nationality on the web, and domicile can be kept only as a document. Saudi and US identity numbers cannot be entered. | HR | small | **G3.** Foreign staff exist in Pakistan too; the server already keeps nationality. Saudi and US numbers stay in 1.3. | FR-HRM-EMP-05, R-2503, R-261, R-371 |
| **B4** | The shipped HR role cannot choose who does the tasks of HR, IT, administration, finance or a department in a checklist template, because the list of roles stays empty for it. A template can be limited on the page only by employee type, not by location or job. | HR, new employee | small | **G1.** Today HR needs a second role (company or tenant administrator) to set up such a checklist. | FR-HRM-ONB-01 |
| **B5** | When a bank account already belongs to somebody else (for example a married couple), HR gets a refusal on the bank page and cannot say "this is a different person" or send it for review. | HR | small | **G4.** The hire page has this choice; the bank page only lacks it. | FR-HRM-EMP-18 |
| **B6** | On the web HR cannot split a salary over two accounts by percentage or amount: every account is saved as "everything", so a second one is refused. | HR, employee, payroll | small | **G4.** The server, the payment files and the tests already support the split; two fields are missing. | FR-HRM-EMP-06 |
| **B7** | The end date of a contract entered on the employee's Contracts tab does not reach the lists that watch it: the manager's "ends soon", the HR workspace, the HR dashboard and the "expired contracts" of the compliance page stay empty. Only the reminder message is sent. | HR, manager | small | **G3.** The compliance page says "none expired" when some are. | FR-HRM-EMP-09 |
| **B8** | HR does not see the "History" tab of an employee (who changed what and when); only administrators and auditors do. | HR | small | **G1.** The server already lets HR read it; the page asks for the wrong right. | FR-HRM-EMP-11 |
| **B9** | When existing staff are loaded from a file, their old employee numbers, grade, work location and bank accounts cannot come along; HR must enter them one person at a time. | HR, administrator | medium | **G5.** A company with hundreds of employees notices this in its first week. | FR-HRM-EMP-07 |
| **B10** | HR must type the code of a contribution scheme by heart when registering an employee for EOBI or social security; there is no list to choose from. | HR | small | **G2.** HR must know the code by heart or look it up on another page for every new employee. | FR-HRM-PAY-20 |
| **B11** | No web page shows an employee's photo and HR cannot add one, so ID cards are printed without it unless the person sent one from the phone app. HR must approve such a photo without seeing it. | HR, employee, manager | small | **G3.** An approval of something nobody can see has no value. | FR-HRM-EMP-14, R-270, R-349, R-2308 |
| **B12** | In a company with more than 200 departments (or 200 branches) the lists for choosing one show only the first 200, without a search and without saying so. A person cannot be hired or moved into the others from the page. | HR, payroll, recruiter | small | **G2.** Small customers do not notice it; a large one cannot work. | FR-HRM-EMP-02, R-2354 |
| **B13** | The reorganisation page holds only one step: a second replaces the first. Splitting a post or moving people must be typed as program text, and the effect is shown as program text. | HR | medium | **G16.** The page exists but nobody in HR can use it for a real reorganisation. | FR-HRM-POS-05, R-2595, R-959 |
| **B14** | A line of a headcount plan cannot be linked to a vacancy request on the page. | HR | small | **G16.** The link is kept if it exists, but nobody can enter it. | FR-HRM-WFP-01, R-1763 |
| **B15** | How the cost of a person is shared between departments can neither be seen nor changed on any page. | HR and accountant | small | **G3.** There is no way at all to share the cost of a person between departments on a page. | FR-HRM-EMP-02 |
| **B16** | HR cannot empty a detail of a person once it was filled in, for example a wrong middle name or date; a blank field leaves the old value. | HR | small | **G3.** Wrong personal data that cannot be taken away; the server can already do it. | FR-HRM-EMP-01, R-349 |
| **B17** | Kinds of employee (permanent, contract, intern and four more) and the reasons for hiring, promotion, transfer and so on are fixed in the program; a customer cannot add its own. | HR | medium | **G3.** A customer with trainees or people from a contractor has no fitting kind and must use a wrong one. | FR-HRM-EMP-02, R-223 |
| **C10** | No page to try out a change of company rules, or of a new country package, and see whom it touches. | HR | medium | **You decided it.** Decided by the product owner; the server can do it already. | FR-HRM-POL-07, R-2308 |
| **C11** | Scanning the code on an ID card shows the bare answer of the program, not a page. | anybody who checks a card | medium | **You decided it.** Decided by the product owner; the server can do it already. | R-2308 |
| **C12** | A customer cannot invent a new kind of policy. Rules for benefits and performance are set on the benefit plan and the review cycle instead of in the policy pages. | administrator | medium | **Proposed.** A kind of policy that no part of the program reads would do nothing. | FR-HRM-POL-01, R-952 |
| **C13** | A position's cost centre cannot be entered or seen on its page. | HR, payroll | small | **Proposed.** Cost centres of positions belong to the Finance module; until then costs follow the department. | FR-HRM-POS-02 |
| **C14** | Unions, government hiring, confidential government reports, a skills list, links to outside learning and account systems, and expense claims and loan requests from the phone. | HR | large | **Proposed.** Moved by the product owner. | FR-HRM-EMP-01, R-1476 |
| **C15** | A task of a new hire's checklist cannot be given to the buddy; it goes to the manager, HR or another office. | HR | small | **Proposed.** The buddy is named and the manager can pass the task on. |  |
| **C16** | When a person's main job ends and two others go on, no new main job is chosen and HR is not told. | HR | small | **Proposed.** Very rare; HR can choose it on the page. |  |
| **C17** | After a probation is confirmed, HR must write the confirmation letter by hand from the ready text; for an extended probation there is no ready text. | HR | small | **Proposed.** The ready text for the confirmation is there; HR opens it from the letters. |  |
| **C18** | The signed paper of a contract cannot be attached to the contract on the page. | HR | small | **Proposed.** It can go into the employee's document folder. |  |
| **C19** | A company rule switched on for a future date by mistake cannot be cancelled; a second change must replace it. | HR | small | **Proposed.** A second change replaces it before the day comes. | R-255, R-257 |
| **C20** | Possible double records of a person are found only by the same name and birth date or the same number, and only when the hire is sent; another spelling (Mohammad, Muhammad) is not noticed. Formats of NTN, EOBI and social security numbers are not checked. | HR | small | **Proposed.** HR checks the list at the first import. | R-112, R-114, R-231, R-232, R-234, R-347 |
| **C21** | An approved exception over the headcount is lost when the change it was for is then rejected, and somebody can be put into a post of another unit. | HR | small | **Proposed.** The exception is asked for again; the program never lets anybody over the headcount without one. | R-120, R-121, R-122 |
| **C22** | An employee change that an approver sent back cannot be corrected and sent again; HR records a new one. | HR | small | **Proposed.** HR records a new change in a minute. | R-222 |
| **D2** | Some choices must be looked at with each customer: which details employees may change, weekly-off days and holidays before leave opens, that HR links people to their sign-ins, limits on loan deductions, which number is the tax number. | HR | - | **Customer's HR.** Checklist I16. | R-119, R-137, R-141, R-245, R-181, R-220 |

## Attendance

A: 5 · B: 12 · C: 23 · D: 2

| No. | What is missing | Who feels it | Size | Part, who, or why later | Where from |
| --- | --- | --- | --- | --- | --- |
| **A18** | HR cannot open a roster as soon as its checks find a short rest or a second shift on one day: the page shows only "Something went wrong". HR can neither correct nor publish that roster. | HR | small | **G22.** | FR-HRM-ATT-07 |
| **A19** | On the page a shift can be given only to everyone of the department or company. Chosen people, a grade or a group cannot be picked, and somebody who joins later cannot be put on a roster that is already published, so that person has no plan. | HR, employee | medium | **G25.** | FR-HRM-ATT-07 |
| **A20** | The live attendance page and "My team" call people on a flexible shift late from the start of the shift, although only the core hours count. The result of the day is right, so the two contradict each other. | HR, manager | small | **G10.** | FR-HRM-ATT-18, FR-HRM-WSP-02 |
| **A21** | When a published roster is changed for a day that is over, the result of that day stays as it was until HR works it out again by hand. Nobody is told, and payroll takes the old result. | employee, payroll | small | **G25.** | FR-HRM-ATT-07, FR-HRM-ATT-10 |
| **A23** | After somebody checks in or out with the phone, their page "My attendance" on the web shows only "Something went wrong" for the rest of the day. The same happens after a corrected punch. | employee | small | **G22.** | FR-HRM-SSP-01, FR-HRM-SSP-09, FR-HRM-MOB-40 |
| **B18** | A list of punches from a file (for example from a clock machine that is not connected) cannot be loaded; there is no page and no import for it. | HR | small | **G5.** Without it, a customer whose clock machine is not supported has to type corrections one by one. | FR-HRM-ATT-01, R-1992, R-873, CR-088 |
| **B19** | The list of attendance exceptions cannot be filtered by place or team, and it has no way to decide many at once. Deciding several at once works only in the general approvals list, after an administrator has switched it on. | manager, HR | small | **G10.** The server already answers these filters; only the page lacks them. | FR-HRM-ATT-61, R-875, R-890 |
| **B20** | HR cannot create a split shift (for example 8 to 12 and 16 to 20): the shift page has no place to enter its two parts, and the program then refuses the shift. | HR | small | **G10.** Restaurants, shops and schools need it, and there is no other way in the program to enter one. | FR-HRM-ATT-06 |
| **B21** | When making a roster on the page, HR cannot say at which site a person works on a given day. | HR and managers | small | **G10.** The server already takes it; only the field on the roster page is missing. | FR-HRM-ATT-28, R-806, R-799 |
| **B22** | An approver cannot approve fewer overtime minutes than asked; the request must be rejected and asked again. | manager, employee | small | **G10.** Managers do this often; today they must reject and the employee must ask again. | FR-HRM-ATT-12, R-314 |
| **B102** | A roster that is still a draft cannot be thrown away and its days cannot be taken out. It counts as a second shift and stops every other roster for the same people. | HR | small | **G25.** HR must go on with that same draft. | FR-HRM-ATT-07 |
| **B103** | Line managers cannot plan the roster of their team or enter field duty; the menu shows them "Field duty", but only for reading. | manager, HR | small | **G25.** HR does it for all teams. The product owner decides whether managers get it (R-3418). | FR-HRM-ATT-07, FR-HRM-ATT-39 |
| **B104** | The notice of a new roster says "Open the roster to see the shifts", but employees may not open it; they can only look up one day at a time under "Optional holidays". | employee | small | **G25.** Everybody with shifts asks the manager. | FR-HRM-ATT-07 |
| **B105** | An approved request for field duty does not let the person check in at that place with the phone; HR enters the same field duty a second time. | HR, field staff | medium | **G25.** Double work for every trip. | FR-HRM-ATT-14, FR-HRM-ATT-39 |
| **B106** | A check-in at the place of an approved field duty is accepted, but the map, the journey and the employee's own page call it "Outside the site". | field staff, manager | small | **G25.** People must explain a check-in that is right. | FR-HRM-ATT-39, FR-HRM-ATT-70 |
| **B107** | The attendance reports show columns such as "companyId" and "dayId" with long internal numbers and words such as "weekly_off", and the filter for the status wants such a word typed. | HR, manager | small | **G10.** The table must be cleaned by hand before anybody can read it. | FR-HRM-ATT-19 |
| **B108** | Copying a roster to the next month keeps the number of days: January becomes 1 February to 3 March, and a month of 30 days copied into one of 31 misses the last day. The window does not say so. | HR | small | **G25.** HR must correct the dates before planning. | FR-HRM-ATT-07 |
| **C23** | No page to try out the rules for check-in by location on past days. | HR | medium | **You decided it.** Decided by the product owner; the server can do it already. | FR-HRM-ATT-42, R-2308 |
| **C24** | No page with the hints of unusual check-in positions. | HR | medium | **You decided it.** Decided by the product owner; the server can do it already. | R-2643 |
| **C25** | The employee page does not show at which sites the person may check in, nor the person's activity on field tasks. | HR, manager | medium | **You decided it.** Decided by the product owner; the server can do it already. | R-2643 |
| **C26** | An employee cannot see the own journey of stops of a day as others see it. | employee | medium | **You decided it.** Decided by the product owner; the server can do it already. | R-2643 |
| **C27** | An attendance site cannot be given its own administrators on the page. Who may manage sites follows from the role and the companies or places the role covers. | HR | small | **Proposed.** Roles limited to certain places give the same control. | FR-HRM-ATT-24, R-797 |
| **C28** | Check-in, check-out and the start and end of a break can be recorded; a company cannot add further kinds of its own. The web page has no buttons for breaks; the phone has them. | HR | medium | **Proposed.** The four kinds cover daily attendance, and field work has its own tasks with steps. | FR-HRM-ATT-45 |
| **C29** | Exceptions cannot be closed automatically by a rule, and a punch at another site of the company is only shown as "outside", not as "wrong work place". Missing, late and early punches have no severity or own reviewer. | HR, manager | medium | **Proposed.** Every exception reaches the list and a person can decide it; the rest saves time. | FR-HRM-ATT-55, R-884, R-878 |
| **C30** | There is no photo with a punch, so none can be shown; everything else about a punch is shown. | HR | medium | **Proposed.** The product owner left the attendance photo out. | FR-HRM-ATT-70, R-1992, R-873 |
| **C31** | The live attendance page does not show how many exceptions and approvals are waiting. It splits the numbers by department and place, but not by branch or company. | manager, HR | small | **Proposed.** Both numbers stand on other pages, and each company can be chosen one at a time. | FR-HRM-ATT-67, R-984 |
| **C32** | The map of punches shows a pin per site but not the drawn boundary, and it cannot be filtered by time of day, team or result. | HR, manager | small | **Proposed.** The result "inside" or "outside" and the distance stand beside each punch. | R-974 |
| **C33** | If somebody has left, a wrong last week of project hours cannot be corrected by anybody, not even HR. | HR and whoever writes invoices | small | **Proposed.** The approved hours stay as they are by design; the report or the invoice can carry a remark. |  |
| **C34** | Nobody is reminded to send their project hours, lists of projects cannot be loaded from a file, and the phone has no page for hours. | employee and managers | medium | **Proposed.** Hours are entered and approved without it. |  |
| **C35** | A request for overtime in advance that was sent back must be withdrawn and asked again, and a request somebody else made for a person does not show its state on that person's page. | employee | small | **Proposed.** The request is withdrawn and made again. |  |
| **C36** | A check-in by scanning a door code does not record which door. | HR | small | **Proposed.** It is proven that it was a door of the own company. | R-156 |
| **C37** | On a roster days are filled with a form, not by dragging, and very large rosters may be slow; an incomplete weekly-off pattern is accepted and refused only when used. | manager, HR | small | **Proposed.** Filling a roster with the form works for ordinary teams; dragging is a comfort. | R-142, R-269 |
| **C38** | Free late arrivals and the overtime limit count by calendar month, also when the pay month runs from the 26th to the 25th. | employee, payroll | small | **Proposed.** Only the counting of free late arrivals and the overtime limit differ for a pay month from the 26th to the 25th; to be asked with the first customer who has one. | R-312, R-313, R-315 |
| **C169** | Small display faults: the exceptions page offers three kinds that never exist; the details of a month show "({cutOffDate})" instead of the date; Accept and Reject are offered on a punch whose review runs elsewhere; a site says "Unit is one of 1" instead of the name; two versions of a shift look the same in the roster window. | HR | small | **Proposed.** Nothing is wrong behind them. | FR-HRM-ATT-55, FR-HRM-ATT-17, FR-HRM-ATT-57, FR-HRM-ATT-27, FR-HRM-ATT-06 |
| **C170** | Corrections of punches have no time limit: a day in July was accepted in December. | HR, payroll | small | **Proposed.** A manager decides each one, and a closed month takes no correction. | FR-HRM-ATT-56 |
| **C171** | No ready-made role lets a supervisor make a temporary work site. | supervisor | small | **Proposed.** HR makes it, or the customer gives the right to a role of its own. | FR-HRM-ATT-29 |
| **C172** | A work site cannot be set for a shift or a team, only for people, departments, grades and similar. | HR | small | **Proposed.** A rule by department or a list of people does the same. | FR-HRM-ATT-27 |
| **C173** | A manager gets the same roster notice once for each team member, without a name. | manager | small | **Proposed.** A nuisance; the roster itself is right. | FR-HRM-ATT-07 |
| **C174** | Two field duties for the same person and days are accepted. | HR | small | **Proposed.** The person may check in at both places; nothing is paid by it. | FR-HRM-ATT-39 |
| **C175** | The approval of a correction, a duty, overtime or a waiver does not show the reason the employee wrote; the manager must open the request. | manager | small | **Proposed.** One press more. | FR-HRM-ATT-57 |
| **D3** | The connection to ZKTeco fingerprint and face machines has never been tried on a real machine, only on an imitation made by the builders. | HR, employee | small | **Product owner (arrange one real ZKTeco machine of the customer's model; HR and IT try one day of punches).** Checklist I7. | FR-HRM-ATT-03, R-278, R-281 |
| **D4** | Maps show an empty grid without streets, and an address cannot be searched when a work site is set up, until somebody chooses a map service and pays for it. | HR | small | **Product owner.** Checklist A19. | FR-HRM-ATT-31, R-802, R-2305, R-884, R-803 |

## Leave

A: 1 · B: 2 · C: 4

| No. | What is missing | Who feels it | Size | Part, who, or why later | Where from |
| --- | --- | --- | --- | --- | --- |
| **A5** | HR can open the leave account only of the first 20 employees by number; the search box sends what is typed but the server ignores it. So opening balances, corrections and taking back an entry are impossible for everybody else on the pages. | HR | small | **G2.** Without opening balances no larger company can start with leave; no other page links to the account. | FR-HRM-LVE-10, R-3255, R-321 |
| **B23** | The switch that says whether a kind of leave is taken from pay can be changed after the leave was used; nothing stops or warns, and pay not yet worked out for earlier days follows the new switch. | HR, payroll | small | **G6.** Counting and unit are already protected in the same place; this one can change pay by mistake. | FR-HRM-LVE-01, R-307, R-319 |
| **B24** | Opening leave balances of a new customer cannot be loaded from a file; HR enters them one by one. | HR | small | **G5.** Hundreds or thousands of entries at every start. | FR-HRM-LVE-10, R-148 |
| **C39** | When HR adds a period without leave or a limit per team, requests already saved or approved for those days are not checked or listed. | HR and managers | small | **Proposed.** HR sees the approved leave in the calendar and can speak with the people. |  |
| **C40** | When the leave year was closed before a leaver's final settlement, HR has to enter the paid-out leave by hand. | HR, payroll | small | **Proposed.** The money is right; only the leave record needs an entry. | R-306, R-319, R-483 |
| **C41** | The value of unused leave is worked out for at most 5,000 people at a time. | HR, finance | small | **Proposed.** Choose a unit; the monthly set-aside covers everybody. | R-522, R-503 |
| **C42** | An employee chooses optional holidays on HR's page by typing the own employee number; there is no page of one's own and the phone app does not offer it. | employee | small | **Proposed.** It can be done today, and HR can do it for somebody. | R-268 |

**Being repaired now** (branch `claude/leave-repairs`). Found by writing the test cases of the leave chapter; L1 and L8 were tried again for this list, the others are taken over from the cases, where they have the numbers D1 to D26. They are not counted in the groups above. A = stops daily work.

| No. | What is wrong | Who feels it | Requirement |
| --- | --- | --- | --- |
| **L1** (A) | HR cannot start the preview of the leave year-end: the button needs a right the HR role does not have. | HR | FR-HRM-LVE-11 |
| **L2** (A) | Approved leave cannot be changed to days that overlap the old ones, for example made one day longer. | employee | FR-HRM-LVE-06 |
| **L3** | When approved leave is changed, the balance shown beforehand still counts the old days. | employee | FR-HRM-LVE-06 |
| **L4** | A request that was sent back does not show this on the person's list, and the button to end it does not work. | employee | FR-HRM-LVE-06 |
| **L5** | My leave, the leave account and the report can show different balances for the same person when leave lies in the future. | employee, HR | FR-HRM-LVE-10 |
| **L6** | The Pakistan package brings no kinds of leave to start with. | administrator | FR-HRM-LVE-12 |
| **L7** | Leave in hours is shown as part of a day to approvers and in reports. | employee, manager | FR-HRM-LVE-04; FR-HRM-LVE-10 |
| **L8** (A) | HR cannot save a leave report as a file (the same cause as the missing rights of the ready-made roles). | HR | FR-HRM-RPT-05 |
| **L9** | When a file of a forbidden kind is refused, the page also says that the request was sent. | employee | FR-HRM-LVE-16 |
| **L10** | Carried-over days with a last day lose that day when a person moves to another company. | HR | FR-XM-30 |
| **L11** | Somebody refused because of a blocked period is not told the reason. | employee | FR-HRM-LVE-09 |
| **L12** | The page of leave rules shows internal program words. | HR | FR-HRM-LVE-03 |
| **L13** | The approval page does not show the reason the employee gave. | manager | FR-HRM-LVE-05 |
| **L14** | The refusal for short notice does not say how many days of notice are needed. | employee | FR-HRM-LVE-04 |
| **L15** | The help text names other kinds of file than the setting allows. | employee | FR-HRM-LVE-16 |
| **L16** | The notice to the manager does not say whose request it is. | manager | FR-HRM-LVE-05 |
| **L17** | On the phone the reason for cancelling leave is called optional but is required. | employee | FR-HRM-MOB-51; FR-HRM-LVE-06 |
| **L18** | When HR applies for somebody, the list shows employee numbers without names. | HR | FR-HRM-LVE-05 |
| **L19** | Kinds of leave a person cannot take (for example maternity leave for a man) are still offered. | employee | FR-HRM-LVE-03 |
| **L20** | The page of optional holidays does not mark dates that are not certain yet. | employee | FR-HRM-ATT-15 |
| **L21** | Month columns of the leave report are headed with a day instead of the month. | HR | FR-HRM-LVE-10 |
| **L22** | The home page of a manager has no tile for who is away today. | manager | FR-HRM-LVE-15 |
| **L23** | A leave request cannot be saved as a draft on the page. | employee | FR-HRM-LVE-04 |
| **L25** | The last day to choose an optional holiday follows world time, not the company's day. | employee | FR-HRM-ATT-15 |
| **L26** | A blocked period whose last day lies before its first day is not refused clearly. | HR | FR-HRM-LVE-09 |

The chapter counts 26; number 24 has no test case, so its text was not at hand and it is missing here.

## Payroll

A: 7 · B: 29 · C: 17 · D: 14

| No. | What is missing | Who feels it | Size | Part, who, or why later | Where from |
| --- | --- | --- | --- | --- | --- |
| **A6** | Payroll cannot make a bank payment file from the pages: the page asks for the internal number of the company's bank account, and no page shows that number. | payroll | small | **G2.** Salaries by bank transfer are the normal way of paying; a list to choose from is a small change. The bank must still supply its layout. | FR-HRM-PAY-23, R-177, R-178 |
| **A7** | Approved overtime, lateness deductions, hours of unpaid leave, unpaid absence and leave paid out reach the pay only if the salary has a line whose formula uses them. If that line is missing, payroll pays or deducts nothing and gives no warning. | employee, payroll | small | **G6.** Pay would be wrong without a word; a warning before the run is approved is small work. | FR-HRM-PAY-07, R-3257 |
| **A8** | Pay groups paid weekly, every two weeks or twice a month can be set up, but monthly amounts are not divided: with the Pakistan values the full monthly old-age contribution is taken in every pay period, and nobody is warned. | employee, payroll | medium | **G6.** Pay would be wrong without a word. Until the professional says how a month is divided, the program should refuse or warn. | FR-HRM-PAY-01, R-3257 |
| **A9** | Whether a pay part counts for tax is a word somebody types by hand (for example taxable). If it is missing or misspelt, or a salary has no income tax line at all, no tax is taken and nobody is warned. | employee, payroll | small | **G6.** Too little tax without a warning. Offering the words of the tax rule in a list and a warning in the payroll check close it. | FR-HRM-PAY-02, R-3257, R-415 |
| **B25** (now A) | If attendance of a closed month is corrected so that a deduction for lateness should not have been made, the leave or money taken for it is not given back and nobody is told. The deduction cannot be waived either, because the month is closed; only an entry by hand in the leave account helps. | employee, payroll | medium | **G7.** Somebody could lose money without anybody noticing; at least a warning is needed. | FR-HRM-ATT-13, FR-HRM-PAY-16, R-248, R-443 |
| **A16** | The checklist before a payroll run breaks for everybody: "Readiness" on the payroll calendar shows only "Something went wrong", for every month. One of its seven answers ("not set up", for the comparison with the old system) has no text on the page, and every new customer has this answer. | payroll | small | **G6.** | FR-HRM-PAY-38 |
| **A17** | Nobody can make a list of bonuses: the page needs the bonus rules, which only HR may read, and HR may not open the page. The payroll officer and the payroll manager see "This could not be loaded". | payroll, employee | small | **G1.** | FR-HRM-PAY-08, FR-HRM-PAY-15 |
| **B26** | Open field tasks of a leaver do not hold up the final settlement. They are marked for handing over only on the day after the person has left. | manager, payroll | small | **G6.** Loans, advances, assets, claims, checklist tasks, approvals and legal deadlines do hold it up; one more source is a small addition. | FR-XM-29, R-1005 |
| **B27** | Payroll is not told about people who are employed but in no pay group. The report that should compare the number of staff with payroll lists only people already in the run, so somebody forgotten does not appear. | payroll, employee | small | **G6.** HR sees a warning on the hire form and on the employee page, but the person who pays does not. | FR-HRM-PAY-07, R-2541 |
| **B28** | The checklist before a payroll run never says "ready": its line "expense claims are approved" is never checked, so it always shows as not available. | payroll | small | **G6.** The requirement names this check; a list that is never complete is soon ignored. | FR-HRM-PAY-38 |
| **B29** | When payroll closes the attendance of a month, it is not told how many overtime, correction and leave requests of that month still wait for a manager. Afterwards the manager can no longer approve them, and HR must enter each as a correction. | employee, manager, payroll | small | **G6.** People lose pay for a month because an approver was late, and payroll learns it from a complaint. | FR-HRM-ATT-17 |
| **B30** | If a salary starts later than the first working day, the days before it are not paid and payroll says nothing. | employee, payroll | small | **G6.** Usually a typing mistake in the start date; a warning in the check of the run is enough. | FR-HRM-PAY-05 |
| **B31** | The final settlement does not mention a leaver's provident fund balance. HR must remember to look it up and pay it out. | leaver, payroll | small | **G6.** Money that belongs to the leaver can be forgotten and nobody is told; a line on the settlement is enough. | FR-HRM-PAY-26, R-467 |
| **B32** | To try out a new tax rule, payroll must type the internal number of its version, which is hard to find. | payroll | small | **G2.** The preview for contributions offers a list; the tax preview should too. | FR-HRM-PAY-36 |
| **B33** | With the Employee role as it ships, a person does not see their salary history on the phone; the page says it is not available. Everything else asked for is there. | employee | small | **G1.** The page is ready; the shipped role only lacks the right to read one's own salary history. | FR-HRM-MOB-80, R-1211 |
| **B34** | If every payment of a bonus or correction run is taken back before it is paid, the run can never be finished and its pay month stays open. | payroll | small | **G7.** Rare, but there is no way out on any page. | FR-HRM-PAY-10, R-2170 |
| **B35** | The payroll roles cannot see the list of grades, so a payroll manager cannot make a salary structure that applies by grade; it needs somebody who also has an HR role. | payroll | small | **G1.** A payroll manager needs a second person with an HR role for every salary structure by grade; one reading right cures it. | FR-HRM-PAY-04 |
| **B36** | A file of one-time payments that is imported twice is paid twice; the program warns beforehand in words but does not notice it. | payroll | small | **G5.** Paying twice is costly and a check for the same file is small. | FR-HRM-PAY-07 |
| **B37** | A salary structure can say that it is for certain grades or kinds of employee, but payroll can give it to anybody; the rule is neither checked nor warned about. | payroll | small | **G6.** The page shows a rule that does nothing. | FR-HRM-PAY-04, R-283 |
| **B38** | Pay months made for a wrong year or in a wrong rhythm cannot be taken away by the customer; only the vendor can. | payroll | small | **G7.** An easy mistake on the first day, without a way back. | FR-HRM-PAY-01, R-151 |
| **B39** | A wrong tax or rate table that has already started cannot be corrected for the past, only replaced from a later day. | payroll, administrator | medium | **G7.** A wrong value found after installing would stay in force for the months already begun. | FR-HRM-PAY-17, R-409, R-421, R-475 |
| **B40** | Two tax reliefs (approved donations and pension savings) cannot be worked out as the law describes them, so an employee with such a claim pays too much tax during the year. Gratuity is not refused by itself after a dismissal for misconduct. | employee, payroll | medium | **G7.** People who claim these reliefs would pay too much tax through payroll. | FR-HRM-PAY-19, FR-HRM-PAY-26, R-473, R-424 |
| **B88** | If a raise is given for past months and the raised pay part counts for a contribution, such as a provident fund, the person cannot be calculated in the next run. Payroll must take the difference out with a second person and enter the amount by hand. | employee, payroll | medium | **G7.** The program stops and says why, nothing is paid wrongly. A company can decide for its own fund; for EOBI and social security the professional decides (checklist B4). | FR-HRM-PAY-06, FR-HRM-PAY-16 |
| **B89** | The payroll officer opens the pages for salaries and one-time payments, but every amount is refused; only payroll managers can enter amounts, and a second one approves. A company needs at least two payroll managers. | payroll | small | **G1.** Shipped so on purpose (R-2418). The product owner decides (R-3415). | FR-HRM-PAY-06, FR-HRM-PAY-07 |
| **B90** | A mistake in somebody's first salary cannot be corrected from the first day: a new salary must start later than the newest one. | payroll, employee | medium | **G7.** The difference is paid with a one-time payment. | FR-HRM-PAY-06 |
| **B91** | The example layout of the bank file refuses everybody who has only an IBAN and no account number, which is the usual case in Pakistan. | payroll | small | **G23.** A layout of one's own works, but it must be written first. | FR-HRM-PAY-23 |
| **B92** | As long as one refused bank payment is not paid again, the cash and cheque lists of the same run cannot be checked and paid: "the total does not match". | payroll, employees paid in cash | small | **G23.** Payroll must first pay the refused one again. | FR-HRM-PAY-25 |
| **B93** | A refused payment can be sent again to the same wrong account. The list marks corrected accounts but stops nothing, and the new payment list cannot be cancelled. | payroll, employee | small | **G23.** Payroll must look at the mark itself; the bank refuses it a second time. | FR-HRM-PAY-25 |
| **B94** | A bank payment can be marked as paid only by reading a file from the bank. Without such a file the run never becomes "Paid" and the month cannot be closed. | payroll | small | **G23.** Somebody must make such a file by hand. | FR-HRM-PAY-25 |
| **B95** | The report that compares payroll with the old system counts differences somebody accepted as "within tolerance": it said 100% with a difference of 9,900.60. The approval can be asked for while differences are unexplained. | payroll, management | small | **G23.** Management would decide on the change to the new payroll by a figure that says too much. The list of differences itself is right. | FR-HRM-PAY-35 |
| **B96** | A tax table with a gap between two bands, or a rate of 5 (500%) instead of 0.05, is accepted and approved without a warning. People then simply pay too little or too much tax. | payroll, employee | small | **G24.** Only a careful look at the preview shows it. | FR-HRM-PAY-17, FR-HRM-PAY-21 |
| **B97** | A new tax or rate table that starts inside a month already calculated is accepted when it is entered; the second person then gets an error without any text at every try and can only reject it. | payroll | small | **G24.** Payroll must find the reason by guessing. | FR-HRM-PAY-21 |
| **B99** | The final settlement of a leaver can be worked out only after the closing day of the month. Somebody who leaves on the 15th waits until the end of the month. | leaver, payroll | medium | **G24.** There is no earlier way. | FR-HRM-PAY-26 |
| **B100** | The sign-in of a leaver ends on the last working day, and the settlement is always ready later. So the leaver cannot see or accept it and cannot open the last payslip. | leaver, HR | medium | **G24.** The setting that keeps sign-ins open does it for every leaver without an end. The product owner decides how (R-3419). | FR-HRM-PAY-27, FR-HRM-ONB-17 |
| **B101** | A finance approver may decide a final settlement, but the link in the request leads to "You cannot open this page". | finance | small | **G24.** The amounts can be asked for by telephone only. | FR-HRM-PAY-26 |
| **B120** | If the basic salary already gets smaller with unpaid leave and the salary also has a deduction for unpaid leave, the days are taken twice and nobody is warned. | employee, payroll | small | **G6.** Payroll must see it on the slip. A mistake in the set-up that the program can recognise. | FR-HRM-PAY-05, FR-HRM-PAY-07 |
| **C43** | No page to take back one single accounting entry. | accountant | medium | **You decided it.** Decided by the product owner; the server can do it already. | FR-KRN-INT-09, R-2308 |
| **C44** | A payslip is e-mailed as a notice with a link to sign in, not as a password-protected file attached to the e-mail. People without a sign-in get no e-mail. | employee | medium | **Proposed.** The protected file can be downloaded on the web, and an e-mail without pay data is safer. | FR-HRM-PAY-28, R-381, R-127, R-386 |
| **C45** | Pay records are kept, protected and logged, but old ones are not moved to an archive, and the country package gives no legal period for keeping them. | administrator, vendor | large | **Proposed.** Nothing is lost or deleted without it; it only saves space for large customers. | FR-HRM-PAY-39, R-1340 |
| **C46** | The history on the payroll run page shows each step and its time, but not who did it. | payroll, auditor | small | **Proposed.** The person is recorded and is in the change log; only the page leaves it out. | R-342 |
| **C47** | On the what-if page payroll can try a general raise, a new rule and people joining or leaving, but not a proposed salary for one person or a changed pay component. | payroll | small | **Proposed.** The server can do both; the page has no form for them. | FR-HRM-PAY-36 |
| **C48** | If a month is reopened after somebody moved to another company and turns out lower than what was paid early, the difference can only be collected by hand. | payroll | small | **Proposed.** Rare, and payroll is warned before the month is closed. | R-2353, R-2762, R-2179 |
| **C49** | When some people cannot be paid early, payroll sees how many were left out but not who. | payroll | small | **Proposed.** People named one by one are shown with the reason. |  |
| **C50** | Leave balances cannot be printed on the payslip. | employee, payroll | small | **Proposed.** The balance stands on the leave page of web and phone. | R-383 |
| **C51** | A pay run that took back a loan installment cannot be opened again after it was closed; a mistake is corrected only through a later or extra run. | payroll | medium | **Proposed.** Almost every company has loans, so in practice most closed runs cannot be reopened; the way round works. | R-335, R-447 |
| **C52** | A final settlement is refused when the leaver is already in the month's ordinary pay run; HR must take the person out first. | payroll | small | **Proposed.** The page says what to do. | R-482 |
| **C53** | Whoever approves taking absent days off the salary does not see which days or how much in the approval window. | payroll | small | **Proposed.** The detailed calculation shows it. | R-487 |
| **C54** | Before a pay run is worked out again, payroll sees how many people it covers, not what will change. | payroll | small | **Proposed.** The comparison with the month before shows the result afterwards; "what if" gives a preview. | R-326 |
| **C55** | A change of the accounts for payroll entries has no start date, and the accounting file comes only as plain text files, not Excel; returns come as text or PDF only. | accountant | small | **Proposed.** Plain text files open in Excel; exported files never change. | R-189, R-190, R-565 |
| **C56** | The old system's pay file is read only with one line per person and component; a file with one column per component must be rearranged first. | payroll | small | **Proposed.** It is done once per customer. | R-660 |
| **C176** | The payroll calendar shows a paid month as "Not opened" until the month before it is closed, and the payslip prints the paid days as "31.000000". | payroll, employee | small | **Proposed.** Only the look; the pay is right. | FR-HRM-PAY-01, FR-HRM-PAY-28 |
| **C177** | "My payslips" on the web shows only the net pay; the lines and the year so far are in the PDF. | employee | small | **Proposed.** The PDF and the phone show everything. | FR-HRM-PAY-28 |
| **C178** | When payroll has decided every line of a tax declaration, it still says "Sent for verification" until somebody also closes the request under Approvals. | payroll, employee | small | **Proposed.** One step more. | FR-HRM-PAY-19 |
| **D5** | Somebody hired, or put into a pay group, after a month was locked is not paid for that month automatically. Payroll names the person and the month in every run, and payroll pays it by hand; a person who left before the next run is named only when the salary is entered. | employee, payroll | medium | **Payroll and tax professional, then build team.** Checklist B4. | FR-HRM-PAY-06, R-2421, R-2547, R-441 |
| **D6** | The warning about a missing tax number stays off until somebody says which identity number counts as the tax number. | payroll | small | **Payroll and tax professional.** Checklist B9. | FR-HRM-PAY-11, R-245 |
| **D7** | Income tax is worked out with Pakistan values that no professional has checked, and there are no worked examples to compare with. | employee, payroll | small | **Payroll and tax professional.** Checklist B1, B2. | FR-HRM-PAY-17, R-460, R-002, R-235, R-236, R-237 |
| **D8** | How bonuses, arrears and other one-off payments are taxed rests on unchecked values. With the values shipped today a taxable bonus paid in a run of its own, outside the monthly payroll, cannot be calculated: payroll stops the person and says why. | payroll, employee | small | **Payroll and tax professional.** Checklist B4. | FR-HRM-PAY-18, R-460, R-445, R-446, R-247, R-441 |
| **D9** | The rates for old-age benefits, social security and the company funds are unchecked drafts, and some values are empty, for example social security in Islamabad. | payroll | small | **Payroll and tax professional.** Checklist B1. | FR-HRM-PAY-20, R-460, R-474, R-239 |
| **D10** | A final settlement cannot be completed until the rules for gratuity, notice and leave pay are entered and checked. | payroll, leaver | small | **Payroll and tax professional.** Checklist I14. | FR-HRM-PAY-26, R-185, R-239, R-463 |
| **D11** | Somebody paid in another currency whose pay counts for tax or contributions cannot be calculated; payroll stops that person and says why. | payroll | medium | **Payroll and tax professional.** Checklist B5. | FR-HRM-PAY-37, R-2057, R-2066 |
| **D12** | The pay conventions the program had to choose are not confirmed: the 30-day rule for joiners and leavers, absence that stays paid unless a rule says otherwise, and how arrears and recoveries are taken. | employee, payroll | small | **Payroll and tax professional.** Checklist B3. | R-175, R-442, R-449, R-185, R-244, R-248 |
| **D13** | Three rules for taking back a salary paid early must be confirmed: that a rest is taken in parts, that loans come first, and that without a limit the whole pay may be used up. | employee and payroll | small | **Product owner; payroll and tax professional.** Checklist A5. | R-2096, R-2097, R-2098, R-2051, R-2130 |
| **D14** | For somebody who moves to another company of the group it is open what the two companies and the two provident funds owe each other for the earlier years, who gets profit for the days before the move, and what becomes of gratuity when the service does not go along. | employee, payroll and accountant | medium | **Payroll and tax professional; accountant.** Checklist C4, B12. | R-2565, R-2552, R-2655, R-2465 |
| **D15** | An accountant must confirm that a month's pay goes whole to the department of the last day, also for somebody who moved in the middle of the month, and that back pay goes to the new department. | accountant | small | **Customer's accountant.** Checklist C5. |  |
| **D16** | Before the first journal file, every customer must say which accounts each kind of pay entry goes to, also claims, held and early salaries, travel advances, company cards and loans that move. Until then no file is made. | accountant | small | **Customer's accountant.** Checklist C1. | R-741, R-336, R-338, R-2147 |
| **D17** | If a trial customer already settled leavers or moved people between companies, old amounts must be corrected by hand. | accountant, HR | - | **Product owner to confirm there is none; accountant, HR.** Checklist A12. | R-2148, R-2381, R-2462, R-2464 |
| **D18** | No bank's payment file or reply file is in the program, only a neutral example, and reading a real bank's reply was never tried. | payroll | - | **Customer's bank; build team loads it.** Checklist I4. | FR-HRM-PAY-25, R-177, R-178, R-180 |

## Loans and expenses

A: 2 · C: 4 · D: 2

| No. | What is missing | Who feels it | Size | Part, who, or why later | Where from |
| --- | --- | --- | --- | --- | --- |
| **A10** | Nobody can create a loan or advance type on the pages: the pay component for the instalments and the loan policy are required, but the form shows both as empty fields that cannot be filled in. A new customer therefore cannot use loans. | HR, payroll, employee | small | **G2.** The form shows the needed field but nobody can fill it in; one repair of the shared form cures three pages. | FR-HRM-LON-01, R-3256 |
| **A11** | Employees cannot be paid back for expense claims through the pages: each expense category needs a pay component, but the form shows that field empty and does not let anybody fill it in. | employee, HR, payroll | small | **G2.** The form shows the needed field but nobody can fill it in; one repair of the shared form cures three pages. | FR-HRM-EXP-05, R-3256 |
| **C57** | Receipts are not read by the program to fill in amounts, and a claim cannot be made on the phone. Claims with receipts are made on the web. | employee | large | **Proposed.** The product owner already ruled out claims from the phone; reading receipts belongs to it. | FR-HRM-EXP-02, R-1222, R-183 |
| **C58** | A loan request that was sent back cannot be corrected and sent again; the employee withdraws it and asks anew. | employee | small | **Proposed.** The employee withdraws the request and asks again. | R-182 |
| **C59** | A loan settled early takes nothing in the current month and everything in the next. | employee, payroll | small | **Proposed.** It works as designed; payroll and the employee see the plan beforehand. | R-2127, R-1531 |
| **C60** | A wrong match of a company card payment that already finished a claim cannot be undone; a trip has one currency only. | finance, employee | small | **Proposed.** A wrong match is rare, and the claim can be made again. | R-2062 |
| **D19** | The figures needed for tax on low-interest loans can be read in a report, but no tax is worked out. | payroll | medium | **Payroll and tax professional.** Checklist B6. | FR-HRM-LON-06, R-2054, R-1650, R-182, R-2053 |
| **D20** | A loan that moves with a person to another company loses its guarantor, and the pauses already used count again from zero. | payroll | small | **Product owner.** Checklist A18. |  |

## Compensation

A: 1 · B: 2 · C: 6

| No. | What is missing | Who feels it | Size | Part, who, or why later | Where from |
| --- | --- | --- | --- | --- | --- |
| **A12** | HR cannot set up an insurance plan with a deduction from pay: the list of pay components stays empty for the HR role, and no other role may create plans. An employee is told to add receipts to a medical claim, but no page has a place for them, so HR decides without seeing proof. | HR, employee, payroll | small | **G8.** Premiums cannot be taken from salaries by the shipped roles; both repairs are small. | FR-HRM-CMP-05, R-188, R-2944 |
| **B41** | HR cannot say on the page who takes part in a round of raises: every round is for everyone with that pay part. Suggested percentages by rating and the link to a performance review cannot be entered either. | HR, manager | medium | **G8.** The server does all of it; the page sends an empty rule. Without it HR must pass over people one by one. Budget, recommendation, review, approval and applying in bulk with arrears work. | FR-HRM-CMP-02, R-459 |
| **B42** | A medical claim is only recorded: the program does not check a yearly limit, does not pay an approved claim with the salary or put it in the accounting file, and does not tell the employee the decision. | employee, payroll, HR | medium | **G8.** The money part must be done by hand beside the program, with nobody watching the yearly limit. | FR-HRM-CMP-05, R-188 |
| **C61** | The single entries behind the money set aside for gratuity and leave have no page. | accountant | medium | **You decided it.** Decided by the product owner; the server can do it already. | R-2643 |
| **C62** | A loan against the provident fund is not possible. HR can only pay out a withdrawal. | employee, payroll | medium | **Proposed.** Few companies start with it; an ordinary loan can be used meanwhile. | FR-HRM-CMP-04, R-467 |
| **C63** | Fixed allowances have no upper limit and no proof requirement: nothing checks a housing or fuel allowance against a maximum or asks for a paper. Giving them by grade is only a note; any structure can be given to anybody. | payroll, HR | medium | **Proposed.** Costs paid back against receipts go through expense claims, which do have limits by grade, receipts and tax treatment; two people approve every salary. | FR-HRM-CMP-03, R-283, CR-100 |
| **C64** | If somebody's pay changes to another currency in the same company, nothing more can be paid into their provident fund; the account cannot change its currency. | payroll | medium | **Proposed.** Rare, and payroll is told what to do. |  |
| **C65** | Insurance premiums are always taken in full: none in part for part of a month, none from the last month of a leaver, and the employer's share is not in the accounting file. | payroll | small | **Proposed.** Payroll can enter another amount or end date. | R-187 |
| **C66** | A raise round works on one pay component, suggests only by review rating, sets no lowest or highest raise, and a promotion within it changes the salary but not the grade. | HR, payroll | medium | **Proposed.** The budget is the hard limit; the grade is changed on the employee page. | R-453, R-454, R-455, R-456, R-457, R-458 |

## Compliance

B: 2 · C: 1 · D: 4

| No. | What is missing | Who feels it | Size | Part, who, or why later | Where from |
| --- | --- | --- | --- | --- | --- |
| **B43** | The risk page says "Nothing found" for pay below the minimum wage and for missing tax numbers also when these checks are switched off, and they are off when the product is delivered. It also says so before a payroll run was checked. | HR, payroll | small | **G6.** A false "all right" on a legal check is worse than no answer; the page should say that the check is not set up. | FR-HRM-CPL-03, R-245 |
| **B98** | HR can make the payroll officer responsible for a legal deadline; the officer gets the reminders but may not attach the proof or close the task. | payroll | small | **G1.** HR or a payroll manager must do it. | FR-HRM-CPL-01 |
| **C67** | The compliance calendar always starts the week on Monday, whatever the company chose. | payroll | small | **Proposed.** Only the look of the calendar; the deadlines are right. | R-387 |
| **D21** | The Pakistan package brings no leave entitlements, working-time limits, overtime rates or official forms; every customer types these rules in. | HR, payroll | medium | **Payroll and tax professional (rules and official layouts); then build team.** Checklist B8. | FR-HRM-POL-04, R-002, R-261, R-471, R-472, R-145 |
| **D22** | The compliance calendar is empty when a customer starts: no legal deadline is delivered, and the country package cannot carry one. HR types each deadline in. | HR, payroll | small | **Payroll and tax professional.** Checklist B10. | FR-HRM-CPL-01, R-471, R-191, R-493 |
| **D23** | No official layout for tax returns, contribution statements, statutory forms or tax certificates is delivered, so they are made outside the program. | payroll | medium | **Payroll and tax professional.** Checklist B7. | FR-HRM-CPL-02, FR-HRM-CPL-04, FR-HRM-CPL-05, R-560, R-565, R-191 |
| **D24** | A tax certificate is held back when the last month of the year does not add up with a later correction. The program names the person but offers no way to give the certificate. | payroll and employee | small | **Payroll and tax professional.** Checklist B11. |  |

## Documents

A: 1 · B: 3 · C: 4 · D: 1

| No. | What is missing | Who feels it | Size | Part, who, or why later | Where from |
| --- | --- | --- | --- | --- | --- |
| **A13** | No letter can state a salary: the salary certificate says the salary is on an "attached statement" that does not exist, and offer, appointment and increment letters carry no amount. Nobody can add it, because the letter designer offers no salary field. | HR, employee, payroll | small | **G9.** Employees need the salary certificate for banks and visas; the rules for who may see it are already built and tested. | FR-HRM-DOC-04, R-129 |
| **B44** | HR cannot write a sentence of their own into a letter: a warning or show-cause letter does not say what it is about. | HR, employee | small | **G9.** With the salary field in letters this makes the letters usable; both are small. | FR-HRM-DOC-04 |
| **B45** | The rules for how long files are kept do not reach the papers in an employee's document folder; those are kept for ever unless somebody removes them. | HR | small | **G9.** The new page of keeping rules looks as if it covers these papers. | FR-HRM-DOC-01, R-2952, R-333 |
| **B115** | The warning about a file with a virus leads to a page that says "This screen is not available yet". Nobody sees which file, person or record it was. | administrator | medium | **G26.** The file is blocked in any case; only the person who sent it could help. | FR-KRN-DOC-02 |
| **C68** | No page for printers, waiting print jobs, printing labels in batches or printing again, and no small program that drives a real printer. | administrator | medium | **You decided it.** Decided by the product owner; the server can do it already. | FR-KRN-DOC-09, FR-KRN-DOC-10, FR-KRN-DOC-11, R-2308, R-1719 |
| **C69** | No page to send a document to the people it is about, or to have it signed (no signing service is connected). | HR | medium | **You decided it.** Decided by the product owner; the server can do it already. | FR-KRN-DOC-07, R-2308, R-1719 |
| **C70** | No page to make a document from a template by hand, or to list the documents made. | HR | medium | **You decided it.** Decided by the product owner; the server can do it already. | R-2643 |
| **C71** | Letters and other documents cannot be made as Word files, only as PDF or web page. | HR | medium | **Proposed.** A finished PDF is what employees get; a Word file would only help HR change a text by hand. | FR-KRN-DOC-05 |
| **D25** | About half of the 27,315 Urdu texts are not yet read by a native speaker (about 13,600 reviews are recorded), all pages of the last weeks among them. | everybody who reads Urdu | - | **Urdu reviewer.** Checklist E1. | NFR-13, R-062, R-085, R-088, R-090, R-097 |

## Employee relations

A: 1 · B: 2 · C: 2

| No. | What is missing | Who feels it | Size | Part, who, or why later | Where from |
| --- | --- | --- | --- | --- | --- |
| **A14** | No customer can use employee-relations cases at all: no shipped role may set up kinds of case, open a case or audit them, and an administrator may not put a right into a role that they do not hold themselves. So disciplinary cases, grievances and anonymous reports cannot be started. | HR, employee, administrator | small | **G1.** Tried on a running system: even a person with every ready-made role is refused when putting these rights into a role. The product owner decided: two new ready-made roles, one to handle cases and one to audit them. | FR-HRM-ERL-02, R-3258, R-1192, CR-210, R-2290 |
| **B46** | If everybody named to take in a kind of complaint has left, employees are told to contact HR and cannot file it. Nobody in HR is warned beforehand. | employee and HR | small | **G12.** A complaint channel that closes silently is a serious nuisance. | FR-HRM-ERL-01 |
| **B47** | A poll or survey that is still a draft cannot be corrected or deleted; HR has to make a new one and the wrong draft stays in the list. | HR | small | **G14.** Every typing mistake leaves rubbish behind. | FR-HRM-ERL-06, R-1722 |
| **C72** | Announcements and polls can be aimed at a company, department, place, grade or kind of employee, but not at a role (for example all managers). | HR | small | **Proposed.** The sentence asks for it; the grade or department can stand in. | FR-HRM-ERL-07 |
| **C73** | An exit survey goes only to the people who are in the group on the day it is opened; later leavers need a new one. | HR | small | **Proposed.** The exit interview form reaches every leaver through the checklist. |  |

## Recruitment

B: 6

| No. | What is missing | Who feels it | Size | Part, who, or why later | Where from |
| --- | --- | --- | --- | --- | --- |
| **B48** | A recruiter cannot choose a template for a job advert, a company cannot write its own template, and the advert page does not show the company's own extra fields. Job boards can only pick up a file with the open jobs; no board is connected directly. | recruiter, HR | small | **G15.** Templates and extra fields work on the server and only need the page; direct links to job boards can wait for 1.3. | FR-HRM-REC-02, R-703, R-1184, R-1189 |
| **B49** | A company cannot put its own wording into an offer letter: every offer carries the short standard text, always in English, and the recruiter must type the code of each pay item by hand. The candidate accepts on a secure page; there is no PDF letter and no certified signature. | recruiter, HR, candidate | medium | **G15.** No employer sends an offer without its own terms (probation, notice, papers to bring). | FR-HRM-REC-10, R-1172, R-1174, R-1184, R-2308 |
| **B50** | A company cannot write an introduction or arrange its careers page; it gets a fixed page with its logo and the list of jobs. The filters for place and kind of job stay empty, because the hiring request does not ask for them. | candidate, HR | small | **G15.** Candidates in several cities cannot see where a job is. | FR-HRM-REC-03 |
| **B51** | On the page a hiring request can name only the department, title and number of people, not the position, the grade, the place or the date needed. A company that plans by positions (or by grade) therefore gets "no budget" for every request and must have each approved as an exception. | HR, recruiter, manager | small | **G15.** The check against the staffing plan is the point of the hiring request, and the server already does it. | FR-HRM-REC-01 |
| **B52** | The recruiter gets no message when somebody applies through the careers page or when a candidate accepts or refuses an offer; they must look at the lists. | recruiter, HR | small | **G12.** An accepted offer can wait unnoticed for days. | FR-HRM-NTF-02, R-1184 |
| **B53** | When applying for an internal job on the phone, a person agrees to a privacy notice they cannot read there. Nobody can recommend somebody from outside for an open job. | employee | small | **G13.** An agreement to a text nobody shows is weak; the web already shows it and the server sends it. | FR-HRM-MOB-110, R-1326 |

## Performance and learning

B: 2 · C: 7

| No. | What is missing | Who feels it | Size | Part, who, or why later | Where from |
| --- | --- | --- | --- | --- | --- |
| **B54** | When naming a successor, HR must type the internal code of the readiness rating; the list to choose from is readable only by the tenant administrator, and no rating is there until the administrator makes some. | HR | small | **G1.** HR cannot know the codes, so the page is hardly usable without the administrator. | FR-HRM-WFP-02, R-1761, R-1483 |
| **B55** | In a company that has not bought the employee relations part, an ordinary employee cannot pick a colleague to give feedback to. | employee | small | **G2.** Feedback is sold with performance but depends on the staff directory of another part. | FR-HRM-PRF-07, R-1760 |
| **C74** | A course made by mistake cannot be deleted. | HR | medium | **You decided it.** Decided by the product owner; the server can do it already. | R-2643 |
| **C75** | The program does not suggest courses to a person from the gaps in the last review or from missing skills. The old list said this was finished. | HR, manager, employee | large | **Proposed.** The product owner left it out (R-1610). | FR-HRM-LND-07, R-1476 |
| **C76** | On the phone a person cannot open the file of a certificate, and there are no learning files, only a link to the course. | employee | small | **Proposed.** The certificate can be opened on the web; the course link opens on the phone. | FR-HRM-MOB-120, R-1492 |
| **C77** | On the phone nobody can give or read feedback or see their improvement plan; both have pages on the web. | employee, manager | medium | **Proposed.** Goals, reviews and results are on the phone; the rest is on the web. | FR-HRM-MOB-130, R-1495 |
| **C78** | Forms belong to the performance part of the licence. A customer without it cannot open a new-hire survey, a probation review form or an exit interview form. | HR and employee | small | **Proposed.** It touches only a customer who does not buy the performance part; how it is sold is your decision, the change itself is small. |  |
| **C79** | The three training reports (hours and cost, compliance, expiring certificates) cannot be saved as a file. | HR | small | **Proposed.** They can be read on the page. | R-401 |
| **C80** | A leaver's training debt can only be taken in one sum, and the signed agreement is not kept with it. | HR, payroll | small | **Proposed.** The rest can be written off with approval; the paper goes to the document page. | R-513, R-514, R-516 |

## Self-service and workspaces

B: 10 · C: 11

| No. | What is missing | Who feels it | Size | Part, who, or why later | Where from |
| --- | --- | --- | --- | --- | --- |
| **B56** | The manager's page shows no birthdays, although the product owner ruled that they be shown (day and month, own team and unit, can be switched off). | manager, employee | small | **G14.** The product owner already said yes; it is small. | FR-HRM-SSP-02, R-378, R-397 |
| **B57** | An approver is told once of a new request and hears of it again only when it is passed on as overdue; there is no reminder in between. | manager | small | **G12.** A forgotten approval holds up leave and expenses until it is passed on to somebody else. | FR-HRM-WSP-05, FR-HRM-ATT-58, R-1991, CR-083 |
| **B58** | An employee cannot attach a proof to a change of address, family or marital status. The HR list therefore always says "proof missing" for these, and HR has nothing to check before approving. | HR, employee | small | **G14.** The page shows a label that can never be anything else, and HR approves on trust. | FR-HRM-WSP-20, R-900 |
| **B59** | An employee cannot ask for a change of their own bank account, neither on the phone nor on the web; HR or payroll must type it. | employee, HR, payroll | medium | **G4.** It is asked for by name with a second-person check, and the check itself already exists for HR's own entry. | FR-HRM-MOB-62, R-372, R-1112, R-395 |
| **B60** | A file or photo cannot be added to an HR request or a helpdesk ticket, neither on the phone nor on the web. | employee, HR | medium | **G14.** The sentence asks for it as a must; people otherwise send papers by e-mail. | FR-HRM-MOB-101, R-1665 |
| **B61** | A manager who decides a leave request or a finished field task on the phone sees neither who else is away nor the photos and the place of the task. For that they need the web. | manager | small | **G13.** The leave page with the team's absences is already in the app; no button leads to it. | FR-HRM-LVE-17, FR-HRM-SSP-02, R-1577, R-1582 |
| **B62** | The notice that an HR request has changed shows internal words such as 'address_proof' and 'in_progress' instead of the names people know, in English and in Urdu. The same words stand in titles and lists of requests. | employee | small | **G12.** A small text repair in a notice every requester gets. | FR-HRM-SSP-12 |
| **C83** (now B) | A person cannot switch on Hijri dates beside the ordinary dates on their own pages (they show only for holidays). Arabic is not offered. | employee | small | **G14.** The product owner decided on 2026-12-01 that a person may switch it on (R-379). | FR-HRM-SSP-08, R-379, CR-084 |
| **B118** | A change of personal data that was sent back cannot be corrected and sent again, though the notice says so; the employee withdraws it and types it again. The notice leads to the list of approvals on the web and to the field tasks on the phone. | employee | small | **G14.** | FR-HRM-SSP-12, FR-HRM-MOB-62 |
| **B119** | "Phone support" in the HR workspace never appears for the ready-made HR role, because the role may not read phones. | HR | small | **G1.** HR must ask the administrator for every question about a phone. | FR-HRM-WSP-22 |
| **C81** | Searching one's own things, and the positions of one's own field task, exist only on the phone. | employee | medium | **You decided it.** Decided by the product owner; the server can do it already. | R-2646 |
| **C82** | An employee cannot open the organisation chart; the staff directory shows no manager either. | employee | small | **Proposed.** The directory with unit and title helps for now. | FR-HRM-SSP-01, R-1665 |
| **C84** | On the phone a company can switch off only the role workspaces and the directory; the other self-service functions can be switched off for the web only. | administrator | small | **Proposed.** Phone functions already follow the licence and the person's role. | FR-HRM-SSP-10, R-396 |
| **C85** | On the page "My team" a manager does not see who works remotely today; approved work from home shows only as "on duty". The separate attendance dashboard does list the people who checked in remotely with the phone. | manager | small | **Proposed.** Another page of the same manager already answers it for phone check-ins. | FR-HRM-WSP-01, R-894, R-984 |
| **C86** | The team page of a manager does not show the team's field tasks or which are overdue. The manager finds them on the separate Tasks page. | manager | small | **Proposed.** The figures are one click away on another page. | FR-HRM-WSP-09, FR-HRM-WSP-19, R-903, R-1137 |
| **C87** | People who approve but are neither manager nor HR (payroll and finance approvers) cannot approve on the phone, and there is no payroll work page there. | payroll, finance, HR | medium | **Proposed.** They work at a desk, and the app tells them to use the website. | R-2234, R-1570, R-1582 |
| **C88** | HR's list of waiting leave requests shows all of them, not only those HR itself must decide. | HR | small | **Proposed.** The list of approvals shows exactly one's own. |  |
| **C184** | Weak checks of one's own requests: a telephone number "abc" is accepted, "Other request" can be sent without any text, and two opposite requests for the marital status can wait at the same time. | HR, employee | small | **Proposed.** HR sees each request before it counts. | FR-HRM-SSP-12 |
| **C185** | Unclear words: HR's list of requests names only the employee number, a payslip is called "period 5" instead of its month, "Requests made for the team" also lists the team's own, and the dashboard calls five people "Fewer than 5". | HR, manager, employee | small | **Proposed.** The right record opens in each case. | FR-HRM-SSP-12 |
| **C186** | Home page set-up in one language only: "Save" does nothing and says nothing. Days in the wrong order in the team calendar and the dashboard bring only "The request could not be completed". | administrator, manager | small | **Proposed.** It works when both languages, or the right days, are entered. | FR-HRM-SSP-06 |
| **C188** | The menu of an employee has about 65 entries, some of them for office work, for example "Expense payments". | employee | medium | **Proposed.** The entries lead to pages the person may open; the home page holds the daily ones. |  |

## Reports

B: 4 · C: 4

| No. | What is missing | Who feels it | Size | Part, who, or why later | Where from |
| --- | --- | --- | --- | --- | --- |
| **B63** | There is no overtime report. HR cannot list who worked, claimed or was granted overtime, nor whose overtime nobody has claimed; it can only be looked up person by person. | HR, manager, payroll | small | **G10.** Overtime is paid only when somebody claims it, so HR must be able to see what is still unclaimed. | FR-HRM-ATT-19, R-310, R-314 |
| **B64** | On the six HR reports "Save this report as my view" says that it saved, but no page lists or opens the saved view, so it is lost for the person. All other reports have no such button. | HR, manager | small | **G16.** A button that says "saved" and leads nowhere is worse than no button. | FR-HRM-RPT-03, R-623, R-1581 |
| **B65** | A manager who opens the HR reports "Joiners and leavers" and "Document expiry" finds the first always empty and is refused the second, because the shipped manager role may not read what stands behind them. | manager | small | **G1.** An empty report looks like "nobody joined", which is wrong. | FR-HRM-RPT-02, R-432 |
| **B66** | Choosing a department in the attendance dashboard and in the attendance, leave and HR reports shows only people directly in it, not those in its sections. | HR, manager | medium | **G10.** A department head or HR reads wrong totals for every department that has sections. | FR-HRM-ATT-18, FR-HRM-RPT-02, R-164, R-308, R-430, R-437 |
| **C89** | The report on the use of the phone app gives one figure for all companies together, not per company. | administrator | small | **Proposed.** It matters only to customers with several companies. | FR-HRM-RPT-07, R-1582 |
| **C90** | Senior managers do not see who will be available next week, who works remotely today, or a comparison with a target. | director | medium | **Proposed.** Targets need a page to enter them first; the rest of the dashboard works. | FR-HRM-RPT-08, R-1574 |
| **C91** | All the figures are there, but a company cannot choose which of them the dashboard shows or in which order. | director, administrator | small | **Proposed.** Everybody sees the full set, which does no harm. | FR-HRM-WSP-27, R-1391 |
| **C92** | Names of departments, places and grades in saved report files are always English. | HR | small | **Proposed.** The page shows the person's language. | R-429 |

## Field tasks

A: 1 · B: 5 · C: 4

| No. | What is missing | Who feels it | Size | Part, who, or why later | Where from |
| --- | --- | --- | --- | --- | --- |
| **A15** | If one of the people chosen has leave, a weekly day off or a holiday before the due date, the page for giving out a task breaks with an error and the task cannot be given out. There is also no warning about shift hours. | manager, HR | small | **G11.** The page breaks on an ordinary case; the repair is a few lines. | FR-HRM-TFA-10 |
| **B67** | The page for a new task has no start date, no project and no business activity. The task page on the web does not show in which place or department the work is. | manager, employee | small | **G11.** A start date and the place are basic facts of field work; the server already keeps both. | FR-HRM-TFA-03 |
| **B68** | Fields a company adds to tasks are neither shown nor asked for on the task pages. If such a field is made compulsory, nobody can create a task on the web any more. | manager, HR | small | **G11.** An administrator can define the field today and gets no sign that it does not appear. | FR-HRM-TFA-65 |
| **B69** | No task report shows how completion develops from month to month. The report on how long reviews take shows an internal number instead of the reviewer's name. | manager, HR | small | **G11.** The nameless reviewer makes one of the seven reports useless; the monthly view could wait. | FR-HRM-TFA-55 |
| **B70** | Tasks that repeat by themselves (every day, week or month) cannot be set up. Line managers, who give out most tasks, cannot pick a template; only HR can. | manager, HR | medium | **G11.** The template choice is a small change of one page; repeating tasks need a new function, and a file import of many tasks is there. | FR-HRM-TFA-08 |
| **B71** | The task page has a tick "Wait for the tasks it depends on", but nowhere can one choose those tasks, nor see them. | manager | small | **G11.** The tick promises something the page cannot do; either add the choice or take the tick away. | FR-HRM-TFA-06 |
| **C93** | There is no AI assistant, so no task data can reach one. Nothing has to be built now; the rule applies when an assistant is added. | nobody | - | **You decided it.** It is a rule about something that does not exist yet. | FR-HRM-TFA-60, R-2503, R-2305 |
| **C94** | The people who get a task are told at once; the reviewer is told only when the work is handed in. | manager | small | **Proposed.** The reviewer is told at the moment there is something to review. | FR-HRM-TFA-13, R-1050, R-1004 |
| **C95** | Which moments of the work take a position is set per kind of task only; the page for one task has no choice of its own, and the four moments are fixed. | manager, HR | small | **Proposed.** HR can make a second kind of task with other moments; the server already takes a rule per task. | FR-HRM-TFA-37, R-996 |
| **C96** | The map of field tasks shows a plain grid even when the company has set a map service for the attendance map. | managers | small | **Proposed.** A small addition; the table beside it names the places. |  |

## Phone app

B: 5 · C: 15 · D: 5

| No. | What is missing | Who feels it | Size | Part, who, or why later | Where from |
| --- | --- | --- | --- | --- | --- |
| **B72** | The page that shows what waits to be sent names each item with an internal code in English letters instead of 'Check-in' or 'Leave request', also in Urdu. | employee | small | **G13.** A small text repair on a page every field worker sees when something was refused. | FR-HRM-MUX-08 |
| **B73** | The payslip card on the phone's home screen does not work: it normally says it could not be updated, because the server wants the password first. A new payslip is therefore not shown there. | employee | small | **G13.** Every employee with payroll sees an error on the first page of the app. The alert 'your payslip is ready' and the payslip page work. | FR-HRM-MOB-30 |
| **B74** | A person with jobs in two companies cannot check in with the phone app: it never asks for which company, and the server refuses. The web page does ask. | employee with two jobs | small | **G13.** Only customers who allow two jobs meet it, but those people cannot use the phone for attendance or work-time trails. | FR-HRM-MOB-40, R-2279 |
| **B75** | If a firewall or a wrongly set server in between answers a phone with a plain refusal, all actions waiting on that phone are given up, and a check-in loses its place. | employee | small | **G13.** Unsent work is lost through no fault of the person. | FR-HRM-OFF-09 |
| **B76** | No page shows the picture code that sets up the phone app; an administrator must make it with another tool. | administrator | small | **G13.** Every customer who rolls out the app needs it, or types the address on each phone. | FR-HRM-MOB-20 |
| **C97** | On the phone a manager sees who is present today, but not the map of punches; senior managers see only numbers per site. | manager | medium | **Proposed.** The map is on the web, which also opens on a phone's browser. | FR-HRM-ATT-75, R-1582, R-1576 |
| **C98** | The app cannot show a company's name, colour or logo: every company sees the standard look. The web shows them. | employee, vendor | small | **Proposed.** Looks only; nobody's work depends on it. | FR-HRM-MOB-10, R-912, R-921 |
| **C99** | The home screen has no card for company announcements and none for the state of one's HR requests. The payslip card does not work (see the separate line). | employee | small | **Proposed.** Announcements and requests have their own pages in the app; the broken payslip card is a line of its own in B. | FR-HRM-MOB-30, R-2203, R-2747 |
| **C100** | A person cannot put the cards of their own home screen in another order. An administrator now can, per role. | employee | small | **Proposed.** A convenience; the administrator's order per role works. | FR-HRM-MOB-32, R-2232 |
| **C101** | The phone's staff directory shows people with title, unit and work contacts, but not who reports to whom, no organisation chart and nothing about departments or offices. | employee | medium | **Proposed.** One's own manager is on the profile page; the chart is mostly used on a large screen. | FR-HRM-MOB-141, R-1665 |
| **C102** | How much the phone keeps can be set per company only for attendance months and a few others, not for tasks and not per role. | administrator | small | **Proposed.** The phone keeps very little; no list is copied in full, so there is little to limit. | FR-HRM-OFF-15, R-726 |
| **C103** | Approving something takes four taps from home, not two: the approvals button opens today's team, then the approvals tab, then the request. Check-in, leave and tasks need one or two taps. | manager | small | **Proposed.** Everything can be approved; it only takes two taps more. | FR-HRM-MUX-03, R-2234 |
| **C104** | What was done without a connection is sent only while the app is open: at opening, by button, or every five minutes. When the connection returns and the app is closed, a check-in waits until the person opens the app again. | employee, HR | medium | **Proposed.** Nothing is lost and the true time is kept; the app is locked when closed, so sending behind it needs a design first. | FR-HRM-OFF-03 |
| **C105** | The part that sends a phone only what changed is built and tested, but nothing in the product uses it. The phone reads its lists again and keeps a copy, so users notice nothing. | nobody today | medium | **Proposed.** People notice nothing: the phone reaches the same result another way. | FR-KRN-SYN-02, R-1022, R-1230 |
| **C106** | The number of failed attempts after which the phone tells the person that sending keeps failing is always three; a company cannot change it. | administrator | small | **Proposed.** Three attempts is a sensible number for everybody. | FR-HRM-OFF-09 |
| **C107** | The slip of a salary paid early appears on the phone as 'Extra payment', without the word that it is provisional. | employee | small | **Proposed.** The amount and date are right, and the web says it. |  |
| **C108** | The phone has no pages for business trips, for one's field assignments or for the figures of one's final settlement. | employee | medium | **Proposed.** All three are on the web. |  |
| **C109** | Lock and session times of phones cannot be set per company, only per role. | administrator | small | **Proposed.** A role per company does it. | R-2314, R-726 |
| **C187** | On a phone that is not approved the menu does not mark Payslips; the refusal comes after opening. | employee | small | **Proposed.** No figure is shown. | FR-HRM-MOB-81 |
| **C189** | The app has no help link that the company can set. | employee | small | **Proposed.** The company can put it into an announcement. | FR-HRM-MUX-12 |
| **D26** | The screens were never tried with real employees; the script for it is ready. | employee | small | **Product owner.** Checklist A7. | FR-HRM-MUX-13, R-921 |
| **D27** | Somebody must confirm at the end that every function of the app has its server part on the released version. | vendor | small | **Product owner.** Checklist A17. | FR-HRM-ROA-01 |
| **D28** | Somebody must confirm that no serious fault and no open privacy finding is left when the release ships. | vendor | small | **Product owner, after the outside security test.** Checklist A14. | FR-HRM-ROA-04, R-2640 |
| **D29** | The app cannot be given to users yet: the store account, the listing, the signing key and the Google push accounts do not exist. | employee | medium | **Product owner.** Checklist H1, H3, H4. | FR-HRM-MOB-06, R-622, R-772, R-728, R-786, R-1099 |
| **D30** | The phone app was never tried on a real phone: camera, location, signature, a cheap phone's speed and battery, and the change from one person to another. | employee | - | **Tester with a phone; product owner (test with real employees).** Checklist H6 to H8. | FR-HRM-MOB-05, R-814, R-819, R-920, R-921, R-1448 |

## Company assets

C: 3

| No. | What is missing | Who feels it | Size | Part, who, or why later | Where from |
| --- | --- | --- | --- | --- | --- |
| **C110** | No page to book rooms, cars and other shared things. | employee, HR | medium | **You decided it.** Decided by the product owner; the server can do it already. | FR-HRM-AST-03, R-2308, R-2712 |
| **C111** | No page for things that are used up, such as safety shoes. | HR | medium | **You decided it.** Decided by the product owner; the server can do it already. | FR-HRM-AST-04, R-2308, R-2712, R-2643 |
| **C112** | No page to load the asset list from a file, save it as a file, or find assets whose holder is wrong. | HR | medium | **You decided it.** Decided by the product owner; the server can do it already. | FR-HRM-AST-05, R-2308, R-2712, R-1563, R-1564 |

## Workflow and approvals

B: 3 · C: 6

| No. | What is missing | Who feels it | Size | Part, who, or why later | Where from |
| --- | --- | --- | --- | --- | --- |
| **B77** | There is no single report per period of all decisions where a rule was overridden (a payroll warning accepted, a locked payroll reopened, a payslip reversed). An administrator must look up one kind of event at a time and know its internal name. | auditor, administrator, payroll | small | **G7.** The events are all recorded; only the list by period is missing. Escalation, no automatic approval, delegation and no self-approval are done. | FR-XM-32, R-246 |
| **B109** | The page of approval routes says "Leave empty for no time limit" and "Nobody: it stays waiting". In truth an empty field means the standard limit of 2 working days, and the request then goes to the approver's own manager. | administrator, approver | small | **G26.** An administrator who trusts the page sets up something else than wanted. | FR-KRN-WFL-01, FR-XM-32 |
| **B110** | No page lets an approver or an administrator pass one waiting request to somebody else. | approver, administrator | small | **G26.** A stand-in must be named for everything, or the person switched off. | FR-KRN-WFL-07 |
| **C113** | No page to try out an approval route with an example before it is switched on. | administrator | medium | **You decided it.** Decided by the product owner; the server can do it already. | FR-KRN-WFL-12, R-2308 |
| **C114** | An approval route can send a message or an event by itself, but it cannot fill in a field, make a document or start a background job. | administrator | medium | **Proposed.** The important follow-ups, such as leave booked after approval, are built in. | FR-KRN-WFL-11, R-1716 |
| **C115** | When somebody moves between two companies only the first company is asked to approve. | HR | small | **Proposed.** The first company approves, and a step for the second can be added to the route. | R-226 |
| **C116** | The approvals list cannot be filtered by the department of the person who asks. | manager, HR | small | **Proposed.** Kind, company, person and age can be filtered. | R-892, R-903 |
| **C117** | Where a pay run needs two approvers, the first one is still offered the second step and refused only when pressing the button. | payroll approver | small | **Proposed.** Never approved wrongly. | R-246 |
| **C181** | The notice "A request is waiting for your approval" says neither who asks nor for what, and the customer cannot add it to the text. | approver | small | **Proposed.** The link opens the request. | FR-KRN-WFL-08 |

## Notifications

B: 4 · C: 5

| No. | What is missing | Who feels it | Size | Part, who, or why later | Where from |
| --- | --- | --- | --- | --- | --- |
| **B78** | Nobody is reminded to check in or out, a missing check-out raises no message, and nobody is told when a check-in is accepted or refused later. | employee, manager | medium | **G12.** Forgotten check-outs are the most common correction, and people learn of them only at the end of the month. | FR-HRM-NTF-02, FR-HRM-NTF-10 |
| **B79** | A person can switch off only e-mails; phone alerts cannot be switched off by kind and also arrive in the quiet hours. Nearly all HR messages are one single group, so switching off training mails also switches off mails about payslips. | employee, manager | small | **G12.** People who cannot choose switch everything off, or are woken at night by the phone. | FR-HRM-NTF-04, FR-KRN-NTF-04, FR-HRM-MUX-12, R-717, R-912 |
| **B80** | On the phone a person sees only the titles of the five newest notices: they cannot open one, read its text, mark it as read or see older ones. | employee, manager | small | **G12.** Together with the few alerts sent to phones, a person who only uses the phone misses decisions about them. | FR-HRM-NTF-09 |
| **B81** | Phones get an alert only for a new payslip and for announcements. Nobody's phone tells them of a leave decision, a new task, a request to approve or a helpdesk answer, and an administrator has no page to switch such alerts on. | employee, manager | medium | **G12.** The way to phones is built; the events only have to be marked and given a title in both languages. | FR-HRM-NTF-01, FR-HRM-NTF-02, R-717, R-1216, R-1814 |
| **C118** | People cannot get one summary message instead of many single ones. | manager, HR | medium | **You decided it.** Already moved by the product owner. | FR-HRM-NTF-12, R-2503 |
| **C119** | An administrator cannot choose, event by event, how the shipped messages reach people: they always come in the program and by e-mail. | employee, administrator | medium | **Proposed.** SMS needs a paid provider that the product owner must choose first; e-mail and the application work. | FR-HRM-NTF-01, CR-009, R-858, R-2305 |
| **C120** | Messages and sign-in codes by SMS, and messages by WhatsApp, do not exist. | employees without e-mail | medium | **Proposed.** Not on the approved list, and each needs a paid provider. | FR-KRN-NTF-01, FR-HRM-MOB-22, R-858 |
| **C121** | If one phone reaches Google's own limit, alerts to all others go out slowly until that limit ends. | employee | small | **Proposed.** No alert is lost and it is rare. |  |
| **C122** | A condition of a notification rule is kept but cannot be changed on the page. | administrator | small | **Proposed.** The condition itself works; the shipped rules cover the usual cases. | R-254 |

## Privacy

B: 1 · C: 3 · D: 4

| No. | What is missing | Who feels it | Size | Part, who, or why later | Where from |
| --- | --- | --- | --- | --- | --- |
| **B82** | The data protection document says positions are taken "only at the moment of a punch, never between punches". That is wrong for a company that uses field tasks or work-time trails. | HR, lawyer | small | **G9.** A wrong statement in a legal document; two sentences in English and Urdu. | FR-HRM-PRV-09 |
| **C123** | The register covers location data only, does not name the events at which data is taken, and HR cannot add a line of their own. | HR | small | **Proposed.** The events can be written into the purpose text; the section of the specification is about location data. | FR-HRM-PRV-08, R-977 |
| **C124** | The register of why locations are collected is one list for the whole customer; a customer with companies in two countries cannot keep one per country. | HR | small | **Proposed.** Notice, retention, switch and purpose question are already per company, and Release 1 serves Pakistan only. | FR-HRM-MSEC-18, R-977 |
| **C125** | A request about personal data that was sent back cannot be corrected and sent again; it must be withdrawn and asked anew. The person is not told when their copy is ready. | HR and employee | small | **Proposed.** HR can tell the person by hand. | FR-HRM-PRV-10 |
| **D31** | The country pack brings no periods for how long data is kept, so nothing is deleted until the customer enters its own periods on legal advice. | HR, administrator | small | **Lawyer, then the customer's administrator.** Checklist D1. | FR-HRM-PRV-04, GHR-05, R-203, R-535 |
| **D32** | A lawyer must say whether the date on which an employee agreed is enough for fingerprint and face machines, and how long it is kept. | HR, employee | small | **Lawyer.** Checklist D8. | R-280 |
| **D33** | A lawyer must review the notice about positions and the recording of the route between check-in and check-out; the route recording stays off until HR enters who reviewed it. | HR, field staff | small | **Lawyer, then HR.** Checklist D5, D6. | R-1910, R-1914, R-977 |
| **D34** | A lawyer has to say on what ground the change record, which can never be altered, may keep names and sign-in e-mails after a person's data was erased. | employee, product owner | - | **Lawyer.** Checklist D2. | R-602, R-603, R-604, R-609 |

## Administration

B: 6 · C: 24 · D: 1

| No. | What is missing | Who feels it | Size | Part, who, or why later | Where from |
| --- | --- | --- | --- | --- | --- |
| **B83** | The readiness list for "Human resources and payroll" is empty: nothing says that shifts, leave types, policies, pay groups or approvers are still missing, and going live is one click without any check. | administrator of a new customer | small | **G16.** HR is the only module sold, and it is the one without a list; a new customer finds out at the first payroll. | FR-ADM-ONB-03, R-339 |
| **B84** | The page for own fields offers seven kinds of record, but employments, leave requests, field tasks and job postings show such a field nowhere. If an administrator marks one of them as compulsory, nobody can ask for leave or make a task any more; a compulsory field on a person or an employment stops every hire. | HR, managers, every employee | small | **G16.** It happens only after an administrator makes such a field compulsory, and it can be undone. | FR-KRN-MET-01, R-217 |
| **B111** | Giving any ready-made role waits for a second administrator, also the ordinary role Employee, and each one is approved singly: 50 presses for 50 new people. | administrator | medium | **G26.** Same cause as B112. A group that has the role is the way round. | FR-ADM-ROL-04, FR-KRN-IAM-14 |
| **B113** | The administrator cannot copy or change a ready-made HR or payroll role, because nobody may put in a right they do not hold. Another person who holds the role and may manage roles is needed, and no ready-made role is made for that. | administrator | medium | **G26.** A safety rule set on purpose (CR-210, R-2290). The product owner decides (R-3416). | FR-ADM-ROL-02, FR-KRN-IAM-11 |
| **B114** | A file of new users with the e-mail address "nomail" or the time zone "Mars/City" passes the check and is saved. The invitation then never arrives. | administrator, new user | small | **G26.** The administrator finds out when people complain. | FR-ADM-USR-02, FR-KRN-INT-03 |
| **B116** | The administrator of a new customer gets 47 notices and 47 e-mails "A scheduled job did not start" in the first minutes. All are false. | administrator of a new customer | small | **G26.** Real warnings are lost among them, or people stop reading them. | FR-KRN-JOB-06 |
| **C126** | When a new country pack is installed, its policies start at once; the administrator cannot choose a later date. Seeing beforehand which employees' results would change has no page either. | administrator, HR | medium | **You decided it.** The pack can be installed on the wanted day, and tax and contribution tables carry their own dates. | FR-HRM-POL-05, R-962, R-2308, CR-159, R-2400, R-953 |
| **C127** | Help is one page for administrators in English and Urdu with a first tour. A page does not open the help that belongs to it, HR, payroll and managers have no help, and there is no Arabic. | administrator, HR, payroll | medium | **You decided it.** The product owner already put help on every page and Arabic after Release 1. | FR-ADM-UXA-07, R-2503, CR-084, R-2084 |
| **C128** | Arabic is not available in the program or the app, and the app shows no Islamic (Hijri) dates. | employee | large | **You decided it.** Arabic belongs to the later country packs; the web shows Hijri dates for holidays. | FR-HRM-MUX-07, FR-KRN-LOC-01, R-921, CR-084, R-2503 |
| **C129** | A person cannot choose their own time zone, date style or first day of the week. | employees | medium | **You decided it.** Company-wide defaults exist and suit a customer in Pakistan; only the Hijri choice was promised. | FR-KRN-LOC-02, FR-ADM-USR-10, R-379, R-2643 |
| **C130** | A customer cannot add its own kind of organisation structure beside the three that ship, and extra reporting lines between units have no page. | administrator, HR | medium | **You decided it.** Both parts were decided by the product owner; types of units and all names can be changed. | FR-ADM-ORG-04, R-2308 |
| **C131** | The way times, addresses and names of people are written cannot be set per company, and nobody can set date or number style for themselves on a page. | administrator | medium | **You decided it.** Dates and numbers can be set per company, which is what matters in Pakistan. | FR-ADM-LOC-05, R-2643 |
| **C132** | No page for record types of the customer's own and their entries. | administrator | medium | **You decided it.** Decided by the product owner; the server can do it already. | FR-KRN-MET-10, R-2308, R-1718 |
| **C133** | No page to tighten which steps a field task may take. | administrator | medium | **You decided it.** Decided by the product owner; the server can do it already. | FR-KRN-MET-30, R-2308, R-1717 |
| **C134** | No page for settings a person makes for themselves only. | employee | medium | **You decided it.** Decided by the product owner; the server can do it already. | R-2643 |
| **C135** | A saved view and a form cannot be renamed. | HR | medium | **You decided it.** Decided by the product owner; the server can do it already. | R-2643 |
| **C136** | A company made by mistake cannot be deleted on a page. | administrator | medium | **You decided it.** Decided by the product owner; the server can do it already. | R-2646 |
| **C137** | Only roles, groups, users and settings show who changed them and have a history. Option lists, custom fields, number series, approval routes, letter templates, message texts, switches, data scopes and conflict rules show neither who changed them last nor when; the administrator must search the change log. | administrator | medium | **Proposed.** The change log holds everything, it is only slow to find. | FR-ADM-NAV-03 |
| **C138** | Fields a customer adds do not appear in the standard reports, cannot be filled from an import file and cannot be used in an approval route. | HR, administrator | medium | **Proposed.** The fields can be exported from the lists; see also the next line about forms that do not show them. | FR-KRN-MET-02, R-217 |
| **C139** | The dates of a financial period cannot be changed and a wrongly made year cannot be removed. Periods are opened and closed for everything at once, without a checklist, and the page does not show who closed one. | finance, administrator | medium | **Proposed.** Nothing in Release 1 follows these periods; payroll months have their own closing. | FR-ADM-ORG-05, R-1705, R-2946 |
| **C140** | A customer cannot add fields of the kinds money, date with time, file, formula or link to another record, and cannot make a field appear or become compulsory only in certain cases. Fields that name a user or an employee can be added but not filled in on any page. | administrator, HR | medium | **Proposed.** Text, numbers, dates, yes/no and choices cover the usual needs; offering a kind nobody can fill in is misleading. | FR-KRN-MET-01, CR-071 |
| **C141** | Tax and registration numbers of a company are not checked for their form, so a mistyped number is accepted. A currency for the whole group of companies cannot be set. | administrator, finance | small | **Proposed.** The number is typed once and shown on documents, where a mistake is seen; nothing adds companies up in Release 1. | FR-ADM-ORG-01 |
| **C142** | If a branch or company code is renamed and later used again, two number series can print the same number; the second document is then refused until an administrator changes the series. | administrator | small | **Proposed.** Rare; the database refuses the duplicate. | R-046, R-047 |
| **C143** | A change of many user accounts at once stops half way when the browser is closed, and the list of results is lost. | administrator | small | **Proposed.** Each person is changed whole or not at all. | R-086, R-089 |
| **C144** | Changing texts, the program does not say when a newer version changed a text the customer had reworded. | administrator | small | **Proposed.** The page shows both texts side by side. | R-555 |
| **C145** | A customer with companies in two countries cannot have two country packages give the same setting different values. | administrator | small | **Proposed.** It matters with a second country; Release 1 is for Pakistan. | R-262, R-261, R-371, R-369 |
| **C146** | Filters by day in the lists of background work and messages use world time, so work near midnight can fall on the next day. | administrator | small | **Proposed.** Only the display near midnight; nothing is lost. | R-294 |
| **C168** | Internal words and long internal numbers stand where names belong: pay group and month in the list of pay runs, the person who fetched a bank file, the words of the tax rule, "hrm.employee_no" in Numbering, "workflow.task_assigned" in Notification texts, "iam.sign_in_succeeded" and an identifier instead of a person in the security pages. | payroll, administrator | medium | **Proposed.** The pages can be used; it looks unfinished. | FR-HRM-PAY-10, FR-KRN-NUM-01, FR-KRN-AUD-04 |
| **C179** | Small faults: the form for a group gives an example with a hyphen and then refuses it; groups and a few lists have no filter, order or saved views; saving a setting with the same value writes a line into its history; the exported list of users leaves the companies empty for people whose role covers all. | administrator | small | **Proposed.** Each has an easy way round. | FR-ADM-USR-06, FR-ADM-NAV-02, FR-KRN-SET-04, FR-ADM-USR-09 |
| **C180** | The page "Feature flags" is empty, and the set-up guide sends people there to choose the modules to use. | administrator of a new customer | small | **Proposed.** Modules follow from the licence; there is nothing to choose. | FR-KRN-SET-05, FR-ADM-ONB-01 |
| **D35** | The 20 banks were typed from memory and the holidays of 2027 are a guess; both must be compared with the State Bank list and the government's notice. | administrator, HR | - | **Customer's administrator or product owner; build team corrects the package.** Checklist I15. | R-370, R-368 |

## Integrations

C: 9

| No. | What is missing | Who feels it | Size | Part, who, or why later | Where from |
| --- | --- | --- | --- | --- | --- |
| **C147** | No page to send events to other programs by themselves, to see what was sent and to send it again. Only three events can be chosen, all about approvals. | administrator | medium | **You decided it.** Decided by the product owner; the server can do it already. | FR-KRN-INT-02, R-2308 |
| **C148** | Partners who want to connect their own programs get no description of the interface, no examples and no list of errors. The tracking number of a call is not kept with its result. | vendor, customer's programmers | medium | **Proposed.** A should item; the rules for versions exist and test copies for partners can be made. | FR-HRM-API-11 |
| **C149** | Exchange rates do not arrive by themselves from a bank or a rates service; they are typed in or read from a file. | administrator, finance | medium | **Proposed.** Rates are typed in or read from a file; a rates service must first be chosen and paid for. | FR-KRN-LOC-04, FR-ADM-LOC-03, R-1708, R-2081 |
| **C150** | Files in the formats JSON and XML can be neither imported nor chosen for an export; CSV and Excel work. | administrator | small | **Proposed.** People work with Excel; other programs can use the programming interface. | FR-KRN-INT-03, CR-072 |
| **C151** | The way to connect other systems is there, but no connection to a bank, a tax portal, an e-invoicing service or an SMS sender. | payroll, finance | large | **Proposed.** Files do the work today; each connection needs a bank, an authority or a provider to agree first. | FR-KRN-INT-05, FR-ADM-INT-03, R-2077 |
| **C152** | The page for automatic files can limit an outgoing list only by company, and the record of who changed what cannot be sent to another system by itself. | administrator | medium | **Proposed.** Other limits exist for programmers; sending the record needs a decision. |  |
| **C153** | An access key for another program covers all companies and cannot be changed afterwards; a new one is made and the old ended. | administrator | small | **Proposed.** A new key is made in a minute and the old one ended. | R-298, R-208, R-299 |
| **C182** | Connections are only shown on the page: e-mail, phone alerts and an SFTP server for files are set up on the server by the operator. | administrator, operator | medium | **Proposed.** It is done once per customer. | FR-ADM-INT-03, FR-ADM-INT-05 |
| **C183** | A key for another program can do three things only: send punches, send test results of candidates and fetch print jobs. No other system can read or write anything else with a key. | customer's programmers | large | **Proposed.** Files in and out by a schedule do the work today. | FR-KRN-INT-01, FR-ADM-SEC-02 |

## Platform and operations

B: 6 · C: 11 · D: 8

| No. | What is missing | Who feels it | Size | Part, who, or why later | Where from |
| --- | --- | --- | --- | --- | --- |
| **B85** | The page that sets up a new customer has no choice of packs, so the Pakistan pack must be installed afterwards by the customer's administrator or by command. | vendor | small | **G17.** The server can already do it; a customer in Pakistan needs this pack before the first payroll. | FR-ADM-PLT-02 |
| **B86** | On the vendor's page a customer can be given more users, a new end date or an add-on, but not a further part of HR (such as payroll, recruitment or field tasks) or a country pack. That needs a file written by hand and a command. | vendor, who sells the product part by part | small | **G17.** Selling one more part to an existing customer is the vendor's most ordinary change. | FR-ADM-PLT-03 |
| **B87** | If the first administrator of a new customer lost or let expire the invitation, the vendor cannot send it again from the console; somebody needs access to the server. | vendor, new customer | small | **G17.** Happens at nearly every start (the link lives 72 hours). | FR-ADM-USR-02, FR-ADM-PLT-02, R-377 |
| **C157** (now B) | The copy of all data (for example for a customer who leaves) does not hold the attached files, such as contracts and identity papers, nor filled-in forms. | administrator of a customer who leaves | medium | **G19.** Decided by the product owner (R-3367). | FR-ADM-DAT-09 |
| **C159** (now B) | A customer who leaves cannot be closed or deleted: there is no step with approval, waiting time and check for a legal hold. Moving a customer to other servers is done by command only. | vendor | medium | **G19.** Decided by the product owner (R-3367). | FR-ADM-PLT-11, FR-KRN-TEN-01, CR-073, R-1257 |
| **C163** (now B) | A customer's own web address can be set up only by the vendor with typed commands, not on a page. | vendor | medium | **G17.** Decided by the product owner (R-3367). |  |
| **C154** | A customer with an own server but without the phone add-on cannot renew the licence online; a file is uploaded instead. | vendor, administrator | small | **You decided it.** The file works. | FR-KRN-ENT-11, R-1381 |
| **C155** | The vendor console does not show a customer's moves between servers and cannot repeat the short check of a customer. | vendor | medium | **You decided it.** Decided by the product owner; the server can do it already. | R-2643 |
| **C156** | A pack that brings a connection to another system cannot be made. Packs also cannot bring kinds of identity numbers, number series or who a policy applies to; an administrator sets those by hand. | administrator, vendor | medium | **Proposed.** The Pakistan pack works without them; it is one-time set-up work. | FR-KRN-CFG-01, R-261, R-371 |
| **C158** | The system health page does not name slow database queries. | administrator, vendor | small | **Proposed.** Accepted by the product owner; only the people who run the database need it. | FR-ADM-OPS-05, CR-072 |
| **C160** | A customer with its own server cannot install an update from a page; its IT does it with the installer. | IT of a customer with its own server | large | **Proposed.** A web page that replaces the program would be a risk of its own; the page shows the installed version and whether the update files are genuine. | FR-ADM-PLT-12, FR-ADM-OPS-09, R-1514 |
| **C161** | A licence cannot be tied to one server. | vendor | medium | **Proposed.** It is optional; licences are signed, dated and can be withdrawn. | FR-KRN-ENT-01 |
| **C162** | During a later update of many customers, a customer whose data is not updated yet would see an error instead of the page "under maintenance" if the new servers are started first. | vendor, customers during an update | small | **Proposed.** It matters only from the second release on, and the instructions give the right order. | R-2392, R-686 |
| **C164** | When many customers are upgraded in one go: a trial customer named by mistake is dropped without a word, the second person sees only the number of the run, and nobody is told if the upgrade program itself stops. | vendor | small | **Proposed.** The console shows a stopped run after five minutes. |  |
| **C165** | The invitation to a customer's first administrator and the vendor's own e-mails are in English only. | vendor, new customer | small | **Proposed.** It is one e-mail per customer. | R-358 |
| **C166** | The background program asks every customer's database every two seconds; with very many customers this costs money. | vendor | medium | **Proposed.** It matters only with a very large number of customers. | R-024 |
| **C167** | A customer cannot see or order a test copy of their system on a page; the vendor makes it. | administrator, vendor | small | **Proposed.** The vendor makes test copies; a customer rarely needs one. | R-769 |
| **D36** | The database stays in the customer's region, but files and backups go to one store per installation and nothing checks where that is. | vendor | medium | **Product owner.** Checklist A16. | FR-HRM-PRV-12, R-575 |
| **D37** | The speed test was not repeated on the finished program. At the last one some payroll and attendance pages and the managers' overview took 2.3 to 5.6 seconds with 50,000 employees; the target is 2. | payroll, HR and managers of very large customers | medium | **Build team.** Checklist J7. | NFR-01, R-598, R-573, R-076, R-115, R-160 |
| **D38** | While one large customer runs its payroll, another customer on the same machine gets answers about twice as slowly; the target is at most 1.5 times. It has never been measured on real servers. | other customers on the same server | small | **Hosting.** Checklist G15. | NFR-09, R-528 |
| **D39** | The program still calls itself version 1.0.0 of 8 December 2026 and shows the old notes. The date also decides whether a customer's maintenance covers the version. | administrator, vendor | small | **Product owner gives the date, then build team.** Checklist J8. | R-2401 |
| **D40** | Nobody is named yet as on call for the vendor's push service. | vendor | small | **Product owner.** Checklist A10. |  |
| **D41** | The ready-made server packages (container images) have never run as servers, and no upgrade of a very large customer, or of one with recruitment, tasks or location data, was tried. | vendor | medium | **Hosting.** Checklist J2, J3. |  |
| **D42** | The servers must be set up right: encrypted addresses, an outside watch, and a backup every 15 minutes, on which the promise to lose at most 15 minutes of data depends. | everybody | - | **Hosting.** Checklist G2, G6, G17. | NFR-17, R-005, R-025, R-070, R-297, R-360 |
| **D43** | Last steps on the finished version are open: record the phone's calls once more, run the app on the Android emulators, repeat the load test, sign with the real key, and walk through every role's day. | everybody | - | **Build team (final round) with the product owner.** Checklist J4 to J7, J14. | R-1974, R-2399, R-1824, R-1804 |

## Works, but no automatic test checks it

Nothing to decide: small tests to add when somebody works on the part.

- The document is made from the register, but no server test checks that the register's lines appear in it. (FR-HRM-PRV-14)
- The page "which rule applies to this person and why" works for the location rule too, but no test checks it for that rule. (FR-HRM-ATT-41)
- Giving a task to a whole department works on the page and the server, but no test checks it. (FR-HRM-TFA-02)
- Counting the rounds of rework is tested; passing the review to the next manager after the limit works but no test checks it. (FR-HRM-TFA-20)
- The coloured band (production, test copy, sandbox) and the question before saving in production work, but no automatic test checks them. (FR-ADM-NAV-05)
- All pages are made of parts that work with the keyboard, but the editors (approval routes, forms, page design, import columns) were never tried from start to end with the keyboard alone. (FR-ADM-UXA-01)
- The app decides nothing by itself and the server checks everything, but no automatic test watches that this stays so. (FR-HRM-MOB-02)
- Password and code boxes do not offer copying and shown numbers cannot be marked, but no test checks it and a company cannot change the rule. (FR-HRM-MSEC-11)
- Large buttons, the phone's larger text and three colour themes are there, but no test checks button size or larger text. (FR-HRM-MUX-06)
