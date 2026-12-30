# Gap part G16: set-up, planning and saved reports

Model: Sonnet, high effort (class C).
Change request CR-260; rulings R-3847 to R-3856. Lines B83, B84, B64, B13, B14 of `docs/release/release-1-gaps.md`; plan `release-1-gaps-parts.md` section G16 (approved, R-3260, CR-083).
Requirements: FR-ADM-ONB-03, FR-KRN-MET-01/02, FR-HRM-RPT-03, FR-HRM-POS-05, FR-HRM-WFP-01.

## Build

### B83 readiness list of HR and payroll
1. Items in HR's `setup-tasks.json`, each with a read-only check in HR against real records, per company, and a link to its page (R-3847):
   - required: pay group; pay calendar (every active pay group has a period that has not ended); salary structure; approvers (every role step of an active HR approval route is held by somebody); a second person for the payroll run; leave types with a leave policy in force.
   - optional: shifts; attendance policy; probation policy; notice period policy.
2. A manifest item may name a licence feature; an item of an unlicensed feature is not listed (payroll items need `hrm.payroll`).
3. Go-live is unchanged: open required items ask a reason. A recorded go-live stays recorded: payroll of companies already live is not touched.
4. An item whose check is not registered stays open with "not available" (existing mechanism).

### B84 compulsory own fields
1. A compulsory field is demanded only where it can be typed (R-3848): not from a phone session, not in the worker (imports, jobs, repeating tasks), not on an update that sends no own fields, not in the restructure's own position writes.
2. Web: the hire page (person and employment fields, also from an offer), rehire, the employee's page (show and change employment fields: `PUT /api/hrm/employments/{id}/custom`, right `hrm.employments.create` with the record scope and the field rules), leave request (apply, change, show). Field tasks and job postings already show them: confirm.
3. The page for own fields says where a compulsory field is asked.
4. Phone: no change (R-3849).

### B64 saved views of the HR reports
On the report pages: list, open, change (name, columns, sort, the filters on screen) and remove (R-3850). Web only, over `/api/cfg/saved-views`.

### B13 reorganisation
Several steps typed in ordinary fields (positions, units and people chosen, not typed), kept in order, changed and removed before sending; the effect as readable lists with names (R-3851). Web over the existing endpoints. The approval still fixes who is moved (R-1350).

### B14 headcount plan line and vacancy request
A picker of the company's vacancy requests on each line; the server accepts only a request of the plan's company (R-3852).

## Overlap with G3
G3 changes the hire and change pages. This part adds only the own-field sections there (`employee-hire*`, `employee-moves`, `employee-profile`).

## Tests
Integration: readiness items and go-live, own fields by way in, headcount link, isolation of the new address. Web: each page with real server answers (R-3441). Browser: the files of set-up, reports, positions and payroll go-live.

## Rulings
- **R-3847** Required: what payroll or a leave request cannot work without. Optional: everything a company may leave out. Statutory rules are not listed (no claim of compliance; the pay run already stops an employee without a rule it needs).
- **R-3848** "Cannot be typed" is decided by the way in, on the server, never by what the request says. An API client and a browser are asked. Required stays enforced where the web page sends the fields.
- **R-3849** For the phone to ask own fields it would need: the field definitions read, a form section per type, and the values sent with a leave request. Not built (the phone may not grow).
- **R-3850** A report's saved sort orders the rows of the page shown (the reports are paged by the server and take no sort); the page says so when there are more pages.
- **R-3851** Own values of a split position are not copied (a unique field would refuse the copy); they are asked when the position is next changed.
- **R-3852** An existing link is kept even when the request was cancelled later; the list offers requests that are not rejected or cancelled.
