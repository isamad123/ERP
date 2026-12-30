# X1 Attendance and location rules (CR-247, Release 1)
Rulings R-3330 to R-3339. **Class B** (rights, positions): a fresh Opus review before the merge. Model: Opus, high effort. Key of the generated files: `S1.121b` (X1).
Status: APPROVED by the standing ruling (CR-083).
Requirements (all Release 1): FR-HRM-ATT-01, FR-HRM-ATT-35, FR-HRM-ATT-36, FR-HRM-ATT-37, FR-HRM-ATT-39, FR-HRM-PRV-05, FR-HRM-PRV-06, FR-ADM-SEC-03.
Builds on S1.27a (capture), S1.28a (rosters), S1.64b and c (location rules, notices, purposes), S1.74a1 and S1.98 (alert rules), S1.81a and b (field journeys, work-time trails).

## Build
1. **Browser check-in follows the location rules.** While a company takes positions (`hrm.att.location_enabled`) and an `attendance_location` policy covers the person, a check-in in the browser is judged by it as a punch without a position: mode A refuses it and names the phone app,
   modes B and D keep it as an exception that goes to the reviewer of the policy (with the reason where the policy asks for one), mode C takes it as before. A company may switch browser check-in off altogether (`hrm.att.web_punch_enabled`, on as shipped). The page says beforehand what applies.
2. **Shared check-in screen.** Wrong numbers are counted per screen; after `hrm.att.kiosk_wrong_limit` of them within `hrm.att.kiosk_pause_minutes` the screen takes no number for that time, and a security event is written. The answer names the first name only.
3. **Alert on looks at evidence.** A new kind of security alert rule, `evidence_access`: somebody opened positions or evidence files of other people at least so many times on one day. The number is the customer's.
4. **Location notice after a change.** The page of the notices and the HR workspace say when the purpose register or the time positions are kept changed after the notice in force was published; publishing a new notice asks everybody again and ends the reminder.
5. **The second person of a field journey or trail assignment** is asked by everybody the same person has assigned and that still runs, not by one assignment alone. When a unit or a rule made by one person alone comes to name more people than that person may assign, those who were counted stay,
   the others wait, and a new approval is asked for by itself.

### Data (expand only)
`iam.security_alert_rules.kind` gains `evidence_access`; index of `aud.access_log` by type and time; `hrm.field_journeys.growth_asked_at`, `hrm.trail_assignments.growth_asked_at`, `hrm.location_purposes.changed_at`. The member tables of the two assignments also keep who was counted
when one person alone made a unit or rule version. No new address, no new permission.

## Rulings (recommendations, CR-083)
- **R-3330 A browser gives no position**, so it is judged as "no position" by the rules that exist (`LocationCaptureRules`), never by a second set. Mode C (any place) does not flag it. The gate's QR code and the shared screen are not browser check-in: they stand at a place. No notice is asked, because no position is taken.
- **R-3331 A screen is its sign-in** (as its punches already are, R-155): every shared screen has a user of its own. A right number in between does not start the count again; a number of somebody who left counts as wrong and is answered like an unknown one. Shipped: 10 wrong numbers, 5 minutes; both are the company's to change.
- **R-3332 A look is one entry of the access log** that showed an exact position or a map cell of somebody else, or one evidence file opened by somebody who did not upload it, whatever its number of rows but none (R-3339: a look that showed nothing and a trial of the rules do not count; large files are the kind `bulk_export`). One's own positions never count. The day is the UTC day, as for name lists (R-600). One alert per person and day,
  when the number is reached; it names the rule and how many people reached it, as the other kinds.
- **R-3333 What makes a notice old:** what is kept, why, how long and who may see it, of any row of the register but the trails' (they have their own notice) and the site boundaries; and another value of `hrm.att.evidence_retention_months` than on the day of publication. Marking a row reviewed, its basis, its note or its review date does not. Capture goes on meanwhile.
- **R-3334 Who counts for the second person:** everybody named by the assignments the same person made, started or planned, approved ones too; a person named twice counts once. The assignment being changed counts as it will be.
- **R-3335 Growth.** Only versions made without a second person are limited: whoever approves a unit or a rule reads that it goes on taking people in (R-1995, R-2151). Within the number, newcomers are covered as before. The request is made by the system once per version, from the next possible day; neither the maker of the assignment nor anybody it covers decides it. Refused or lapsed, the
  others go on waiting, the list says how many, and saving the assignment asks again.

- **R-3336 A trail lasts as long as its cover.** Every point and check-in is judged by what stood at its own time: the maker's assignments, the company's number and rules. Whatever ends somebody's cover (a further assignment, a lower number, a hire, a move of a person or of a unit) ends their session at that time, also one checked out of before the change is worked on (`TrailCoverage.CloseAsync`;
  consumer `hrm.trail_cover_ends` for hires and moves, of units too; the daily job looks a second time). A hire or a move that can touch no session reads nobody else. A batch of a running session trusts its check-in and asks only what was written since.
- **R-3337 First people of older assignments** are those the unit or rule named on its first day, among the people known when it was made; the daily jobs write them down.
- **R-3338 The list of a day** names whoever was covered at some time of it or recorded on it.
- **R-3339 The pause of a shared screen** runs from the wrong numbers themselves, to the second.

## Acceptance
Each rule with a test that names its FR; the pages in English and Urdu, both directions, keyboard, 360 pixels, axe. Isolation suite, permission and gate lists unchanged in number.

## Not in this slice
One's own punches and roster days (R-3239, built with the leave repairs, CR-230). The personal PIN of the shared screen (G21, R-3401); the roster pages (G25) and the attendance pages and reports (G10) but for the sentences above; the phone app (its check-in follows the rules since S1.64b).
