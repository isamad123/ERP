# G15 Recruitment: the hire from an offer, jobs for own people, templates and the careers page (CR-245, Release 1)

Class: **B** (pay, candidate data, the public careers page). Model: **Opus 5.6 or newer, high effort**; a fresh Opus review before the merge. Rulings R-3528 to R-3537. Generator slice code `S1.115` (new columns only, additive).
Status: APPROVED by the standing ruling (CR-083); who records the pay is ruled by the product owner (R-3466).
Lines of `docs/release/release-1-gaps.md`: step 1 A26, A27, B122; step 2 B48, B49, B50, B51, B121, B125, B126, B127, B128.
Requirements: FR-HRM-REC-01, -02, -03, -04, -05, -10, -11, -15, FR-HRM-MOB-110, -111, FR-HRM-PAY-04, FR-XM-28, FR-XM-32, GHR-06.

## Build, step 1: hire from an offer, jobs for own people
1. **HR chooses the structure by its name (A26; R-3466, R-3528).** The answer of the hire preview (`GET /api/hrm/recruitment/offers/{id}/hire`) brings the active salary structures of the company: id, code, name and whether the pay items of the offer fit into it. No component, no amount, no new right.
   A structure that does not fit is refused **before** anybody is hired, with the reason. When none fits the page says so and who can help.
2. **The pay of the offer is a request (A26; R-3466, R-3528).** `ICompensationService.RequestAsync` takes the arrangement of an accepted offer from a person who may not give salaries and always holds it for a second person (the same kind `hrm.compensation.change`, the same checks, the same approver: a payroll manager).
   Only the recruitment module calls it, after its own right, for the employment it has just hired, with the lines of the approved offer; nothing about pay comes from the page but the structure and the reason. Rejected, it can be asked again with another structure.
3. **The hire uses the ordinary hire page (B122; R-3529).** `/people/employees/new?offer=<id>`: the six steps of the hire, filled in from the candidate and the offer; line manager, pay group, employee number, birth date, father's name, identity number, contacts and address are there;
   a step "Pay" for the structure stands before the bank step. Education and experience are proposed line by line with a tick each. What is not confirmed is not saved.
4. **An own employee who accepts an offer (FR-XM-28; R-3531)** is not hired a second time: the page records the move on the employment the person has.
5. **Who sees a job (A27; R-3530).** A draft says for whom it is: careers page, own people, or own people first and the careers page from a day on. New column `hrm.job_postings.public_from`. The day can be moved while it has not come; a job is never taken back from the public.

## Build, step 2
6. **Hiring request (B51, B121; R-3535):** position, grade, place, kind of job and the day the person is needed, on the new and the change form; the check counts people who start later, each person once, and does not count a place twice when the hire of that request was made.
7. **Templates (B48, B49; R-3533):** a tab "Texts" in the set-up of recruitment for job adverts and offers, English and Urdu; choosing one for an advert and for an offer; the text of an advert is typed without web signs; the company's own fields of a job; the language of an offer; pay items chosen by name.
8. **Careers page (B50; R-3536):** an introduction and the order and grouping of jobs, set by the company; place and kind of job come from the request.
9. **Small ones:** an answer that needs a look is chosen, not typed (B125); a message to a rejected candidate that can be switched off and never says the reason (B126; R-3534); education, experience and skills for the recruiter (B127); closing days end with the company's own day (B128; R-3532).

## Rulings (recommendations, CR-083)
- **R-3528 The pay of an offer.** Whoever holds payroll's own rights hires as before. Whoever does not, sends the request, **whatever the setting `hrm.pay.change_approval` says**: the setting frees payroll from a second person, not HR from payroll. A payroll manager decides and sees the amounts; HR sees that it waits, was given or was refused.
  Nobody asks for or approves their own pay. A structure's name is not salary data; its parts stay closed to HR.
- **R-3529 No draft is kept of a hire from an offer.** The form is filled from the offer again each time, so nothing of a candidate stays outside the reach of an erasure.
- **R-3530 Own people first.** From its public day on a job is on the careers page and stays on the list of own people. The day is a day of the company's own calendar and lies before the closing day. Once public, a job stays public until it closes.
- **R-3531 An internal move** is an employment event (transfer or promotion, chosen by HR) from the day of the offer with the department, title and grade of the request; its approval follows the rules of employment changes. The pay goes the way of R-3528 as a raise or a new arrangement, and takes effect only together with the event (R-3572). An employee who applied on the careers page is named by HR (R-3576).
- **R-3532 Days.** A closing day and the last day of an offer end at midnight in the company's own time zone (`org.time_zone`). The server works them out from the day; pages and e-mails show the day it answers. Moments stored before stay as they are and are shown in the same zone.
- **R-3533 Whose templates.** Whoever may set up pipelines (`hrm.pipelines.manage`) for all companies writes the texts, because the lists belong to the whole customer. An advert text passes the existing sanitiser when it is saved, when it is taken into an advert and when it is shown. An offer text is plain text with the five words in braces.
  An offer needs a text in its own language; a template says which languages it has.
- **R-3534 The rejection message** goes once, when a person or a rule rejects an application, and never for an application the candidate withdrew. Setting `hrm.rec.rejection_message`, on at the start. The text is a notification text the customer can change.
- **R-3535 The staffing check** counts whoever holds a place today or starts later, each person once; a request keeps places only for the people it still seeks.
- **R-3536 The careers page** takes an introduction in both languages and one choice of grouping (none, department, place). No free page builder.
- **Repairs after the review** (`docs/reviews/G15-review.md`): R-3572 to R-3580 in the register.
- **R-3537 Not built:** a PDF of the offer and a certified signature (R-1172, R-2308), direct connections to job boards (Release 1.3).

## Acceptance
Every repair has a test that fails without it and names its requirement. The hire is tried with the ready-made roles one by one: recruiter, HR administrator, payroll manager, each a different person, on the server and in the browser. The isolation suite covers every new address. English and Urdu for every text.

## Tests
Server: `Recruitment/{OfferHireRoleTests,PostingAudienceTests,RecruitmentFormsTests}.cs`, `RecruitmentUnitTests`, isolation cases of the new addresses. Web: `employee-hire-offer.test.tsx`, `recruitment-forms.test.tsx`, `recruitment.test.tsx`. Browser: `e2e/offer-hire.spec.ts` (two scenarios, only shipped roles).
Handoff `docs/handoff/2026-12-29-G15.md`.
