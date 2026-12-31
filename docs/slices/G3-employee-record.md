# Slice G3: the employee record

Model: Sonnet 5.6, medium effort. Class C. Change request CR-259; rulings R-3837 to R-3846. Plan: `docs/slices/release-1-gaps-parts.md` section G3 and lines A2, B7, B16, B3, B11, B2, B15, B17, B141, B144 of `docs/release/release-1-gaps.md` (approved: R-3260, CR-083). Depends on G2 (pickers, merged).

## Build

In this order.

1. **A2 place of work, cost split and expected end date** (FR-HRM-EMP-02). Hire, change, correction, transfer and rehire pages offer the place of work (`org.locations`, when the role reads it) and the cost split; the hire, rehire and transfer pages offer the expected end date; on the change page it is part of a data correction, as the server has it. The import `hrm.employees` takes `location`, `cost_centre` and `expected_end_date`. The transfer request gains `expectedEndDate`.
2. **B7 contract end** (FR-HRM-EMP-09). Saving or renewing the newest contract records the employment's expected end date through an employment change (R-3837).
3. **B141 position and grade at the hire** (FR-HRM-POS-01). Fields on the hire page; asked for, not forced.
4. **B144** Employment tab and timeline show grade, position, place of work, first day of service, expected end, acting charge and the cost split by name.
5. **B16** a filled detail of a person can be emptied (the server's `clear`).
6. **B3** nationality on the web; domicile as a kind of identity number.
7. **B15** the cost split is seen (item 4) and changed (item 1).
8. **B11** employee photo: shown to who may read it, added by HR, seen in the approval.
9. **B2** the new bulk page offers unit, manager, grade, place of work and position with pickers.
10. **B17** kinds of employee and reasons of employment changes are the customer's option lists; the shipped ones stay.

## Rulings (recommendations, CR-083)

- **R-3837** The newest contract of an employment (latest first day) decides the expected end date. It is written by an ordinary employment change (data correction, reason "contract", effective today or the joining date), so it has its event and follows the company's approval of data corrections. A contract without an end empties the date only when the date is the end of an earlier contract; a date HR typed stays. Somebody who may record contracts but not employment changes saves the contract and is told that the end date was not taken over.
- **R-3838** The cost centre is a share of the cost split with a cost centre reference; there is no list of cost centres until Finance (D-43).
- **R-3839** No place of work is guessed from the position or the branch.
