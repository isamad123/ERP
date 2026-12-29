# G11. Field tasks: what the pages lack (Release 1, group B; CR-234, R-3290 to R-3299)

Model: Sonnet (class C).
Requirements: FR-HRM-TFA-03, -06, -08, -10, -55, -65 (lines A15, B67 to B71 of `docs/release/release-1-gaps.md`).
Ruling: R-3260 (all gaps of groups A and B are built in Release 1).

## Checked in the code before building

All six lines hold. Found beside them, and repaired here because the same pages would lose data:

- Changing a draft on the web empties its start date (B67) and, for a task made from a template, falls back to the type's evidence rules instead of the template's.
- The template dialog sends no evidence rules, so a new version of an imported template drops them (B70).

## Build

1. **A15** (own commit). The page counts the dates the server sends. New advisory warning `outside_shift`: the due time falls outside the assignee's shift on the due day (a working day with shift times; an overnight shift covers past midnight) (R-3290).
2. **B68.** The new and edit pages ask for the company's custom fields of tasks with the shared custom section; the task page shows them.
3. **B71.** The form chooses the tasks a task waits for (same company, at most 20, found by number or title); the task page lists them with their status. The title of one the reader may not open is not shown (R-3291).
4. **B67.** Start date, business activity and place. Business activity is the customer's option list `hrm.task_activities` (shipped empty) and a new column `hrm.tasks.activity_code` (R-3292). The task page shows department, work location and activity. **Project is not built:** it is a Finance dimension value and Finance is not in Release 1 (D-43), so there is nothing to choose from (R-3293).
5. **B69.** `month` is a grouping of the assignment and completion report (month the task was made) and of completion turnaround (month completed), in company days. Review turnaround by reviewer shows the reviewer's name. Naming reviewers needs `hrm.tasks.analytics_individual` (TFA-57); without it the report groups by type (R-3294).
6. **B70.** Everybody who makes tasks can start from a template; the template dialog keeps and edits the evidence rules. Tasks that repeat (R-3295, data design below).

## Data design: tasks that repeat (D-35)

`hrm.task_recurrences` (std, company): `template_code`, `assignees` (json: the same employee, team and department choices as assigning, expanded anew each time), `frequency` (`daily`, `weekly`, `monthly`), `weekdays` (json, weekly), `month_day` (1 to 31; a shorter month takes its last day), `starts_on`, `ends_on`, `due_after_days`, `due_time`, `reviewer_rule` (`line_manager` or `assigner`), `assigned_site_id`, `owner_user_id`, `status` (`active`, `stopped`), `next_on`, `last_error`.

`hrm.task_recurrence_runs` (append-only): `recurrence_id`, `occurrence_on`, `task_id`, `error_key`; unique on recurrence and day, so a day is made once.

Rules (R-3296, R-3297):

- A task is made and assigned **as the person who set the rule up**, through the ordinary create and assign services: their rights, data scope, field rules and numbering apply each time. Nobody else can change their rule; an administrator of task templates of the company can stop it.
- Needs `hrm.tasks.create` and `hrm.tasks.assign`; no new permission.
- The hourly job `hrm.task_recurrence` queues one run as the owner for the latest day that is due. Days missed while nothing ran are not made up.
- A day chosen is made whether or not it is a holiday; "every working day" is weekly with the working weekdays.
- A day that cannot be made (rights gone, person left, template retired) is recorded with the reason, shown on the page and told to the owner; the rule stays active.

## Not in this part

Project (see 4). Phone screens (the phone does not create tasks). A repeat rule without a template; "every second week".
