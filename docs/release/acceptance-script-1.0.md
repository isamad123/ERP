# Release 1.0 acceptance script (HRMIS web)

For the product owner. No programming needed. About 90 minutes. Use a fresh install from the release package (`docs/release/`), the demo customer, and a notepad. Mark each step Pass or Fail and write what you saw if Fail. Use two browsers (or one normal and one private window) so you can be two people.

People you need: **Admin** (first administrator), **HR**, **Manager**, **Employee A**, **Employee B**, **Approver** (a second payroll person). Create them in step 1.

## 1. Set up (15 min)
1. Sign in as Admin from the activation link. Expect: a home page with a menu; no error panels.
2. Create a company, a unit, and users for the six people above, giving each their shipped role (Admin > Users). First invite a second administrator, who activates their account; then the vendor runs `tenant admin-grant` for them (or see `docs/runbooks/tenant-operations.md`, "two administrators"). Roles that open personal or pay data wait until the other administrator approves them (Approvals), and nobody can give such a role to themselves (CR-210).
3. Install the Pakistan pack (Settings > Packs). Expect: an impact preview first, then success. Note: statutory values are drafts until your payroll and tax professional confirms them.
4. Switch the language to Urdu. Expect: right-to-left layout, no overlapping text. Switch back.

## 2. Hire and attendance (15 min)
5. Two more people hold the shipped role Payroll Manager. As the first, make the pay components and one salary structure (`docs/runbooks/salary-setup.md`, steps 1 and 2); the second approves. As HR hire Employee A and Employee B into the pay group. As the first Payroll Manager give each a salary (the employee's page, Salary tab); the second approves. Web pages only. Expect: employee numbers issued, no gaps; nobody can approve their own entry.
6. As HR publish a roster for A for one week. As A punch in and out on the web. Expect: the day shows present.
7. As B ask for two days of unpaid leave. Expect: B cannot approve their own request; Manager can.

## 3. Pay month (20 min)
8. As the payroll officer create the month's run and calculate. Expect: net pay for B is lower by the two unpaid days.
9. Validate, send for review. As Approver approve. Expect: the person who prepared the run cannot approve it.
10. Lock the run. Expect: the run now refuses recalculation and attendance for the month is locked.
11. Make payslips. As A open the payslip: your net is shown; as A try B's payslip address: "not found".
12. Create the bank file. Expect: totals equal the run's net; lines equal each person's net.
13. Open Journals: one summarized entry for the company; export it.

## 4. Corrections (10 min)
14. Give A a raise dated in the past. Expect: the locked month does not change; next month shows arrears as a separate line.
15. Put a salary hold on B. Expect: the holder cannot release it; another person can.

## 5. Everyday people features (15 min)
16. As A ask to change a phone number (waits for approval); as Manager see only your team.
17. Upload a document to A's vault, issue a letter, publish a policy and acknowledge it as A.
18. Run a review with three peers; check results never show who rated.
19. Record a resignation; open the final settlement; the maker cannot approve it.

## 6. Safety checks (10 min)
20. Create a second customer from the platform console. Sign in on its address with the first customer's user: refused.
21. As Employee A open Reports and Payroll addresses by typing them: access denied, not data.
22. Try to edit a locked payslip's amount through any screen: not possible.
23. Keyboard only: tab through the home page, the leave form and the run page. Focus always visible; every button reachable.

## 7. Known items to ignore
The HR dashboard takes several seconds at 2,000 employees (R-571, awaiting your ruling). Tax and contribution figures stay draft until professionally confirmed. Allowances now show only for payroll roles.

Sign-off: name, date, Pass/Fail count.
