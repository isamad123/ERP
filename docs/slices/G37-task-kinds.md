# G37. Field tasks: what a task takes from its kind, and names

Model: Sonnet 5.6. Class C, small. Lines B188, B189, B190 of `docs/release/release-1-gaps.md`; FR-HRM-TFA-02, -03, -07, -11, -17, -53 (Release 1). CR-256; R-3730 to R-3739. Plan: `docs/slices/release-1-gaps-parts.md` (G37), approved by R-3260 and CR-083.

## Build

1. **B188, form.** Choosing a kind fills in its steps, its rule for several people and its reviewer. A step the person added or changed stays; a rule or reviewer the person chose stays. A template is applied over its kind.
2. **B188, server (R-3730).** A compulsory step of a kind is one of the kind's steps with `required`, recognised by its title (spaces and capitals do not count). A write that sends its own steps and lacks one, or makes it optional, is refused and the answer names the steps. A write that sends no steps (template, spreadsheet import, repeating rule) gets the missing compulsory steps added, so those ways do not stop working.
3. **B189.** The due date field says it is needed before the task can be given out (a draft may still be saved without it). The page of giving out shows the server's refusal in words, with a way back to the form.
4. **B190 (R-3731).** History, comments, submissions, lists, the task page, the check before assigning and "who sees my task" carry names beside employee numbers. A name is judged person by person by the reader's field rules (`People/PersonNames.cs`); not shown means the number alone. What is shown goes into the access log. Names are added by the reads only, never to the answer of a command (so no phone receipt holds a name). The phone app ignores the added fields.
5. Tests with the server's real answers (`tests/WebAnswers`). English and Urdu.

No table, permission, setting or address is added.
