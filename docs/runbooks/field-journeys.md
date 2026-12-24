# Field journeys: a guide for HR (S1.81a, CR-199 Part A)

A field journey is the list of stops of one person's day: phone check-ins and check-outs, and the task steps that took a position. It is not a line and nothing is recorded between stops.
It uses what the phone already records (S1.64, S1.67); no new permission is asked on the phone.

## Before the first assignment
1. Publish a new location notice (`/time/location-notices`) that says who may be put on field journeys, who sees them and for how long positions are kept. The product does not check the text.
2. Complete the row `field_journey` of the purpose register (`/time/location-purposes`, "Add suggested rows") with your counsel.
3. Decide how many people one person alone may assign: setting "Field journeys: people assigned without a second person" (`hrm.att.journey_approval_above`). While it is not set, every assignment waits for a second person.
   Changing it needs a second administrator.

## Assigning people (`/time/journeys`, tab "Who has journeys"; permission `hrm.field_journeys.manage`)
- Name employees (up to 500), a rule with at least one condition, or a unit. "Everyone" is refused.
- The first day is tomorrow at the earliest, so an assignment never opens up a day already lived. "End after today" stops it from tomorrow. A change is a new version from tomorrow; old versions stay for the record.
- You cannot assign yourself, or change, end or approve an assignment that covers you. If a rule or unit later comes to include the person who made or approved it, that person is not covered.
- A second person decides in `/approvals`. Approved after its first day has come, it starts the next day.
- People who join the unit or come to match the rule later are covered from that day without a new approval. Look at the list now and then.

## Who sees what
| Who | Sees |
|---|---|
| The person | their own day with their own positions (the app screen comes later; the address is ready) |
| Line manager | the direct team: time, site, task, inside or outside; never a position or distance |
| HR with `hrm.location_evidence.read` | also a map cell or the exact position, after accepting the rules of use and, when asked, giving the reason |
| Everybody else, support included | nothing |

Every look at another person's journey is in the access log (`hrm.location_evidence`, view scope ending `view=journey`), also when it showed no stop.
Positions are cleared after `hrm.att.evidence_retention_months`; the stops and their results stay.
