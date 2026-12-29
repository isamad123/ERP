# Field journeys: a guide for HR (S1.81a, CR-199 Part A)

A field journey is the list of stops of one person's day: phone check-ins and check-outs, and the task steps that took a position. It is not a line and nothing is recorded between stops.
It uses what the phone already records (S1.64, S1.67); no new permission is asked on the phone.

## Before the first assignment
1. Publish a new location notice (`/time/location-notices`) that says who may be put on field journeys, who sees them and for how long positions are kept. The product does not check the text.
2. Complete the row `field_journey` of the purpose register (`/time/location-purposes`, "Add suggested rows") with your counsel.
3. Decide how many people one person alone may assign: setting "Field journeys: people assigned without a second person" (`hrm.att.journey_approval_above`). While it is not set, every assignment waits for a second person.
   Everybody the same person has assigned counts together, in all their running and planned assignments, each person once; "Check who this covers" shows the sum.
   Changing it needs a second administrator.

## Assigning people (`/time/journeys`, tab "Who has journeys"; permission `hrm.field_journeys.manage`)
- Name employees (up to 500), a rule with at least one condition, or a unit. "Everyone" is refused.
- The first day is tomorrow at the earliest, so an assignment never opens up a day already lived. "End after today" stops it from tomorrow. A change is a new version from tomorrow; old versions stay for the record.
- You cannot assign yourself, or change, end or approve an assignment that covers you. If a rule or unit later comes to include the person who made or approved it, that person is not covered.
- A second person decides in `/approvals`. Approved after its first day has come, it starts the next day.
- People who join the unit or come to match the rule later are covered from that day. If one person made the assignment alone and it now names more people than one person may assign, those it named at first stay covered, the others
  wait, and the software asks a second person by itself, once. The list says how many wait. After a refusal, save the assignment again to ask anew. An assignment a second person approved goes on taking people in without a new approval.
- Who is covered is written down soon after each day begins (background job "Field journeys: record of the day", every 15 minutes). Correcting somebody's details later, or entering a transfer with an earlier date, never opens or
  closes a day that is over. If the background worker is down for a whole day, a rule or a unit covers nobody on that day; named employees are not affected.
- Each person is told in the app and on the web on the day their field journeys start, change or end. The notice names the day and nothing else. Tell people yourself beforehand: the notice does not replace your location notice.
- The person who approves a rule reads its conditions in words. Somebody the assignment covers neither approves nor rejects it: keep the permission with at least two people who are not covered.

## Who sees what
| Who | Sees |
|---|---|
| The person | their own day with their own positions (the app screen comes later; the address is ready) |
| Line manager | the direct team: time, site, task, inside or outside; never a position or distance |
| HR with `hrm.location_evidence.read` | also a map cell or the exact position, after accepting the rules of use and, when asked, giving the reason |
| Everybody else, support included | nothing |

Every look at another person's journey is in the access log (`hrm.location_evidence`, view scope ending `view=journey`), also when it showed no stop.
Positions are cleared after `hrm.att.evidence_retention_months`; the stops and their results stay.
