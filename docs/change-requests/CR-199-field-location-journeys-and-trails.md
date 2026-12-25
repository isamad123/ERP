# CR-199: Field journeys (stops) and opt-in work-time trails

Status: **APPROVED by the product owner on 2026-12-24 (R-1910 to R-1914). Build may start; nothing merges before Release 1.1 ships.**
Release: 1.2 (add-on licence key `hrm.field_trails` for Part B; Part A is inside `hrm.core`/`hrm.tasks`).
Class: B (location data, privacy, a changed published rule). Fresh Opus review before merge.
Raised: 2026-12-24 by the coordinator at the product owner's request. Reserved numbers: CR-199, R-1910 to R-1939.

## 1. What the product owner asked for
1. **Part A, field journey of stops:** for chosen field staff, the position at each task event (arrive, start, submit, complete) and at attendance check-in and check-out, shown as a daily list and on a map. A set of stops, not a line. Each stop judged against its site.
2. **Part B, work-time trail:** an opt-in line of positions recorded between check-in and check-out only, for people on a field-duty assignment.
3. **Both:** an authorised person switches each on **for named employees or groups only**, as needed. Off for everybody else.

## 2. Decisions this changes (why consent is needed)
- CLAUDE.md "Location data: event-based capture only, never continuous tracking by default". Part B is continuous capture inside a window. It stays **off by default**, and only a company that licenses and switches it on gets it. The product owner's ruling is recorded as R-1910 if consent is given.
- R-1015 (no background location, permission blocked and build-checked). Part B needs Android's foreground-service location. This is a **named exception for Part B only**, limited to a visible foreground service that runs only while a trail session is open. Part A keeps today's foreground-only single fix.
- S1.64c "one point per person, day and site, never a trail" stays true for the existing map. A trail is a separate view with its own permission.

## 3. Part A, field journey of stops (small, on top of S1.64 and S1.67)
**Enabling (the authorised person):**
- A "Field journey" assignment, created by HR with `hrm.field_journeys.manage`, names **employees, a group (S1.23 rule), or a unit**, from a date, to an end date. Nobody outside an assignment gets stops recorded beyond what attendance location policy already does.
- Assignments are versioned and never deleted. Ending one takes effect from the next day at the earliest, as for sites.
- Nobody assigns themselves. Assigning more than N people at once (company setting, no default) needs a second person's approval (maker-checker).
**What is recorded:** the S1.64b punch positions and S1.67 task-event positions already captured; no new capture on the phone. New is only the **per-person day journey**: stops in time order with the verdict (inside, outside, accuracy too poor), the site, the task and the time. Gaps between stops are not drawn as a line.
**Who sees it:** the person (own); the line manager (direct team, verdict and time, no exact position); HR with `hrm.location_evidence.read` (grid or exact, acceptable-use acknowledgement and purpose, every view logged). Same rules as S1.64c. At most 31 days and 5,000 stops per view.
**Retention:** the existing `hrm.att.evidence_retention_months`; the position is cleared at the end, the verdict stays.
**Web:** a "Journeys" page (`/time/journeys`): pick an employee in scope and a day, see the ordered list and the map (plain grid unless the company set tile source).
**Phone:** the person sees their own journey for the day. No new permission prompt.

## 4. Part B, work-time trail (new, opt-in)
**Licence and switches (all off by default):**
1. Licence add-on `hrm.field_trails` (D-24 key).
2. Company setting `hrm.trail.enabled` (off). Turning it on is a held change approved by a second administrator.
3. Policy parameters, no defaults: sample interval in minutes, minimum movement in metres, accuracy ceiling, maximum points per day, maximum trail minutes per day, retention days.
4. A **trail assignment** (`hrm.trail_assignments`), made by an authorised person (`hrm.trails.assign`, a different permission from viewing), for **named employees, a group (S1.23 rule) or a unit**, with start and end dates and a reason. Held for a second person when it covers more than N people or any person on a company-defined protected list. Nobody assigns themselves. Ending is immediate; starting is from the next working day at the earliest.
5. The person's **consent**: a separate versioned notice (`hrm.trail_notices`) says what is collected, when, who sees it, how long it is kept. Who sees it, role by role, is written by the product from the rules in force, in English and Urdu (R-1949). Tracking never starts before the person accepted the current version. Declining does not remove the person from the assignment but means no trail is recorded; the manager sees "declined", and the person is not penalised in any system rule (HR handles it as policy).
**When it runs:** a trail session opens at the person's check-in and closes at check-out. It also closes at the shift's end plus a company grace period, at sign-out, remote wipe, device block, permission removed, or when the assignment ends. It cannot run outside a session. Off-duty, breaks marked by the policy, weekly off and leave never run.
**Phone behaviour:**
- Android foreground service with a persistent notification "Work trail on" and an on-screen indicator in the app; Stop is not offered (the person ends it by checking out), but **"Pause for personal reasons"** is offered if the company's policy allows it, logged as a gap with no reason shown to the manager.
- Points are sampled by the interval and movement settings, kept in the encrypted store, uploaded in batches with the S1.61b receipt rules, and judged by the server. Gaps (no signal, permission off, battery saver, mock location, device off) are recorded as gaps, never filled in.
- The phone draws no distance or route itself; the server decides. Mock-location and rooted signals are recorded as a flag, not blocked.
- Battery guard: the service lowers its rate or pauses below a company-set battery level, shown as a gap.
**Server:** tables `hrm.trail_assignments`, `hrm.trail_notices`, `hrm.trail_acknowledgements`, `hrm.trail_sessions`, `hrm.trail_points` (positions sealed with the customer's key; append-only except the purge; monthly partitions). Pure rules in the application layer; ingestion only through a mobile command `hrm.trail.points` (receipt, idempotent); points outside a session or from a person without an assignment and acceptance are refused and counted. No database geospatial extension (D-36); containment in the application.
**Who sees it:**
- The person: their own trail for kept days, with the sampling facts.
- **Supervisors (changed by the product owner on 2026-12-25, R-1949): what the company's trail rules show their role**, only with `hrm.trails.read_team`, at most 7 days per view, never in an export. The rules hold one line per role: direct reports or everybody below; when recording ran, the route, the time at each place. The line manager starts with all three for direct reports, so **the direct manager can see where the person was and when**; every other role starts with nothing. The notice says so in English and Urdu. Places are rounded to about 11 m. (Before: "only direct reports, only as a line on the map and a time list"; the review of S1.81b showed that the line and the list together already gave the time at each place.)
- HR: `hrm.trails.read` (hr_admin only, not the masked R-534 roles), needs the acceptable-use acknowledgement and a purpose, one person and one day per view. **Every view is access-logged** (who, whom, day, purpose).
- Executives, support, finance: never. Support grants never reach trail routes. Exports of trails are held (second person), watermarked, and limited to a named case.
- No bulk "everyone on the map live" view. **No live tracking**: data shown is at least a company-set delay (default 15 minutes) behind, and never during an open session unless the policy `liveView` is on (off, and not in this CR).
**Retention and erasure:** the company sets days (maximum 90 by product rule, raising it is a CR). A purge job clears positions after that, keeping the session facts (times, point count, gap count). An erasure request, separation and legal hold follow the S1.53a rules. The person's data copy includes their own trail.
**Privacy and legal:** a data-protection impact assessment template (`location_dpia`, extended), the threat model `docs/security/field-trails-threat-model.md`, and counsel's written view before first customer go-live (R-1754 family). The product ships off; the customer is the data controller and chooses to enable.
**Not included:** off-duty tracking; live tracking; geofence alerts when leaving a site; speed or driving analysis; productivity scoring from trails; any trail-based pay or discipline rule (an architecture test forbids payroll and relations modules reading trail tables); address search.

## 5. Safeguards ("fool-proof" list)
1. Three keys must all be on before one phone records a point: licence, company switch, person's assignment plus accepted notice. Any one off means no recording and the server refuses points.
2. Server re-checks every batch against the assignment, session window and notice version; the phone is never trusted for authority.
3. Nobody assigns themselves, nobody approves their own assignment, large or protected assignments need a second person (FR-XM-32 style).
4. Every assignment, change, view and export is audited; viewing a trail is access-logged with a purpose.
5. Changing the notice text requires re-consent; a person who withdraws consent stops recording at once, and past points follow the retention rule.
6. Time windows are enforced by the server's injected clock and the company calendar; a session that never closed is closed by a daily job and flagged.
7. Retention purge has an upper bound the customer cannot exceed.
8. Test copies and sandboxes clear trail tables (masking profile); the portable export and privacy categories list them (fail-closed lists).
9. Tenant-isolation test for every endpoint; a log-capture test proves no position reaches a log, error or event payload.
10. Android store: foreground-service location declaration prepared with the privacy policy text before the store build; if Google refuses, Part B is released only for the private distribution.

## 6. Size and order (estimate)
- A1 journey assignments, server and journeys page (Sonnet, class B review of the privacy views): 1 part.
- B1 trail server: assignments, notice, sessions, ingestion, purge, views, privacy lists, tests (Opus high, class B): 2 parts.
- B2 phone: foreground-service native module, sampling, encrypted batches, indicator, own trail view (Opus high, class B). The app size is at the 3.3 MB ceiling after the redesign, so B2 needs the size decision first.
- B3 web screens: assignments, notice, trail viewer (Sonnet).
- Fresh Opus reviews for B1 and B2 and the privacy-bearing view of A1.
- Order: A1, B1, B3, B2. Nothing merges before 1.1 ships.

## 7. Open points for the product owner
1. Consent to the scope above (Part A and Part B as written).
2. Retention maximum 90 days: agree?
3. Is "Pause for personal reasons" allowed by default, or only if a company turns it on?
4. May a company allow trails for people outside field duty, or strictly field-duty assignments?
5. Counsel's view is needed before the first customer enables Part B: who is responsible?

## 8. Product owner's answers (2026-12-24, given directly) and how they are built (R-1910 to R-1914)
- **R-1910, scope:** Part A and Part B agreed as written.
- **R-1911, retention configurable:** the company sets the trail retention in days (no built-in default; a value must be set before Part B can be switched on). There is no fixed product maximum; a value above 365 days is a held change for a second administrator, and the access log records every change. This replaces the 90-day maximum in section 4.
- **R-1912, pause configurable:** "Pause for personal reasons" is a policy parameter (off unless set), changed only by holders of `hrm.trails.configure` (an authorised user in the organisation), with the allowed pauses per day and maximum minutes also set there. Each pause is logged as a gap; its reason is never shown to a manager.
- **R-1913, any employee:** trail assignments are not limited to field-duty assignments; any employee, group or unit a company picks may be assigned. The three-keys, second-person, consent and notice rules are unchanged.
- **R-1914, counsel by HR:** HR obtains the legal view manually, outside the product. Safeguard (coordinator's recommendation, pre-approved by CR-083): switching Part B on needs HR to record, in the setting, who confirmed the legal review and the date (text and date only, never a document; the product does not check it).
- **R-1949, who sees what (2026-12-25):** "Yes, line manager can see. But I want that this should be configurable that which supervisory role can see which thing." Built as one line per role in the versioned trail rules; showing more waits for a second person and asks the employees again; the limits of section 4 (no live view, the delay, 7 days, logging, no executives, payroll, finance, auditors or support) are not part of the setting. Section 4 above is changed to match.
