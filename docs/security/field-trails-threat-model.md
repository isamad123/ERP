# Work-time trails threat model (slice S1.81b, CR-199 Part B, server)

Scope: everything on the server that decides about, stores, shows or removes the positions a phone records between a person's check-in and check-out (`/api/hrm/trails*`, the mobile command
`hrm.trail.points`, the jobs `hrm.trail_sessions_close` and `hrm.trail_purge`, the consumer `hrm.trail_device_ends`, the export `hrm.trail_day`). The phone service (Part B2) and the web screens (B3) extend this
document when they are built. Rulings R-1910 to R-1914 and R-1930 to R-1947 (`docs/registers/risks-and-changes.md`). Fresh review: `docs/reviews/S1.81-review.md`.

## What is protected
Where a named person was, minute by minute, during work. That can show a doctor, a union office, a place of worship or a second job, and it invites control beyond its purpose. The person is the one to protect most;
next, the company, which must be able to show who was recorded, by whose decision, with whose consent, and who looked.

## Who might misuse it
A line manager watching a report; an HR administrator out of curiosity or under pressure; somebody who assigns a colleague to settle a score, or assigns quietly many people in small steps; an administrator who switches it on
alone; the person's own phone (a changed app sending false or extra points); somebody with a copy of the database, a backup, a test copy or an export file; the vendor's support; another customer's user.

## Threats and what stops them
| Threat | Control | Shown by |
|---|---|---|
| **Recording somebody nobody decided about, or without their yes** | Six things must all be there, asked at the check-in and again at every batch: licence `hrm.field_trails`, the company switch, the recorded legal review, the company's rules, a published notice that fits them, and for the person an assignment and an accepted current notice. Any one missing: nothing is stored, and the phone is told why (R-1935 to R-1938). | `TrailRecordingTests` (sessions, points), `TrailSetupTests` (switch) |
| **One person alone turning it on** | The switch needs two administrators; HR alone cannot. Switching **off** needs one holder of `hrm.trails.configure` and works at once (R-1947). Rules that keep positions over 365 days, let one person assign more people, or take somebody off the protected list wait for a second person (R-1911, R-1934). | `TrailSetupTests` |
| **Targeting a person** | A reason and a last day are required; nobody assigns, changes, ends or approves an assignment that covers themselves; above the company's number, or while it has none, a second person approves; a protected person is covered only by a version a second person approved, also when they join a unit later (R-1930 to R-1933). Starts on the next working day at the earliest; the person sees assignment, rules and answer at any time. Every version is kept and in the change log. | `TrailSetupTests`, `TrailUnitTests` |
| **Recording outside work** | A session exists only from a check-in on the person's own phone and has its latest end fixed then (shift end plus grace, the day's most minutes, the assignment's end). None on a weekly off day, a holiday or a day with leave. A check-out from any source, a withdrawal, the assignment's end, sign-out, block, wipe or a lost phone permission ends it, and **a point already stored after an end or inside a break learnt of later loses its position**. The database refuses a point outside its session (R-1937, R-1938). | `TrailRecordingTests`, rules `hrm.tg_trail_points_rules`, `hrm.tg_trail_sessions_rules` |
| **A changed or copied app** | The phone has no authority: session, phone, person, assignment, consent, interval, movement, accuracy, number per day and time are judged by the server on its own clock; the clock difference of the phone is taken out; false-position and device-risk signals are kept as flags. A batch goes only to the session of that person and that phone; anything else is answered like one that does not exist. At most 500 points and 100 gaps a batch. | `TrailRecordingTests`, property test in `TrailUnitTests` |
| **Live watching** | Nobody but the person sees a session that runs or ended less than the display delay ago (at least 15 minutes; a shorter one cannot be set). The answer looks as if there were none. There is no view of more than one person (R-1941). | `TrailViewTests` |
| **A manager looking further than allowed** | `hrm.trails.read_team` shows only today's own direct reports, whatever data scope the role was given; at most seven days; positions rounded to four decimals (about 11 m) as a line without times, times without positions, gaps from-to without the reason. | `TrailViewTests` |
| **HR looking without need** | `hrm.trails.read_person` (only `hr_admin` in the baseline): one person, one day, after accepting the acceptable use of trails (its own text, not that of punches) and with a purpose, always. **Every look at somebody else is written to the access log before it is answered, also one that found nothing.** | `TrailViewTests` |
| **A role getting it by a pattern** | The permission does not end in `.read`, because the shipped auditor takes every `hrm.*.read`; the architecture test expands the patterns of every shipped role. Executive, payroll, finance and auditor roles hold none. | `TrailTests` (architecture), `TrailViewTests` |
| **A role that holds the permission but should see no positions** | HR's look and the export also ask the role's field rules: without `class:restricted` shown the answer is 403 (R-1948). `migrate` names every role but HR Admin that holds the permission. | `TrailViewTests`, `BaselineWildcardTests` |
| **Support** | Support grants are refused on `/api/hrm/trails` in the kernel gate before any permission; a grant can only hold reviewed permissions ending in `.read`, and no trail permission does. | `SupportGrantGate`, `SupportGrantTests` |
| **Export files** | One person, one day, with a named case; always held for a second person whatever the company's export settings, always watermarked, never schedulable, and made with the asker's own rights (R-1943). | `TrailViewTests` |
| **Pay or discipline from a trail** | No payroll, relations, compensation, performance, compliance or separation code may name a trail table or service; no database view or function but the trails' own guards reads them. | `TrailTests` |
| **Leaks through logs, errors, events, receipts, the change log** | Positions are sealed with the customer's key (`hrm.trail_points.position`) and stand in no other column; refusals name no value; the receipt holds counts. The test captures every log line of the host at every level and searches every table that could hold a copy. | `CR_199_PRV_02_no_position_of_a_trail_reaches_…` |
| **Backups, test copies, portable export** | Sealed in backups; test copies clear the trail tables (masking profile); the portable export leaves points, sessions and gaps out. | `MaskingProfile` and `PortableExportRules` tests |
| **Keeping too long** | Each point carries its last day. The daily purge clears positions after it, and earlier when the company shortens its period; a person on legal hold keeps theirs; an erasure clears them; the person's copy includes them. A longer period later never lengthens the life of a stored point (R-1940). | `TrailRecordingTests` |
| **Another customer** | One database per customer; every route is probed across customers. | `HrmProbe.Trails` (19 routes) |

## Known limits, accepted or for the review
- **A manager can often guess which time belongs to which part of the line**: the line keeps its order, and a day with few points leaves few possibilities. Leaving the times out would remove the list CR-199 section 4 grants.
- People who join an assigned unit, or come to match a rule, after it was approved are covered without a new approval; the second-person number counts the first day (as S1.81a, R-1918). Protected people are the exception.
- Several small assignments by one person are not added up. They are all in the change log and on the assignment list.
- Two people who agree can approve anything between them. The access log and the change log are the record.
- A false position the phone does not notice is stored as a true one. A trail is no proof, and the acceptable-use text says so.
- An ended sign-in is learnt from an event, a few seconds later; the end is set to the time it happened and what lies after it is cleared.
- Whether recording is lawful for a customer is their counsel's view. The product records who confirmed it and when; it does not judge it (R-1914).
