// The ready-made roles, each ALONE, without Business User beside it (part G1 of Release 1, CR-231, R-3254, R-3258, R-3261 to R-3269): real API host, real access engine, real PostgreSQL.
// Every other scenario gives its people Business User as well, which hides a right a ready-made role lacks. HR reads its notices, names the role that does a task and reads who changed a
// record; the Employee-relations Officer sets up a kind of case and opens the customer's first case through the pages; the account of a check-in screen opens two screens and nothing else.
import { expect, test, type Page } from '@playwright/test';
import { accessible, field, fitsWidth, menuEntries, noProblems, person, server, shot } from './support';

const only = (baselineRole: string) => ({ permissions: [], removeBaseline: true, baselineRole });
const ready = (page: Page) => expect(page.locator('main [aria-busy="true"]')).toHaveCount(0);

test('FR-HRM-ROL-01 FR-KRN-NTF-01 FR-HRM-ONB-01 HR Admin alone has its notices, names the role that does a task and is told what a successor waits for', async ({ browser }) => {
  const hr = await person(browser, { ...only('hr_admin'), displayName: 'Hina Alone' });
  const page = hr.page;
  await page.getByRole('button', { name: /^Notifications/ }).click();
  await page.keyboard.press('Escape');
  await page.goto('/notifications');
  await expect(page.locator('main h1')).toBeVisible();
  await ready(page);
  await expect(page.locator('main')).not.toContainText('not allowed');

  await page.goto('/people/checklist-templates');
  await page.getByRole('button', { name: 'Add a template' }).click();
  const dialog = page.getByRole('dialog', { name: 'Add a checklist template' });
  await field(page, 'Code').fill('G1-IT');
  await field(page, 'Name in English').fill('First day');
  await dialog.getByRole('button', { name: 'Add a task' }).click();
  await dialog.getByRole('textbox', { name: /Title in English/ }).fill('Prepare the laptop');
  await dialog.getByRole('button', { name: /Who does it/ }).click();
  await page.getByRole('option', { name: 'IT', exact: true }).click();
  const role = dialog.getByRole('button', { name: /Role of the people who do it/ });
  await role.scrollIntoViewIfNeeded(); // a list closes when the page behind it scrolls
  await expect(async () => {
    if (await page.getByRole('option', { name: 'System Administrator' }).count() === 0) await role.click();
    await expect(page.getByRole('option', { name: 'System Administrator' })).toBeVisible({ timeout: 2_000 });
  }).toPass();
  await page.getByRole('option', { name: 'System Administrator' }).click();
  await accessible(page, 'template with a role');
  await shot(page, 'shipped-hr-template-role');
  await dialog.getByRole('button', { name: 'Save the template' }).click();
  await expect(dialog).toHaveCount(0);
  await expect(page.locator('main').getByText('First day')).toBeVisible();

  await page.goto('/planning/succession');
  await expect(page.getByText('No readiness ratings are set up yet')).toBeVisible();
  noProblems(page);
  await hr.context.close();
});

test('FR-HRM-ERL-01 FR-HRM-ERL-03 the Employee-relations Officer alone sets up a kind of case with an anonymous door and opens the first case', async ({ browser }) => {
  const officer = await person(browser, { ...only('case_officer'), displayName: 'Omar Officer' });
  const auditor = await person(browser, { ...only('case_auditor'), displayName: 'Aliya Auditor' });
  const party = await person(browser, { ...only('employee'), displayName: 'Yasir Party' });
  const people = [officer, auditor, party];
  const { numbers } = await server.casesSeed(officer.username, people.map((p) => p.username));
  const page = officer.page;
  await page.goto('/people/case-types/new');
  await field(page, 'Code').first().fill('first_kind');
  await field(page, 'Name in English').first().fill('Conduct at work');
  await field(page, 'Name in Urdu').first().fill('کام پر طرز عمل');
  const choose = async (label: RegExp, option: string) => { await page.locator('main').getByRole('button', { name: label }).first().click(); await page.getByRole('option', { name: option, exact: true }).click(); };
  await choose(/^Group|Group$/, 'Complaint');
  await choose(/Confidentiality/, 'Restricted');
  await page.locator('main').getByText('It can be reported anonymously').click();
  await page.getByRole('combobox', { name: /People who take cases in/ }).fill('Omar');
  await page.getByRole('option', { name: /Omar Officer/ }).click();
  for (const [group, code, en, ur] of [['Stage 1', 'intake', 'Intake', 'وصولی'], ['Outcome 1', 'warning', 'Warning', 'تنبیہ']] as const) {
    const card = page.getByRole('group', { name: group, exact: true });
    await card.getByRole('textbox', { name: /^Code/ }).fill(code);
    await card.getByRole('textbox', { name: /Name in English/ }).fill(en);
    await card.getByRole('textbox', { name: /Name in Urdu/ }).fill(ur);
  }
  await page.getByRole('group', { name: 'Stage 1', exact: true }).getByText('The decision is made here').click();
  await accessible(page, 'first kind of case');
  await page.getByRole('button', { name: 'Save', exact: true }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Save', exact: true }).click();
  await expect(page.getByRole('link', { name: 'Conduct at work' })).toBeVisible();

  await page.goto('/cases');
  await page.getByRole('button', { name: 'Open a case' }).click();
  const dialog = page.getByRole('dialog');
  await dialog.getByRole('button', { name: /Kind of case/ }).click();
  await page.getByRole('option', { name: 'Conduct at work', exact: true }).click();
  await dialog.getByRole('combobox', { name: 'Respondent' }).fill(numbers[party.username]!);
  await page.getByRole('option', { name: /Yasir Party/ }).click();
  await field(page, 'What the case is about').fill('Left the gate open on Monday.');
  await dialog.getByText('I have no conflict of interest in this matter').click();
  await dialog.getByRole('button', { name: 'Open the case' }).click();
  await expect(page).toHaveURL(/\/cases\/[0-9a-f-]{36}$/);
  const address = new URL(page.url()).pathname;
  await expect(page.locator('main').getByText('Left the gate open on Monday.')).toBeVisible();

  // The team is found by name, too; the auditor is asked why; the party is told of nothing.
  await page.getByRole('tab', { name: /Team/ }).click();
  await page.getByRole('button', { name: 'Add a team member' }).click();
  await page.getByRole('dialog').getByRole('combobox').fill('Aliya');
  await expect(page.getByRole('option', { name: /Aliya Auditor/ })).toBeVisible();
  await auditor.page.goto(address);
  await expect(auditor.page.getByRole('heading', { name: 'Why are you looking?' })).toBeVisible();
  await party.page.goto(address);
  await expect(party.page.getByRole('heading', { name: 'Page not found' })).toBeVisible();
  noProblems(page);
  noProblems(auditor.page);
  for (const p of people) await p.context.close();
});

async function oneTimeComponent(page: Page, code: string) {
  await page.goto('/payroll/components/new');
  await field(page, 'Code').fill(code);
  await page.getByRole('textbox', { name: /English/ }).fill(`Test ${code}`);
  await page.getByRole('button', { name: /Kind$/ }).click();
  await page.getByRole('option', { name: 'Earning' }).click();
  await field(page, 'Payslip order').fill('30');
  await page.getByRole('switch', { name: /One time/i }).click({ force: true });
  await page.getByRole('button', { name: 'Create', exact: true }).click();
  await page.getByRole('button', { name: 'New version' }).click();
  const dialog = page.getByRole('dialog');
  const from = dialog.getByRole('group', { name: /Applies from/ });
  for (const [type, text] of [['day', '01'], ['month', '01'], ['year', '2020']] as const) {
    await from.locator(`[data-type="${type}"]`).focus();
    await page.keyboard.type(text);
  }
  await dialog.getByRole('button', { name: /Calculation/ }).click();
  await page.getByRole('option', { name: 'Entered for each period' }).click();
  await dialog.getByRole('button', { name: 'Save the version' }).click();
  await expect(dialog).toBeHidden();
}

test('FR-HRM-PAY-07 FR-XM-32 R-3415 the Payroll Officer alone enters an amount and the Payroll Manager alone approves it', async ({ browser }) => {
  const officer = await person(browser, { ...only('payroll_officer'), displayName: 'Omer Officer' });
  const manager = await person(browser, { ...only('payroll_manager'), displayName: 'Mina Manager' });
  const seed = await server.salarySeed();
  const start = async (page: Page) => {
    await page.goto('/payroll/inputs');
    await page.getByRole('main').getByRole('button', { name: /Pay group/ }).first().click();
    await page.getByRole('option', { name: seed.group }).first().click();
  };
  // The manager makes a component that takes one-time amounts; it is not a change of anybody's pay and needs nobody else.
  const code = `BON${Math.random().toString(36).slice(2, 7).toUpperCase()}`;
  await oneTimeComponent(manager.page, code);

  const page = officer.page;
  await start(page);
  await page.getByRole('button', { name: 'Add an input' }).click();
  const dialog = page.getByRole('dialog');
  await dialog.getByRole('combobox', { name: /Employee/ }).fill(seed.name);
  await page.getByRole('option', { name: new RegExp(seed.name) }).click();
  await dialog.getByRole('button', { name: /Component/ }).click();
  await page.getByRole('option', { name: code }).click();
  await field(page, 'Amount').fill('4321.50');
  await dialog.getByRole('button', { name: 'Save' }).click();
  await expect(page.getByText(/1 request for this period waits for approval by a payroll manager\. Yours: 1\./)).toBeVisible();
  await expect(page.getByRole('main')).not.toContainText('4,321.50');
  await accessible(page, 'amount that waits');
  await shot(page, 'shipped-officer-amount-waits');

  await manager.page.goto('/approvals/changes');
  const row = manager.page.getByRole('listitem').filter({ hasText: '4321.5' }).first();
  await expect(row).toBeVisible();
  await row.getByRole('button', { name: /^Approve/ }).click();
  await manager.page.getByRole('dialog').getByRole('textbox').fill('Checked');
  await manager.page.getByRole('dialog').getByRole('button', { name: /^Approve/ }).click();
  await expect(manager.page.getByRole('dialog')).toBeHidden();
  await start(page);
  await expect(page.getByRole('table')).toContainText('4,321.50');

  // An input in force is not cancelled by the officer alone; the officer takes the request back.
  await page.getByRole('button', { name: new RegExp(`Cancel the input of .*${seed.name}`) }).click();
  await page.getByRole('alertdialog').getByRole('button', { name: 'Cancel it' }).click();
  await expect(page.getByRole('table')).toContainText('Cancellation waits');
  await accessible(page, 'cancellation that waits');
  await page.getByRole('button', { name: /^Take back: A cancellation asked for/ }).click();
  await expect(page.getByRole('table')).not.toContainText('Cancellation waits');
  await expect(page.getByRole('list', { name: 'Your requests that wait' })).toHaveCount(0);
  noProblems(page);
  noProblems(manager.page);
  await officer.context.close();
  await manager.context.close();
});

test('FR-HRM-ATT-01 FR-HRM-ROL-01 the account of a check-in screen opens the two screens and nothing else', async ({ browser }) => {
  const screen = await person(browser, { ...only('attendance_screen'), displayName: 'Main gate' });
  const page = screen.page;
  expect(await menuEntries(page)).toEqual(expect.arrayContaining(['Attendance kiosk', 'Gate QR code']));
  expect((await menuEntries(page)).filter((x) => !['Home', 'Attendance kiosk', 'Gate QR code'].includes(x))).toEqual([]);
  await expect(page.getByRole('button', { name: /^Notifications/ })).toHaveCount(0);
  await expect(page.getByRole('button', { name: /Search/ })).toHaveCount(0);
  await page.getByRole('button', { name: /^Account menu of / }).click();
  await expect(page.getByRole('link', { name: 'My account' })).toHaveCount(0);
  await expect(page.getByRole('button', { name: 'Sign out' })).toBeVisible();
  await page.keyboard.press('Escape');
  for (const [path, title] of [['/time/kiosk', 'Attendance kiosk'], ['/time/qr', 'Gate QR code']] as const) {
    await page.goto(path);
    await expect(page.getByRole('heading', { name: title, level: 1 })).toBeVisible();
    await ready(page);
    await expect(page.getByText('Setting up a tablet at a door or gate?')).toHaveCount(0);
    await fitsWidth(page);
    await accessible(page, path);
    await shot(page, `shipped-screen${path.replaceAll('/', '-')}`);
  }
  for (const path of ['/people/employees', '/notifications', '/account', '/cases', '/me/cases', '/time/attendance', '/approvals']) {
    await page.goto(path);
    await expect(page.locator('main h1')).toBeVisible();
    await ready(page);
    await expect(page.locator('main').getByRole('table')).toHaveCount(0);
  }
  await screen.context.close();
});
