# G34 Performance and learning: from the goal to the result (CR-262, Release 1)
Status: **APPROVED** (standing ruling CR-083, R-3260; part G34 of `docs/slices/release-1-gaps-parts.md`, lines B156, B159, B161 to B166). Register numbers R-3867 to R-3876.
Release: 1.        Class: **B** (a rating leads to a raise; anonymity of peers; amounts of bonds). A fresh review before the merge.        Model: **Opus, high effort**.
Requirements: FR-HRM-PRF-01, FR-HRM-PRF-02, FR-HRM-PRF-04, FR-HRM-PRF-05, FR-HRM-PRF-09, FR-HRM-PRF-11, FR-HRM-MOB-130, FR-HRM-LND-02, FR-HRM-LND-03, FR-HRM-LND-04, FR-HRM-LND-06, FR-HRM-CMP-02.
Builds on: S1.49a and b, S1.50a and b, S1.73c (calibration), S1.71b (phone), **G33** (reviews open; joined), **G8** (raise rounds; `claude/g8-benefits` merged into this branch). Key of the generated files: `S1.49b-r2`.

## Goal (plain language)
People hear that a review round has begun and that a review waits for them. Goals can be handed down from the company to the units and people. A figure once recorded for a goal does not disappear. After a calibration everybody works with the rating in force.
Any person of the team can be nominated for a course, and an outside certificate entered for them. Whoever took part says what they thought of the course. The report of required training tells who is trained today. HR reads the amounts of training bonds.

## Build: performance
1. **B156, notices.** (a) `hrm.review.opened`, at once, to everybody who takes part in a round that opens and to their line managers, one each; also to somebody added to an open round. (b) `hrm.review.waiting`, by the daily job `hrm.review_phase_reminders`, once per person and round,
   when a self, manager or skip-level review can be answered. (c) `hrm.review.reminder`, by the same job, the days before the deadline that HR sets (`hrm.prf.reminder_days`, 7 as shipped), only while the review is not sent. (d) For peers and 360 the same two moments as
   **private** notices `hrm.review.feedback_waiting|feedback_reminder` (R-3867). A moved deadline of the round moves the date of the reviews that followed it.
2. **B159, goals of the company and of a unit.** "Add goal" on the goal tree, for a person, a unit or the company; offered is what the server says the person may make (`goalLevels`). HR and line managers see the rounds they answer for although they take no part themselves. A goal of a unit names the unit.
3. **B161, figure of a goal.** The server refuses a bare percentage for a goal with a target figure, with a key older phones say in words; nothing is changed. The phone asks for the figure.
4. **B162, rating in force.** One reader (`RatingsInForce`): the newest approved calibration, else the review's own rating. It serves calibration, the person's result, the list of outcomes and raises. The review's own rating stays and is shown beside it. A raise that nobody has recommended yet
   takes the new rating and its percentage by itself; one that was recommended keeps what was decided on and says that the rating is another one now.

## Build: learning
5. **B163, anybody of the team.** "Nominate somebody" and "Add outside training" on the team page, with the one employee picker: a manager finds the own team, HR the company.
6. **B164, what the participant thought.** On the own learning page, once the session is over: a rating of 1 to 5 and a text. HR reads it on the roster of the session; line managers do not.
7. **B165, report of required training.** A person counts once per rule, by the round in force today; a renewal that is not due yet is a column of its own.
8. **B166, bonds.** A field rule for `hrm.training_bonds` in the role `hr_admin`; every look at an amount is logged.

## Rulings (recommendations, CR-083)
- **R-3867 A notice about feedback for a colleague is private**: only the item in the own list of notices, no e-mail and no push, and no rule of the customer can add a reader. The log of sent messages names recipient, subject and time, and administrators read it; it would tell who was asked and, by a reminder, who has not answered.
  The kernel gets the catalogue key `private` for this. The job's own log names no number of these notices.
- **R-3868 One daily notice for each piece of news instead of one per review**, by the existing job: a manager with twelve reports gets one, not twelve. The reminder days are shipped as 7, as for training and papers; HR changes or empties them.
- **R-3869 What a person may make is said by the server**: company goals for who runs rounds, unit goals for who may manage goals of units. The shipped line manager has the direct team and makes goals for persons.
- **R-3870 A bare percentage is refused, not kept beside the old figure**: 60 % beside "40 of 100" would be two truths. What was typed stays on the phone; a phone of before says "A required answer is missing."
- **R-3871 The person sees the rating in force beside the rating of the review**, never the reason of the calibration and not who asked for it.
- **R-3872 After a calibration the suggestion is read at the calibrated rating**: the bands of the round are bands of the score, and the score belongs to the review. It stays a suggestion.
- **R-3873 HR and managers choose people with the employee picker**; the server's scope decides. Nobody enters an outside certificate for themselves without a role that covers them; the refusal says so.
- **R-3874 Feedback on a course is read by who runs the courses of the company, with the name, and the form says so.** It is kept with the seat, may be sent again, and is never in a list, an export or the pages of the change log. The learning record shows it through its seat (a record is never changed).
- **R-3875 The round in force**: the newest round of a person and a rule. Open and not yet due after a completed one: still trained, and "renewal ahead". Open and never completed: "due". Past its date: overdue. Waived: not counted. Rounds stand in the order they were made (`round_no`, R-3881), never by a date. Only people who work here today are counted (R-3883).
- **R-3876 HR reads and enters bond amounts, nothing else of a salary.** Payroll sees a bond in the final settlement, as before.

## Rules
- Nobody but the persons who put a peer on a review can tell who was asked; nobody can tell who answered (R-3556, R-3557, R-391).
- English and Urdu for every text. The start page does not grow. No size allowance is raised here.

## Acceptance
- A round is opened: participants and managers are told once; with the shipped roles nobody finds a peer's notice in the log of messages, in an event of the job or by a rule.
- HR who takes no part makes a goal of the company, another HR person approves it, it is handed down to a unit and to a person.
- An old phone's percentage for a goal with a figure changes nothing and is answered in words; the new phone sends the figure.
- A calibration from 3 to 4 changes the person's page, the outcomes and a raise that waits, and leaves the review's rating as it is.
- A person without any seat or record is nominated and gets an outside certificate; a manager does not find a person of another team.
- Everybody trained and renewals ahead: 100 %.
- The shipped HR role reads what leaving would cost; no other salary field opens.

## Not in this part
The talent grid reads the score, not the rating (S1.73c); a notice about a decided calibration; feedback to the trainer; files of training reports (G35).

## After the review (`docs/reviews/G34-review.md`)
R-3880 to R-3886 are repaired; the rows of the register say how. New with them: the design key `own_only`, the column `hrm.training_requirements.round_no` with its trigger (files `V202612241547` and `V202612241617`), the notice `hrm.review.opened_late`, and `rated` in the answer of adding people to a round of raises.
