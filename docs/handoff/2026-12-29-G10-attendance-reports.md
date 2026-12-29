# Handoff: G10, attendance pages and reports (CR-248, R-3299, R-3558 to R-3561)

**Done:** A20 (flexible shifts counted late from core hours), B19 (department and site filters, several location exceptions decided at once), B20 (parts of a split shift), B21 (site of a roster day), B22 (approver allows fewer overtime minutes), B63 (overtime report), B66 (a department includes its sections), B107 (reports in words).

**Watch out:** migrations `V202612242426__hrm__design_s1_89c.sql` and `V202612242456__hrm__functions_s1_89c.sql`; additive kernel contract `IWorkflowQueries.AwaitsCallerAsync`; the branch of G11 (#511) also changes generated files and the data dictionary: the second to merge regenerates them. Session X1 changes attendance server rules beside this.

**Open:** Urdu texts not yet reviewed by a native speaker. B167 to B173 are G35's.
