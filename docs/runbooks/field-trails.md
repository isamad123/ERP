# Work-time trails: for HR and administrators (S1.81b, CR-199 Part B)

A trail is the way a chosen person took during work, from their check-in on their phone to their check-out. It is off everywhere until all steps below are done. **Do not start without your counsel's written view.**

## Switching on
| Step | Who | Where (API until the web pages of part B3) |
|---|---|---|
| 1. Licence `hrm.field_trails` | Vendor | licence file |
| 2. Record who confirmed the legal review and on which day | Holder of `hrm.trails.configure` | settings `hrm.trail.legal_review_by`, `hrm.trail.legal_review_on` (company) |
| 3. Set the rules: interval, movement, accuracy, points and minutes a day, grace, days kept; optional delay, battery floor, pauses, number of people one person may assign, protected people | the same; a second person where the rules get looser or keep more than 365 days | `POST /api/hrm/trails/policy` |
| 4. Write and publish the notice, English at least | the same | `POST /api/hrm/trails/notices`, then `/notices/publish` |
| 5. Turn on `hrm.trail.enabled` for the company | One administrator asks, another approves | settings |
| 6. Assign people: named employees, a rule or a unit, with a reason, a first and a last day | Holder of `hrm.trails.assign`; a second person above your number | `POST /api/hrm/trails/assignments` (`/preview` shows who and whether a second person is needed) |
| 7. Each person reads the notice and accepts or declines | The person, on the phone | |

No number has a built-in value: the software refuses the rules until your company gives them. **Wider rules ask everybody again:** recording more often, more exactly or longer, keeping longer or allowing fewer pauses stops
all trails until a new notice is published and accepted. Stricter rules apply without asking.

## Stopping
- **Everybody, at once:** any holder of `hrm.trails.configure` turns `hrm.trail.enabled` off. No second person is needed. Points a phone still holds are refused.
- **One assignment, at once:** `POST /api/hrm/trails/assignments/{id}/end`.
- **One person:** they withdraw their agreement at any time. A person who declines or withdraws is not penalised by any rule in the software; what HR does is your policy, so write it down beforehand.
- Positions already recorded stay until their last day. To remove them earlier, shorten the days kept (the next night clears the rest) or use an erasure request.

## Looking
- A line manager sees direct reports only, up to seven days, as a line and a list of times. "From–to nothing recorded" has no reason, on purpose. Do not ask the person for one as a routine.
- HR sees one person and one day, after accepting the acceptable use once and giving a purpose each time. Every look is in the access log (`hrm.trail_points`), with the purpose.
- Nothing is shown while the person is at work, nor in the first minutes after (your delay, at least 15).
- An export needs a case and a second person, always.

## Questions people ask
| Question | Answer |
|---|---|
| Why is there no trail for a day? | `GET /api/hrm/trails/people` shows the person's answer. Otherwise: no check-in on their own phone, a day off, a holiday or leave, or the phone had no permission. |
| A session ended before the check-out | It ends at the shift's end plus your grace, at your most minutes a day, or when the assignment ended. "Forgotten" means no check-out ever came. |
| Someone joined an assigned unit | They are covered from that day, but only recorded after they accepted. A protected person is not covered unless a second person approved the assignment. |
| The switch is on, nothing is recorded | `GET /api/hrm/trails/policy` answers `missing`: most often a notice newer than the last wider rules. |

## Jobs
`hrm.trail_sessions_close` (daily 03:05) writes down the end of sessions without a check-out. `hrm.trail_purge` (daily 03:15) clears positions past their last day and drops empty months. Their logs hold counts only.
