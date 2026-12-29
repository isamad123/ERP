# Setting up salaries (S1.86)

For payroll staff and whoever helps a new customer. Everything here is done on the screen; no programmer is needed.

## Before you start
- The company, its unit types and units, the pay group and its pay periods exist (Organization structure; Payroll, Pay groups and Payroll calendar).
- **Every employee who is to be paid is in a pay group. Payroll pays nobody without one, and the pages say so wherever it is missing.** HR chooses it in the hire form (step Employment) or in the file "Import employees" (column `pay_group`, the
  code). For somebody already employed: the employee's page, Timeline, "Change", kind "Transfer within the company", reason "Business need", field "Pay group", from a day in the first month to be paid. For many people at once: Employees, "Pay group for many": choose the group, everybody without one or one unit, and the first day of the first month to be paid; check the names, send it, let a second HR administrator approve, then choose "Apply the change". If the page says that payroll of another pay group already covers the day, choose the first possible day it names. If somebody could not be changed back because a payroll is running, finish that payroll (a regular payroll cannot be cancelled) and choose "Change everybody back" again. The change back can only start after the last month the present pay group has paid; the page says so and names the first possible day. A transfer to a sister company and a rehire start without a pay group; choose one of the new company.
  Moving somebody out of a group waits until that group's open payroll is finished.
- **One person enters and another approves.** The Payroll Officer enters salaries and one-time inputs; the Payroll Manager approves them under Approvals, "Approvals of changes". Nobody approves their own entry, and nobody gives or approves
  their own salary (R-3415). What a payroll manager enters, a second payroll manager approves; so a company in which payroll managers enter pay needs two of them. This holds while the setting `hrm.pay.change_approval` is on (as shipped). Where a company switched it off,
  what the Payroll Officer or a manager enters is in force at once; the upgrade names such companies ("REVIEW setting", R-3611).
- HR Admin sees no salary. This is how the roles are shipped (R-2418, amended by R-3415). A customer whose officer should only read again makes a copy of the role with the three pay fields read only.

## Order of work
1. **Payroll, Pay components.** Make one component for each line of the payslip. Then add its first version: from which day, how it is calculated, and what happens when somebody works part of a period. "Payroll cannot use this component yet"
   disappears once a version applies.
2. **Payroll, Salary structures.** Make a structure, then "Change the components": the whole list from a date, in order. A component that uses another one comes after it. The page says that the change waits. The second payroll manager approves it
   under Approvals, "Approvals of changes".
3. **The employee's page, Salary tab:** "Give a salary". Choose the structure, the day and the reason, and fill in the values. An empty optional value means the structure's default. A payroll manager sees the amounts and approves; when a payroll manager gave the salary, it is another one.
   Right after a hire the same form is offered to a person who may give salaries; "Later" leaves it for the tab.
4. **Payroll, One-time pay inputs:** a bonus, an adjustment or a deduction for one period. The component must allow one-time amounts, or be "Entered for each period". An input, an amount or units, waits for a payroll manager; the page says how many requests of the period
   wait, and the inputs are in the list once they are approved. You take back your own request with "Take back" while nobody has decided it. An approved input is cancelled at once by a payroll manager; when somebody else asks, the cancellation
   waits in the same way, and no calculation takes the input meanwhile. **A run is not locked while something of its people waits** (R-3612): "Readiness" and the flags of the run name it, and the lock says how many employees are concerned. The run stays approved. Rejected
   or taken back, it can be locked; approved after the calculation, the lock sends the run back to be calculated with fresh data.
5. **Payroll, Payroll runs:** start the run and calculate. The page offers every period that is not closed; the first period of a new pay group shows as "Not opened" on the calendar and can be paid all the same. If the run says that nobody is in it, put employees into the pay group and recalculate with fresh data. The calculation locks the attendance and leave of the month. If days are not processed or exceptions are open, the page says how many and asks for a reason; the reason stays with the lock (**Time, Attendance periods**).

## Changing a salary
"Change the salary" makes a new salary from a day; the earlier one stays as it was. The day must be later than the start of the latest one. For a day in a month that was already paid, payroll works out the difference and brings it into a later run.
While a change waits for the second payroll manager, no other change of the same salary or structure is offered.

**A month that was locked before the employee was in it is not paid later.** Payroll works out differences only for people who had a payslip in the locked run. Somebody hired after the lock, with a joining day in the locked month, gets nothing for
that month from their salary: the form warns, and the validation of every later payroll run names the employee and the month under Flags. Pay that month with a one-time input in the next open period, then accept the warning with the
reason; it is asked again until that run is locked (R-2421, R-2547).

## One-time inputs from a file
"Import from a file" on the inputs page opens the import centre at the right type (Payroll Manager may do this; the rows wait for another payroll manager like inputs typed on the page, in requests of at most 100 rows; HR Admin imports employees the same way, and neither sees the other's files). Columns:

| Column | What it is |
| --- | --- |
| `company` | Company code |
| `employee_no` | Employee number |
| `pay_group` | Pay group code |
| `period_start` | First day of the pay period, `2027-07-01` |
| `component` | Pay component code |
| `amount` or `units` | An amount, or a number of units paid at the rate in the employee's salary |

Give an amount or units, not both. Write numbers as `1250.50`. Whole groups are understood (`1,250` or `1,50,000`), but a number that can be read in two ways (`12,50`), or with more than four decimals, is refused.

The check run stores nothing and says in words what is wrong with every bad row, on the page and in the problem file. In the problem file of somebody else's import you see only the rows of employees whose salary amounts you may read. **The same file imported twice makes every input twice:** look at the list first. An import cannot be rolled back; a wrong input is cancelled on the page while no run has used it.

## Who looked
Every read of an employee's salary that showed an amount is in the access log (`hrm.compensation_assignments`, action `view`), and so is every reading of the problem file of an import of inputs (`hrm.pay_inputs`, action `export`).
