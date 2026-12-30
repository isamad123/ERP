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
   or taken back, it can be locked; approved after the calculation, the lock sends the run back to be calculated with fresh data. The same holds for somebody whose salary is on hold.
   Such a request does not expire after the days set for other approvals: it waits as long as its pay period is open. If the period is closed first, it ends, changes nothing, and the person who sent it gets a notice. Should one end while the period is open, the run is still not locked
   until that person enters it again or takes it back; the page names it.
5. **Payroll, Payroll runs:** start the run and calculate. The page offers every period that is not closed; the first period of a new pay group shows as "Not opened" on the calendar and can be paid all the same. If the run says that nobody is in it, put employees into the pay group and recalculate with fresh data. The calculation locks the attendance and leave of the month. If days are not processed or exceptions are open, the page says how many and asks for a reason; the reason stays with the lock (**Time, Attendance periods**).

## What payroll says when something is missing (G6)
"Validate" on a payroll run looks at the set-up as well as at the amounts. A warning changes no amount and can be accepted with a reason by a payroll manager; a stop has to be put right.

| The run says | What to do |
| --- | --- |
| Approved overtime, or its extra rate, that nothing in the salary pays; a lateness deduction or leave to pay out that nothing takes or pays; unpaid leave or unpaid absent days, but the main pay is paid in full | The hours or days are recorded, but no pay component reads them. In a salary by the hour the overtime hours are paid at the plain rate and only the approved extra rate is missing. Unpaid leave and absence are also right without such a component when the largest pay component follows the days or hours; what counts is the salary of a full month, not amounts entered for this one (piece work, a commission, a bonus) or overtime. Pay that is only entered each month gets no such warning. Give the component a new version whose formula reads the quantity ("Names a formula may use"), or add such a component to the structure, then recalculate with fresh data. |
| Income tax applies, but is not in the salary | The company has a tax rule for this person and their structure has no income tax component. Add it to the structure. |
| A pay part is left out of the tax and nobody said so | The component named has no mark the tax rule knows. Make a new version: tick the mark that adds it to the taxable income, or "Not taxed, on purpose". A misspelt mark is named on the form. |
| A whole month's contribution would be taken in every run (**stops the run**) | The pay group is not monthly, and a contribution scheme takes an amount or a ceiling for a month from a table. Payroll divides no month by itself: how it is done is a question for your payroll and tax professional. Until then pay these people in a monthly pay group. |
| Minimum wage not checked | The table has no amount for the region, the salary is in another currency, or the pay group is not monthly. |
| Unpaid leave taken twice | The pay part gets smaller with the days of leave (its rule for part of a period), and a deduction takes the same days off it again. Keep one of the two: give the deduction or the pay part a new version, recalculate, and look at the payslips of earlier months. |
| Some days of the month have no salary | The salary starts after the first working day, or ends too early. Usually a wrong start date: give a salary from the right day; days before the latest salary are paid with a one-time input. |
| Some days of the month are in no pay group | The person was employed on days that no pay group covers, usually because the pay group was entered from too late a day. No run pays those days. Enter the pay group from the right day (a correction on the employee's page) and recalculate with fresh data, pay the days with a one-time input, or accept it with the reason. Days in another pay group are that group's. |
| The salary structure is not meant for this grade or kind of employee | The structure says for whom it is, and this person is somebody else. Give them the right structure, or change the rule of the structure. |
| In no pay group | People of the company whom no run pays. Give each a pay group. For somebody who is not paid here, "Accept" with the reason: once that run is locked they are not named again, unless they have been in a pay group since. |

Before the calculation the run also says how many **requests of the month still wait for a decision** (overtime, corrections, duty, leave, the waiver of a lateness deduction). Let the managers decide them first: once the month is closed they can no longer change it.

The check list of a pay period and the report "Headcount reconciliation" name people in no pay group too; the check list also names those who are in none on some days.

## Changing a salary
"Change the salary" makes a new salary from a day; the earlier one stays as it was. The day must be later than the start of the latest one. For a day in a month that was already paid, payroll works out the difference and brings it into a later run.
While a change waits for the second payroll manager, no other change of the same salary or structure is offered.

**A month that was locked before the employee was in it is not paid later.** Payroll works out differences only for people who had a payslip in the locked run. Somebody hired after the lock, with a joining day in the locked month, gets nothing for
that month from their salary: the form warns, and the validation of every later payroll run names the employee and the month under Flags. Pay that month with a one-time input in the next open period, then accept the warning with the
reason; it is asked again until that run is locked (R-2421, R-2547).

## Putting something right (G7)
**A salary that was wrong from its first day.** On the Salary tab, "Correct the newest salary". It replaces the newest salary from the same day; the very first salary may also start earlier, but not before the joining day. A second payroll manager approves it. The wrong salary stays in the history, marked "Replaced: was wrong". For months already paid, payroll brings the difference into the next run by itself. A salary that already ended is a record: pay a difference with a one-time input.

**A wrong tax or rate table.** Payroll, Income tax, Statutory tables. "Correct" stands beside a version only while no calculated run reaches its first day.
- *A run was calculated but is not finished:* cancel it first by asking to reopen its attendance (Time, Attendance periods), correct the table, calculate again.
- *A finished payroll may have used it:* it stays. Add a **new version from the first day of the first month not calculated**. If the tax rule reads the table on the first day of the tax year, that new version would only count from the next tax year. Then also add a version of the tax rule from the same day that reads tables on the last day of the pay period ("table date": period end). The tax of the year comes right in the months that are left, because it is worked out for the whole year.
- "Take away" removes a version that should not exist; the one before it goes on. Not for a table of a content pack.

**Pay periods of a wrong year or rhythm.** Payroll calendar, "Take away a year". Possible while every period of the year is still to come and nothing uses them; the page says what does. Afterwards the frequency of the pay group can be changed and the year made again. If the periods are in use, make a new pay group with the right frequency and move the people into it from the first day that is not paid yet.

**Payments of a bonus or correction run that were all taken back.** The run then counts as paid. If it was stuck before the update, open it and choose "Close".

**A pay difference and a company fund.** If a raise for past months stops somebody because their fund does not say how differences count, give the fund's scheme a new version with "in the month it is paid" or "not at all". For EOBI and social security ask your payroll and tax professional first.

**A deduction for lateness of a closed month.** Correct the attendance day (Time, Adjustments), or ask for a waiver on the deductions page. The page says before you send it what comes back: leave on the first day of the next open month, money with the next salary. It makes no difference whether the month was paid already. If the day turns out to have been late after all, correct it again: the leave or money is then taken again, and the page says so first.

**The person has left, or moved to another company of yours.** Leave that moved with the person takes the day given back along, and the person is told. Anything else stays with the old employment: you get a notice, and leave is listed on the tab "Leave at transfer" of the employee page, under what stayed behind. For money, check the open payroll and the final settlement.

**Who overrode a rule?** Payroll reports, tab "Overridden rules": warnings accepted, runs opened again, payslips taken back, tables corrected, with who decided, who asked and why.

**The next pay year.** Payroll is reminded 30 days before the last pay period of a group ends (setting "Reminder to make the next pay periods"), and once more when it has ended. Attendance of days without a pay period has no result; as soon as the periods are made, those days are worked out by themselves.

## Somebody leaves (G24)
**Settle in the middle of a month.** The exit takes effect in the night after the last working day. From then on open the final settlement, calculate it and calculate its payroll run. Attendance and leave of this person are closed up to the last working day; the month of the others goes on. Unfinished days and waiting requests of this person are named first. Later punches of these days are kept and listed under "Punches received after the lock" when the month is closed, but change nothing. A closed day can still be corrected by a request ("Attendance adjustments"), also while the month of the others is open; the approved difference is not paid by itself to somebody who has left: pay it by hand.

**The attendance was wrong.** While the run is not sent for its own approval and not locked: "Cancel the settlement" with "Also open the attendance again". Somebody who may approve settlements and did not work on this one or on its run does it. The page does not offer it once the whole month is locked: then the month itself has to be opened first. It is also refused while a correction of these days waits or was approved. Correct the days, then open a new settlement. After the lock a mistake is corrected by a payment by hand.

**Let leavers see their settlement.** Settings, "Days a leaver can still sign in" (per company; 0 is off). More days wait for a second administrator, fewer apply at once. The days count from the last working day; about 400 days reach the tax certificate of the year. It applies to exits that take effect after you set it. Somebody who leaves two jobs keeps the sign-in until the latest day any of the two companies gives. The person signs in on the web page with the same password, not in the app, and finds the own settlement with its two letters, payslips and tax certificates. Nothing else opens, whatever roles are left. Tell leavers before the last day, and check that their e-mail address is a private one: a forgotten password is sent there.
- HR sees the last day on the page of the exit and can end it at once there.
- Open approvals are handed over first; until then the sign-in stays as it was, as before.
- **Somebody comes back while the sign-in is still limited:** an administrator switches the user off and on again, which gives the whole account back, and then clears the last day. While the sign-in is limited the day can be moved but not cleared.
- The user counts in the licence until the last of the days.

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
