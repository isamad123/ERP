// A customer's first payroll, from an empty company to the employee's own payslip (slice S1.86b; FR-HRM-PAY-01 to PAY-07, PAY-10 to PAY-15, PAY-28, FR-HRM-EMP-07, EMP-17, FR-XM-26, FR-XM-32, GHR-06): real API host,
// real access engine, real PostgreSQL and passes of the real worker. Everybody holds shipped roles only and works through the pages; nothing is written into the database but the people who sign in and their roles.
// Every step has its page (S1.87): a step that has to call the server by itself here is a gap in the product, not in the test.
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
  await field(page, 'Tax year start month').fill('7'); // the currency stays empty: the group takes the company's (R-2429)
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
  // G6 A16 (FR-HRM-PAY-38): the check list opens with the real answer of the server, in which a new customer has not set up the comparison with an old system.
  await page.getByRole('button', { name: /^Readiness of period/ }).first().click();
  const ready = page.getByRole('dialog', { name: /^Readiness of period/ });
  await expect(ready.getByText('Not set up')).toBeVisible();
  await expect(ready.getByRole('listitem')).toHaveCount(9);
  await accessible(page, 'readiness of a period');
  await ready.getByRole('button', { name: 'Close' }).last().click();

  // 3. HR hires the employee into the pay group, paid in cash.
  page = hr.page;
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
  // G3 with G1 (A2, B141): the shipped HR administrator alone is offered the place of work, grade and position.
  for (const label of [/Unit/, /Grade/, /Place of work/, /Position/]) await expect(form.getByRole('button', { name: label }).first()).toBeVisible();
  await pick(form, /Unit/, `Team ${mark}`);
  await pick(form, /Branch/, /./);
  await field(page, 'Title').fill('Accountant');
  await expect(form.getByText('payroll will not pay this employee until one is chosen', { exact: false })).toBeVisible();
  await pick(form, /Pay group/, 'Monthly staff');
  await expect(form.getByText('payroll will not pay this employee until one is chosen', { exact: false })).toBeHidden();
  await accessible(page, 'hire form with the pay group');
  await shot(page, 'first-payroll-hire-pay-group-en-light-1280');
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

  // 6. The run, of a period nothing opened: the first one of a pay group never is (R-2428).
  await page.goto('/payroll/runs');
  await page.getByRole('button', { name: /^New/ }).first().click();
  const starting = page.getByRole('dialog');
  await pick(starting, /Pay group/, GROUP);
  await pick(starting, /Pay period/, new RegExp(`^${((Number(start.slice(5, 7)) + 5) % 12) + 1} ·`));
  await starting.getByRole('button', { name: 'Start run' }).click();
  await expect(page).toHaveURL(/\/payroll\/runs\/[0-9a-f-]{36}$/);
  const run = new URL(page.url()).pathname.split('/').at(-1)!;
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
  // G16 (B83): the list is checked against what was just set up on the pages; leave is not set up, so going live asks why.
  const list = admin.page.getByRole('table', { name: 'Human resources and payroll' });
  for (const done of ['Pay group set up', 'Pay calendar has a coming period', 'Salary structure set up']) {
    await expect(list.getByRole('row', { name: new RegExp(done) })).toContainText('Done');
  }
  await expect(list.getByRole('row', { name: /Leave types and a leave policy/ })).toContainText('No leave type is in use for this company.');
  await admin.page.getByRole('button', { name: 'Go live: Human resources and payroll' }).click();
  await admin.page.getByRole('dialog').getByRole('textbox').fill('Leave is set up after the first payroll');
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
