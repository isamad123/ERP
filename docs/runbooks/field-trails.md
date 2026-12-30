# Work-time trails: for HR and administrators (S1.81b and S1.81d, CR-199 Part B)

A trail is the way a chosen person took during work, from their check-in on their phone to their check-out. It is off everywhere until all steps below are done. **Do not start without your counsel's written view.**

## Switching on
| Step | Who | Where (web: menu "Work trails"; the API beside it) |
|---|---|---|
| 1. Licence `hrm.field_trails` | Vendor | licence file |
| 2. Record who confirmed the legal review and on which day | Holder of `hrm.trails.configure` | settings tab Switch (settings `hrm.trail.legal_review_by`, `hrm.trail.legal_review_on`, company) |
| 3. Set the rules: interval, movement, accuracy, points and minutes a day, grace, days kept; optional delay, battery floor, pauses, number of people one person may assign, protected people, **who sees what** (below) | the same; a second person where the rules get looser, show a role more or keep more than 365 days | tab Rules (`POST /api/hrm/trails/policy`) |
| 4. Write and publish the notice, English at least (**the software adds who sees a trail**, in English and Urdu, from your rules) | the same | tab Notice (`POST /api/hrm/trails/notices`, then `/notices/publish`) |
| 5. Turn on `hrm.trail.enabled` for the company | One administrator asks, another approves | tab Switch; the approval in Approvals |
| 6. Assign people: named employees, a rule or a unit, with a reason, a first and a last day | Holder of `hrm.trails.assign`; a second person above your number | tab Who is recorded (`POST /api/hrm/trails/assignments`; `/preview` shows who and whether a second person is needed) |
| 7. Each person reads the notice and accepts or declines | The person, in "My work trail" on the web or on the phone | |

No number has a built-in value: the software refuses the rules until your company gives them. **Wider rules ask everybody again:** recording more often, more exactly or longer, keeping longer, allowing fewer pauses or showing a role more stops
all trails until a new notice is published and accepted. Stricter rules apply without asking.

## Stopping
- **Everybody, at once:** any holder of `hrm.trails.configure` turns `hrm.trail.enabled` off. No second person is needed. Points a phone still holds are refused, also when recording is on again before the phone sends them.
- **One assignment, at once:** tab Who is recorded, "End now" (`POST /api/hrm/trails/assignments/{id}/end`).
- **One person:** they withdraw their agreement at any time. A person who declines or withdraws is not penalised by any rule in the software; what HR does is your policy, so write it down beforehand.
- Positions already recorded stay until their last day. To remove them earlier, shorten the days kept (HR and managers stop seeing them at once; the next night clears them; a very large number may take more than one night, and the job's log says how many are left) or use an erasure request.

## Who sees what (`viewers` in the rules; R-1949)
One line per role: {role, reach, periods, route, times}. The role also needs the permission `hrm.trails.read_team`.
| Choice | Meaning |
|---|---|
| `reach` | `direct`: the people who report to the viewer. `below`: everybody below them in the reporting line. |
| `periods` | When recording ran and when it stopped, never why. |
| `route` | The way, without times (drawn again every 100 m). **Together with `periods` a viewer can work out roughly when the person was where.** |
| `times` | The time at each place. It contains the route, so the route must be allowed too. |

- **You start with the line manager seeing all three for direct reports: the direct manager can see where the person was and when.** Every other role sees nothing until you name it. An empty list shows trails to no supervisor.
- More for a role, or more people: a second person approves, recording stops, and everybody is asked again with a new notice. Older days stay as people agreed to them. Less: at once, for all days.
- **`below` needs a role whose own data scope reaches that far.** The shipped line manager role reaches direct reports only, so for managers of managers name a role of your own with a wider data scope and the permission.
- Leave `viewers` out of a later version to keep the lines as they are. Executive, payroll, finance and auditor roles, and copies of them, are refused.
- **What your own notice text should say about managers:** do not repeat or soften who sees what; the software's sentences stand under your text. For the start they are: "Your direct manager (role: Line Manager) can see where you were and when: your route, the time at each place, and when recording ran or stopped." / «آپ کا براہِ راست مینیجر (کردار: لائن مینیجر) دیکھ سکتا ہے کہ آپ کہاں تھے اور کب: آپ کا راستہ، ہر مقام کا وقت، اور ریکارڈنگ کب چلی یا رکی۔»

## Looking
- A supervisor sees what the rules show their role, up to seven days, only of days on which the person stood below them. "From–to nothing recorded" has no reason, on purpose. Do not ask the person for one as a routine.
- HR sees one person and one day, after accepting the acceptable use once and giving a purpose each time. Every look is in the access log (`hrm.trail_points`), with the purpose.
- Nothing is shown while the person is at work, nor in the first minutes after (your delay, at least 15).
- An export needs a case and a second person, always; the second person reads whose trail, which day and which case.

## On the person's phone (S1.81e)
- **What they see.** Until they answer, a bar on every screen asks them to read the notice; it stands on "My work trail" with who will see the trail, and Accept or Decline. While recording runs, a standing notification "Work trail on" and the same bar.
- **What stops it:** checking out, a break, the latest end, signing out, taking the agreement back (at once, also without a connection), location or notifications switched off. With notifications off nothing is recorded, on purpose: nobody is recorded without a sign.
- **Pause** (only if your rules allow it): one tap, "Go on" ends it, or your longest time does.
- **What the phone cannot know:** while the app is locked it hears nothing from the server. A check-out at a gate reader or your switch reaches it when the person next opens the app; what it took meanwhile is refused and deleted.
- **What to ask of people:** allow the precise location and notifications for the app, open the app once after restarting the phone, and check out on the phone.

**Before you switch trails on, set `itg.mobile.max_offline_hours`.** Until it is set, a check-out made where there is no signal is refused once it is five minutes old. The phone does not record on (the person's tap stands), but the check-out is missing from the attendance and the person must ask for a correction (R-2275, R-2279).

**A withdrawal told late takes back a newer yes too.** Somebody who withdraws on the phone without a connection and then accepts on the web is withdrawn again as soon as the phone tells the company. That errs on the safe side: they accept once more.

## Questions people ask
| Question | Answer |
|---|---|
| Why is there no trail for a day? | `GET /api/hrm/trails/people` shows the person's answer. Otherwise: no check-in on their own phone, a day off, a holiday or leave, or the phone had no permission. |
| A session ended before the check-out | It ends at the shift's end plus your grace, at your most minutes a day, when the assignment ended or no longer covered the person (someone joined or moved, a unit moved to another place, the number was lowered, the same person assigned more people), or when leave for that day was approved. "Forgotten" means no check-out ever came. |
| Many gaps "app stopped" | The phone's battery saver closes apps, or the person swipes the app away and Android ends it. Ask them to exclude the app from battery saving; the next opening goes on. |
| Gap "no signal" all day | Only the approximate location is allowed, or the accuracy in your rules is too strict for the places they work in. |
| Someone joined an assigned unit | They are covered from that day, but only recorded after they accepted. If one person made the assignment alone and it now names more people than one person may assign (all of that person's assignments count together), the new ones wait until a second person approves; the software asks by itself, once, and the list says how many wait. A protected person is not covered unless a second person approved the assignment. |
| Somebody on the protected list has left | They stay on the list and stop nothing: the rules can still be changed. Take their number out when you like; that needs no second person. Somebody who is hired again, or moves to another company, has a new employment there and has to be put on the list again. |
| The switch is on, nothing is recorded | `GET /api/hrm/trails/policy` answers `missing`: most often a notice newer than the last wider rules. |

## Jobs
`hrm.trail_sessions_close` (daily 03:05) writes down the end of sessions without a check-out. `hrm.trail_purge` (daily 03:15) clears positions past their last day and drops empty months. Their logs hold counts only.
