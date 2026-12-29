# Handoff: G11, field task pages (CR-234, R-3290 to R-3298)

**Done:** A15 (assignment page no longer fails; shift-hours warning), B67 (start date, business activity, place), B68 (company fields), B71 (waited-for tasks), B69 (month grouping, reviewer names), B70 (repeating tasks; templates for every task maker; template evidence rules).

**Watch out:**
- Migration `V202612241504__hrm__design_s1_67a_r1.sql` (named in `migration_date_1_2_slices`).
- Screens that show company task fields need `WithEngine` (tasks-parts): without it they fail.
- A draft changed without naming its template keeps the template and its evidence rules.
- Repeating tasks: `hrm.task_recurrence` (hourly) queues `hrm.task_recurrence_run` as the rule's owner.

**Open:** the web allowance `field-tasks` (R-3298). Project on a task waits for Finance (R-3293). No phone screens. Urdu texts not yet reviewed by a native speaker.

**Evidence (local):** build 0 warnings; unit 2883/2883; architecture 99/99; web unit 2294/2294, lint, types; tenant isolation of the field-task routes 50/50 plus the recurrence and activity routes 5/5; integration namespaces Tasks, PortableExports, Environments, Privacy, ExportCentre, Generated, Jobs, Access, Notifications 355/356 (the one failure, a sandbox retire case that this part does not touch, passed when run alone); browser `field-tasks` passed; licence, Urdu, shard and endpoint-page checks pass. Not run here: the full isolation suite, the other integration namespaces, gitleaks (CI does).

**Web check fails until R-3298 is ruled:** `field-tasks` measures 52.2 KB against 49.
