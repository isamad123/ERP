// A customer's first payroll, from an empty company to the employee's own payslip (slice S1.86b; FR-HRM-PAY-01 to PAY-07, PAY-10 to PAY-15, PAY-28, FR-HRM-EMP-07, EMP-17, FR-XM-26, FR-XM-32, GHR-06): real API host,
// real access engine, real PostgreSQL and passes of the real worker. Everybody holds shipped roles only and works through the pages; nothing is written into the database but the people who sign in and their roles.
// Two steps have no page yet. They stand in for it with the server's own address, as the signed-in person, and are marked NO PAGE: the pay group of an employee (R-2427) and the first period of a pay group (R-2428).
// Amounts are made up. The scenario takes payroll live for the shard's customer, so it does not share a shard with `pay-runs` (whose lock is refused before that).
import { readFileSync } from 'node:fs';
import { expect, test, type Browser, type Locator, type Page } from '@playwright/test';
import { accessible, field, noProblems, person, server, shot } from './support';

const mark = Math.random().toString(36).slice(2, 7).toUpperCase();
const [UNIT, GROUP, BASIC, STAFF, NAME] = [`U${mark}`, `G${mark}`, `BAS${mark}`, `STF${mark}`, `Zara${mark}`];

const who = (browser: Browser, baselineRole: string, displayName: string) => person(browser, { permissions: [], baselineRole, displayName });
const english = (page: Page) => page.getByRole('textbox', { name: /English/ });
const create = (page: Page) => page.getByRole('button', { name: 'Create', exact: true }).click();

async function pick(scope: Locator, name: RegExp, option: RegExp | string) {
  await scope.getByRole('button', { name }).first().click();
  await scope.page().getByRole('option', { name: option }).first().click();
}

async function typeDate(scope: Locator, name: RegExp, iso: string) {
  const [year, month, day] = iso.split('-') as [string, string, string];
  const group = scope.getByRole('group', { name });
  for (const [type, text] of [['day', day], ['month', month], ['year', year]] as const) {
    await group.locator(`[data-type="${type}"]`).focus();
    await group.page().keyboard.type(text);
  }
}

/** A held change, approved by somebody else on the approvals page. */
async function approveChange(by: Page, subject: string) {
  await by.goto('/approvals/changes');
  await by.getByRole('listitem').filter({ hasText: subject }).first().getByRole('button', { name: /^Approve/ }).click();
  const dialog = by.getByRole('dialog');
  await dialog.getByRole('textbox').fill('Checked');
  await dialog.getByRole('button', { name: /^Approve/ }).click();
  await expect(dialog).toBeHidden();
}

/** NO PAGE: a call of the server's own address with the sign-in of the person whose page it is. */
async function asSignedIn(page: Page, open: string, method: 'GET' | 'POST', path: string, body?: unknown): Promise<Record<string, unknown>> {
  const [seen] = await Promise.all([page.waitForRequest((r) => r.url().includes('/api/') && !!r.headers().authorization), page.goto(open)]);
  const answer = await page.evaluate(async (c) => {
    const r = await fetch(c.path, { method: c.method, headers: { Authorization: c.auth, 'Content-Type': 'application/json' }, ...(c.body === undefined ? {} : { body: JSON.stringify(c.body) }) });
    return { ok: r.ok, status: r.status, body: await r.json() as Record<string, unknown> };
  }, { path, method, auth: seen.headers().authorization!, body });
  expect(answer.ok, `${method} ${path}: ${answer.status} ${JSON.stringify(answer.body)}`).toBe(true);
  return answer.body;
}

const stage = (page: Page) => page.getByRole('navigation', { name: 'Stages of the run' });

test('FR-HRM-PAY-01 to PAY-07 PAY-10 to PAY-15 PAY-28 FR-XM-26 FR-XM-32 a first payroll: company set-up, hire, salary, run, approval, go live, lock, and the employee opens the payslip', async ({ browser }, testInfo) => {
  test.setTimeout(420_000);
  const admin = await who(browser, 'tenant_admin', 'Adil Admin');
  const [hr, secondHr] = [await who(browser, 'hr_admin', 'Hina Hr'), await who(browser, 'hr_admin', 'Hamid Hr')];
  const [maker, checker] = [await who(browser, 'payroll_manager', 'Mina Maker'), await who(browser, 'payroll_manager', 'Chand Checker')];
  const approver = await who(browser, 'payroll_approver', 'Asif Approver');
  const employee = await who(browser, 'employee', `${NAME} Signin`);

  const [y, m] = new Date(await server.now()).toLocaleDateString('en-CA', { timeZone: 'Asia/Karachi' }).split('-').map(Number) as [number, number];
  const first = (back: number) => new Date(Date.UTC(y, m - 1 - back, 1)).toISOString().slice(0, 10);
  const [start, joined] = [first(1), first(4)]; // last month is paid: a run is calculated only after the period's cut-off date
  const taxYear = Number(start.slice(0, 4)) - (Number(start.slice(5, 7)) >= 7 ? 0 : 1);

  // 1. The administrator makes a unit to hire into.
  let page = admin.page;
  await page.goto('/organization/org-units/types/new');
  await field(page, 'Code').fill(`T${mark}`);
  await english(page).fill(`Department ${mark}`);
  await create(page);
  await expect(page).not.toHaveURL(/new$/);
  await page.goto('/organization/org-units/new');
  await field(page, 'Code').fill(UNIT);
  await english(page).fill(`Team ${mark}`);
  await pick(page.getByRole('main'), /Unit type/, new RegExp(`Department ${mark}`));
  await create(page);
  await expect(page).not.toHaveURL(/new$/);

  // 2. Payroll makes the pay group and the periods of the tax year.
  page = maker.page;
  await page.goto('/payroll/pay-groups/new');
  await field(page, 'Code').fill(GROUP);
  await english(page).fill('Monthly staff');
  await pick(page.getByRole('main'), /Frequency/, 'Monthly');
  await field(page, 'Currency code').fill('PKR');
  await field(page, 'Tax year start month').fill('7');
  await create(page);
  await expect(page).not.toHaveURL(/new$/);
  await page.goto('/payroll/calendar');
  await page.getByRole('button', { name: /Generate/ }).first().click();
  const generate = page.getByRole('dialog');
  await pick(generate, /Pay group/, GROUP);
  await generate.getByRole('textbox', { name: /Tax year/ }).fill(String(taxYear));
  await generate.getByRole('button', { name: 'Generate', exact: true }).click();
  await expect(generate).toBeHidden();
  await expect(page.getByRole('table')).toContainText(GROUP);
  const calendar = (await asSignedIn(page, '/payroll/calendar', 'GET', '/api/hrm/pay-calendar')).items as { id: string; payGroupId: string; payGroupCode: string; startDate: string }[];
  const period = calendar.find((p) => p.payGroupCode === GROUP && p.startDate === start)!;

  // 3. HR hires the employee, paid in cash. NO PAGE (R-2427): the hire form has no pay group, so it is added to the request the form sends.
  page = hr.page;
  await page.route('**/api/hrm/employments', async (route) => {
    if (route.request().method() !== 'POST') { await route.fallback(); return; }
    const body = route.request().postDataJSON() as { assignment: Record<string, unknown> };
    await route.continue({ postData: JSON.stringify({ ...body, assignment: { ...body.assignment, payGroupId: period.payGroupId } }) });
  });
  const form = page.getByRole('main');
  const next = () => page.getByRole('button', { name: 'Next', exact: true }).click();
  await page.goto('/people/employees/new');
  await field(page, 'First name').fill(NAME);
  await field(page, 'Last name').fill('Paid');
  await pick(form, /Gender/, /Female/);
  await typeDate(form, /Date of birth/, '1992-05-17');
  await next();
  await pick(form, /Kind of number/, /CNIC/);
  await field(page, 'Number').fill(`35202-${String(Math.floor(1_000_000 + Math.random() * 8_999_999))}-3`);
  await next();
  await next();
  await pick(form, /Company/, /./);
  await pick(form, /Employee type/, /Permanent/);
  await typeDate(form, /Joining date/, joined);
  await pick(form, /Unit/, `Team ${mark}`);
  await pick(form, /Branch/, /./);
  await field(page, 'Title').fill('Accountant');
  await next();
  await page.getByText('Add a bank account now').click();
  await pick(form, /Payment by/, /Cash/);
  await field(page, 'Account title').fill(`${NAME} Paid`);
  await next();
  await page.getByRole('button', { name: 'Hire', exact: true }).click();
  await expect(page.getByRole('heading', { name: `${NAME} Paid`, level: 1 })).toBeVisible();
  const profile = new URL(page.url()).pathname;
  await approveChange(secondHr.page, NAME); // how somebody is paid always waits for a second person

  // 4. The employee's sign-in is linked, so the payslip reaches them.
  await page.getByRole('tab', { name: 'Employment', exact: true }).click();
  const user = page.getByRole('region', { name: 'Sign-in user' });
  await user.getByRole('button', { name: 'Link', exact: true }).click();
  const link = page.getByRole('dialog', { name: 'Link a user to this employee' });
  await link.getByRole('combobox').fill(`${NAME} Signin`);
  await page.getByRole('option', { name: new RegExp(`${NAME} Signin`) }).click();
  await link.getByRole('button', { name: 'Link', exact: true }).click();
  await expect(link).toBeHidden();
  await expect(user).toContainText('A user is linked.'); // HR may not read user accounts, so no name

  // 5. A component, a structure and the salary; the second payroll manager approves what has to be approved.
  page = maker.page;
  await page.goto('/payroll/components/new');
  await field(page, 'Code').fill(BASIC);
  await english(page).fill('Basic pay');
  await pick(page.getByRole('main'), /Kind$/, 'Earning');
  await field(page, 'Payslip order').fill('10');
  await create(page);
  await page.getByRole('button', { name: 'New version' }).click();
  const version = page.getByRole('dialog');
  await typeDate(version, /Applies from/, '2020-01-01');
  await version.getByRole('button', { name: 'Save the version' }).click();
  await expect(version).toBeHidden();
  await page.goto('/payroll/structures/new');
  await field(page, 'Code').fill(STAFF);
  await english(page).fill('Staff');
  await create(page);
  await page.getByRole('button', { name: 'Change the components' }).click();
  const components = page.getByRole('dialog');
  await typeDate(components, /Applies from/, joined);
  await pick(components, /Add a component/, BASIC);
  await components.getByRole('button', { name: 'Save' }).click();
  await expect(page.getByText(/waits for another person to approve it/)).toBeVisible();
  await approveChange(checker.page, STAFF);
  await page.goto(profile);
  await page.getByRole('tab', { name: 'Salary', exact: true }).click();
  await page.getByRole('button', { name: 'Give a salary' }).click();
  const salary = page.getByRole('dialog');
  await pick(salary, /Salary structure/, new RegExp(STAFF));
  await typeDate(salary, /Applies from/, joined);
  await salary.getByRole('textbox', { name: `${BASIC}: amount` }).fill('60,000.50');
  await salary.getByRole('button', { name: 'Save' }).click();
  await expect(page.getByText(/Until then nothing changes/)).toBeVisible();
  await approveChange(checker.page, NAME);

  // 6. The run. NO PAGE (R-2428): the first period of a pay group is never opened, so the page does not offer it.
  const run = String((await asSignedIn(page, '/payroll/runs', 'POST', '/api/hrm/pay-runs', { payGroupId: period.payGroupId, payPeriodId: period.id })).id);
  await page.goto(`/payroll/runs/${run}`);
  await page.getByRole('button', { name: 'Calculate', exact: true }).click();
  // R-2420: nobody has clocked in yet. The page says how many days are open and asks for the reason.
  const open = page.getByRole('dialog', { name: 'The attendance of this period is not finished' });
  const days = new Date(Date.UTC(Number(start.slice(0, 4)), Number(start.slice(5, 7)), 0)).getUTCDate();
  await expect(open).toContainText(`Employee days not processed: ${days}`);
  await accessible(page, 'open attendance dialog');
  await shot(page, 'first-payroll-open-attendance-en-light-1280');
  await open.getByRole('button', { name: 'Accept and calculate' }).click();
  await expect(open.getByText('Give the reason.')).toBeVisible();
  await open.getByRole('textbox', { name: /Reason/ }).fill('First month: attendance starts next month');
  await open.getByRole('button', { name: 'Accept and calculate' }).click();
  await expect(page.getByText('The calculation was started.')).toBeVisible();
  await server.worker();
  await page.reload();
  await expect(stage(page)).toContainText('Calculated (now)');
  await expect(page.getByRole('main')).toContainText('60,000.50');
  await page.getByRole('button', { name: 'Validate' }).click();
  await expect(stage(page)).toContainText('Validated (now)');
  await page.getByRole('button', { name: 'Send for approval' }).click();
  await page.getByRole('dialog').getByRole('button', { name: /Send/ }).click();
  await expect(stage(page)).toContainText('In review (now)');

  // 7. The approver decides, the administrator takes payroll live, and the run is locked.
  const inbox = approver.page;
  await inbox.goto('/approvals');
  await inbox.getByRole('button', { name: new RegExp(`Open Payroll .* of ${GROUP},`) }).click();
  await inbox.getByRole('button', { name: 'Take this request' }).click();
  await inbox.getByRole('group', { name: 'Your decision' }).getByRole('button', { name: 'Approve' }).click();
  await inbox.getByRole('dialog').getByRole('button', { name: /^Approve/ }).click();
  await expect(inbox.getByRole('button', { name: new RegExp(`Open Payroll .* of ${GROUP},`) })).toHaveCount(0);
  await admin.page.goto('/setup?view=checklist');
  await admin.page.getByRole('button', { name: 'Go live: Human resources and payroll' }).click();
  await admin.page.getByRole('dialog').getByRole('button', { name: 'Go live' }).click();
  await expect(admin.page.getByText(/is now live for this company/)).toBeVisible();
  await page.reload();
  await page.getByRole('button', { name: 'Lock the run' }).click();
  await expect(stage(page)).toContainText('Locked (now)');

  // 8. The payslips are made, and the employee opens their own.
  await page.goto(`/payroll/runs/${run}/payslips`);
  await page.getByRole('button', { name: 'Make the missing payslips' }).click();
  await expect(page.getByText(/The payslips are being made/)).toBeVisible();
  await server.worker();
  await page.reload();
  await expect(page.getByRole('table')).toContainText('Version 1');
  const own = employee.page;
  await own.goto('/me/payslips');
  await expect(own.getByRole('table', { name: 'Your payslips' })).toContainText('60,000.50');
  const [download] = await Promise.all([own.waitForEvent('download'), own.getByRole('button', { name: /^Download the payslip/ }).click()]);
  const file = testInfo.outputPath('payslip.pdf');
  await download.saveAs(file);
  expect(readFileSync(file).subarray(0, 5).toString('latin1')).toBe('%PDF-');
  await shot(own, 'first-payroll-own-payslip-en-light-1280');

  // 9. The attendance page keeps why the month was locked with open days.
  await page.goto('/time/periods');
  await expect(page.getByRole('row').filter({ hasText: 'First month: attendance starts next month' })).toContainText(GROUP);
  for (const x of [admin, hr, secondHr, maker, checker, approver, employee]) { noProblems(x.page); await x.context.close(); }
});
