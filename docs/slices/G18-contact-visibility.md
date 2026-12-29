# G18 Phone and e-mail, private and work: each with its own setting per role
Status: **APPROVED in substance** by the product owner on 2026-12-28 ("Build it in Release 1"). The recommendations below stand (CR-083); the coordinator plans the part and gives the slice, CR and R numbers.
Release: 1.        Class: **B** (field security, personal data, shipped roles).        Model: **Opus, high effort**; a fresh Opus review before the merge.
Requirements: FR-ADM-ROL-07, FR-KRN-IAM-13, GHR-02. Closes R-612.
Builds on: S1.06 (field rules), S1.13b (the Field security page), R-534 (what the shipped roles see), S1.84a and S1.84b (a row is judged by the roles that cover it; nobody opens for others what is closed to them), S1.71a (work phone and work e-mail).
Size: medium. Depends on G1 only for the order of changes in the HR `baseline-roles.json`; it should start after G1 is merged.

## Goal (plain language)
On Administration, Field security, an administrator sets for each role apart: private phone, private e-mail, work phone, work e-mail, other contacts. Each can be hidden, masked, read-only or editable. What is set holds everywhere the program shows a contact.

## Now
`hrm.person_contacts` holds one row per contact with a `kind` (`mobile`, `phone`, `phone_work`, `email_personal`, `email_work`, `other`) and one field `value`. A field rule names `value`, so one setting covers all kinds.

## Build
1. **Five fields of field security** on the resource `hrm.person_contacts`, class `personal`: `private_phone` (kinds `mobile`, `phone`), `private_email` (`email_personal`), `work_phone` (`phone_work`), `work_email` (`email_work`), `other_contact` (`other`). They are made by hand and listed in `HrmFieldResources.HandWritten`. No column, no table, no migration of the contacts.
2. **One rule for a row**, a pure function used by every reader: a role's rule for the kind's own field decides; without one its rule for `value` decides; without that its rule for the class, as today. It is worked out **per role before the roles are merged**. So every rule a customer has made keeps its effect until somebody sets a kind.
3. **An unknown kind** (added later) falls under `other_contact`. A test fails when a kind of the data design has no field.
4. **Every reader asks that function, row by row.** Known today:
   - the person's page and its writes: `People/PersonService.Sections.cs` (add, change, delete), `People/PersonService.cs`, `web/apps/web/src/modules/hr/employee-sections.tsx`;
   - the generated list, record and export: `PersonContactEndpoints.g.cs`. The generator needs a key for "the field that rules this column depends on another column", or the generated API of this table is closed and a hand-written reader takes its place. Recommended: the generator key, because the export goes the same way;
   - the manager's team day: `SelfService/TeamDayService.cs`;
   - the staff directory: `Relations/Engagement/EngagementService.cs`;
   - an approval of a contact change (`SelfService/ChangeApplier.cs`, document type `hrm.change_request`), the history of a person and the change log;
   - the merge of two persons (`People/PersonMerger.cs`): check first what its comparison shows of contacts.
   The person's own page and the privacy tools stay as they are: they show a person their own data.
5. **Writing follows reading**: a kind that is not editable for the role is neither offered nor accepted; changing the kind of a contact needs the right to edit both kinds. A change that leaves the value out keeps it.
6. **The page** shows the five fields with names in English and Urdu, in the place of the one field; a rule for `value` that a customer has made is shown as "all contacts" and can be taken away. The preview shows them for the chosen role.
7. **Start values of the shipped roles** (recommended): HR sees and edits all kinds and a person their own; every other shipped role that reads contacts gets the work kinds only (the recommendation of R-612). For customers who exist already: a shipped role nobody has edited gets the new start values with `migrate`, an edited one is left alone and named (`REVIEW role`), as for permissions. Read first how `AccessSetup` treats field rules of an existing role; this step may be new there.
8. **The access log** names the kinds that were shown, not only `value`.

## Acceptance
- For each of the five fields and each of the four levels: the person's page, the generated list and record, the export, the team day and the directory answer alike (one table-driven test).
- A role with a rule for `value` only behaves exactly as before the change.
- Two roles of one person, one of them covering only their own record, do not open anything for other people.
- An administrator cannot open a kind that is closed to themselves (`SelfGrantTests`).
- A masked e-mail or phone is not shown as a link and does not count as shown.
- `BaselineMaskingTests` holds the start values; an edited role is untouched and named by `migrate`.
- Web tests of the page and the contact section in both languages; the tenant-isolation suite stays green.

## Not in this part
- Rules for single people, or for a value inside a kind.
- Salary and other details: they have settings of their own already.
