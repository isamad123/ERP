// Salary bands, a raise cycle, benefits, financial years, ownership, banks and the keeping of files end to end (slice S1.97; FR-HRM-CMP-01, CMP-02, CMP-05, FR-KRN-ORG-05, ORG-07, DOC-04, GHR-06, NFR-11, NFR-12): real API
// host, real access engine, real PostgreSQL, shipped roles only. Payroll enters a band for a grade it may not look up elsewhere; HR makes a raise cycle and corrects it; an administrator closes a period for good, records who
// owns whom, adds a bank, holds a file that is due and releases it. Amounts are made up. Every page is scanned and looked at in Urdu and on a phone's width.
import { expect, test, type Locator, type Page } from '@playwright/test';
import { accessible, display, field, fitsWidth, noProblems, openPage, person, server, shot, type Person } from './support';

const mark = Math.random().toString(36).slice(2, 7).toUpperCase();
const GRADE = `G${mark}`;
let employee: string; // the full name of the person the salary seed made
let hr: Person;
let payroll: Person;
let admin: Person;

const dialog = (page: Page) => page.getByRole('dialog').or(page.getByRole('alertdialog'));
async function pick(page: Page, scope: Page | Locator, name: RegExp, option: RegExp | string) {
  await scope.getByRole('button', { name }).click();
  await page.getByRole('option', { name: option }).first().click();
}
async function typeDate(scope: Locator, name: RegExp, iso: string) {
  const [year, month, day] = iso.split('-') as [string, string, string];
  const group = scope.getByRole('group', { name });
  for (const [type, text] of [['day', day], ['month', month], ['year', year]] as const) {
    await group.locator(`[data-type="${type}"]`).focus();
    await group.page().keyboard.type(text);
  }
}
/** The page as it is now, then in Urdu at a phone's, a tablet's and a desk's width: it fits, reads from the right and has no serious finding. */
async function everywhere(someone: Person, path: string, name: string, heading: string, ready: (page: Page) => Promise<void>) {
  await accessible(someone.page, name);
  await shot(someone.page, `${name}-en-light-1280`);
  await display(someone.context, { language: 'ur' });
  const page = await openPage(someone.context);
  for (const width of [360, 768, 1280]) {
    await page.setViewportSize({ width, height: 900 });
    await page.goto(path);
    await expect(page.locator('html')).toHaveAttribute('dir', 'rtl');
    await expect(page.getByRole('heading', { level: 1, name: heading })).toBeVisible();
    await ready(page);
    await fitsWidth(page);
    if (width === 360) await accessible(page, `${name} in Urdu at 360`);
    await shot(page, `${name}-ur-light-${width}`);
  }
  noProblems(page);
  await page.close();
  await display(someone.context, { language: 'en' });
}

test.beforeAll(async ({ browser }) => {
  employee = (await server.salarySeed()).name;
  hr = await person(browser, { permissions: [], baselineRole: 'hr_admin', displayName: 'Hina Hr' });
  payroll = await person(browser, { permissions: [], baselineRole: 'payroll_manager', displayName: 'Mina Pay' });
  await server.company(`OWN${mark}`, `Owned ${mark}`, `زیر ملکیت ${mark}`);
  admin = await person(browser, { permissions: [], baselineRole: 'tenant_admin', displayName: 'Adil Admin' });
  // A grade is HR's to make (R-2951: it could not be made on the web before), a pay component payroll's.
  await hr.page.goto('/hr/grades/new');
  await field(hr.page, 'Code').fill(GRADE);
  await hr.page.getByRole('textbox', { name: /English/ }).fill('Officer');
  await field(hr.page, 'Rank').fill('5');
  await hr.page.getByRole('button', { name: 'Create', exact: true }).click();
  await expect(hr.page.getByRole('button', { name: 'Deactivate' })).toBeVisible();
  const page = payroll.page;
  await page.goto('/payroll/components/new');
  await field(page, 'Code').fill(`B${mark}`);
  await page.getByRole('textbox', { name: /English/ }).fill('Test basic');
  await page.getByRole('button', { name: /Kind$/ }).click();
  await page.getByRole('option', { name: 'Earning' }).click();
  await field(page, 'Payslip order').fill('10');
  await page.getByRole('button', { name: 'Create', exact: true }).click();
  await expect(page.getByRole('heading', { name: 'How it is calculated' })).toBeVisible();
});
test.afterAll(async () => { for (const p of [hr, payroll, admin]) await p?.context.close(); });

test('FR-HRM-CMP-01 POS-06 payroll enters a band for a grade HR made, and looks at who is paid outside it', async () => {
  const page = payroll.page;
  await page.goto('/payroll/salary-bands');
  await expect(page.getByText('Grades without a band on this day')).toBeVisible();
  await expect(page.locator('main')).toContainText(`${GRADE} Officer`); // payroll holds no right to the list of grades: the answer names them
  await page.getByRole('button', { name: 'Enter a band' }).click();
  await pick(page, dialog(page), /Grade$/, `${GRADE} Officer`);
  await field(page, 'Minimum').fill('1,000.5');
  await field(page, 'Midpoint').fill('900');
  await field(page, 'Maximum').fill('2000.25');
  await typeDate(dialog(page), /In force from/, '2020-01-01');
  await accessible(page, 'enter a band');
  await dialog(page).getByRole('button', { name: 'Save' }).click();
  await expect(dialog(page)).toContainText('must be in that order'); // the server's words
  await field(page, 'Midpoint').fill('1500');
  await dialog(page).getByRole('button', { name: 'Save' }).click();
  await expect(dialog(page)).toBeHidden();
  const row = page.getByRole('row').filter({ hasText: `${GRADE} Officer` });
  await expect(row).toContainText('1,000.50');
  await expect(row).toContainText('2,000.25');
  // Another day, typed whole with the keyboard: the field stays where it is and the page asks by a press (R-3084).
  await typeDate(page.locator('main') as Locator, /Bands on this day/, '2019-12-25');
  await page.getByRole('button', { name: 'Show', exact: true }).click();
  await expect(page.getByText('Grades without a band on this day')).toBeVisible();
  await expect(page.getByRole('table', { name: 'Bands that start later' })).toContainText(`${GRADE} Officer`);
  await typeDate(page.locator('main') as Locator, /Bands on this day/, '2021-12-25');
  await page.getByRole('button', { name: 'Show', exact: true }).click();
  await expect(page.getByRole('table', { name: /^Bands in force on/ })).toContainText('2,000.25');
  await everywhere(payroll, '/payroll/salary-bands', 'salary-bands', 'تنخواہ کی حدود', async (p) => { await expect(p.locator('main')).toContainText(GRADE); });

  await page.getByRole('tab', { name: 'Outside the band' }).click();
  await pick(page, page, /Pay component to compare$/, `B${mark}`);
  await page.getByRole('button', { name: 'Show', exact: true }).click();
  await expect(page.getByText('Nobody in this group')).toBeVisible();
  await pick(page, page, /Below or above the band \(0\)/, /^No pay in this component/);
  await expect(page.getByRole('table')).toContainText('Zara');
  await accessible(page, 'outside the band');
  await shot(page, 'salary-bands-report-en-light-1280');
  noProblems(page);
});

test('FR-HRM-CMP-02 HR makes a raise cycle and corrects it, once open only by name and budget', async () => {
  const page = hr.page;
  await page.goto('/payroll/increments');
  await page.getByRole('button', { name: 'New cycle' }).click();
  await field(page, 'Name').fill(`Cycle ${mark}`);
  await typeDate(dialog(page), /Effective from/, '2030-01-01');
  await field(page, 'Budget (leave empty for none)').fill('1,000,000');
  await pick(page, dialog(page), /Pay component raised$/, `B${mark}`); // offered by the server: HR may not read the set-up of pay
  await dialog(page).getByRole('button', { name: 'Create cycle' }).click();
  await expect(page.getByRole('heading', { level: 2, name: `Cycle ${mark}` })).toBeVisible();
  await page.getByRole('button', { name: `Change Cycle ${mark}` }).click();
  await field(page, 'Name').fill(`Cycle ${mark} corrected`);
  await typeDate(dialog(page), /Effective from/, '2030-07-01');
  await accessible(page, 'change a raise cycle');
  await dialog(page).getByRole('button', { name: 'Save the change' }).click();
  await expect(page.getByRole('heading', { level: 2, name: `Cycle ${mark} corrected` })).toBeVisible();
  await page.getByRole('button', { name: 'Open the cycle' }).click();
  await page.getByRole('button', { name: `Change Cycle ${mark} corrected` }).click();
  await expect(dialog(page)).toContainText('only the name, the budget and the suggested percentages can still be changed');
  await dialog(page).getByRole('textbox', { name: /^Budget/ }).fill('1,250,000.5');
  await dialog(page).getByRole('button', { name: 'Save the change' }).click();
  await expect(dialog(page)).toBeHidden();
  await expect(page.locator('main')).toContainText('1,250,000.50');
  noProblems(page);
});

test('FR-HRM-CMP-05 HR enrols an employee and changes the enrolment from a day', async () => {
  const page = hr.page;
  await page.goto('/payroll/benefits');
  await page.getByRole('button', { name: 'New plan' }).click();
  await field(page, 'Code').fill(`M${mark}`);
  await field(page, 'Name').fill(`Medical ${mark}`);
  await dialog(page).getByRole('button', { name: /^(Create|Save)/ }).click();
  await expect(dialog(page)).toBeHidden();
  await page.getByRole('tab', { name: 'Enrolments' }).click();
  await page.getByRole('button', { name: 'Enrol an employee' }).click();
  // The person made here: another file of the shard may have hired somebody who joins after the first day of the cover.
  await dialog(page).getByRole('combobox', { name: /Employee/ }).fill(employee);
  await page.getByRole('option', { name: new RegExp(employee) }).first().click();
  await pick(page, dialog(page), /Plan$/, new RegExp(`Medical ${mark}`));
  await typeDate(dialog(page), /Covered from/, '2026-01-01');
  await field(page, 'Policy number').fill(`P-${mark}`);
  await dialog(page).getByRole('button', { name: /^(Enrol|Save)/ }).click();
  await expect(dialog(page)).toBeHidden();
  const rows = page.getByRole('row').filter({ hasText: `Medical ${mark}` });
  await expect(rows).toHaveCount(1);
  await rows.getByRole('button', { name: /^Change the enrolment of/ }).click();
  await field(page, 'Policy number').fill(`Q-${mark}`);
  await typeDate(dialog(page), /The change applies from/, '2026-06-01');
  await accessible(page, 'change an enrolment');
  await dialog(page).getByRole('button', { name: 'Save the change' }).click();
  await expect(dialog(page)).toBeHidden();
  await expect(rows).toHaveCount(2); // the one that ended and the changed one
  await expect(rows.getByRole('button', { name: /^Change the enrolment of/ })).toHaveCount(1);
  noProblems(page);
});

test('FR-KRN-ORG-05 a financial year is set up, a period opened, closed for now, opened again and closed for good', async () => {
  const page = admin.page;
  await page.goto('/organization/financial-years');
  await page.getByRole('button', { name: 'Add a calendar' }).click();
  await field(page, 'Code').fill(`F${mark}`);
  await page.getByRole('textbox', { name: /English/ }).fill(`Calendar ${mark}`);
  await pick(page, dialog(page), /How the year is divided$/, 'Twelve calendar months');
  await pick(page, dialog(page), /First month of the year$/, 'July');
  await accessible(page, 'add a calendar');
  await dialog(page).getByRole('button', { name: 'Save' }).click();
  await expect(page.getByText('No year is set up yet')).toBeVisible();
  await page.getByRole('button', { name: 'Set up a year' }).click();
  await field(page, 'Financial year').fill('2027');
  await typeDate(dialog(page), /First day of the year/, '2026-08-01');
  await dialog(page).getByRole('button', { name: 'Save' }).click();
  await expect(dialog(page)).toContainText('starts on the first day'); // the server's words
  await typeDate(dialog(page), /First day of the year/, '2026-07-01');
  await dialog(page).getByRole('button', { name: 'Save' }).click();
  await expect(page.getByRole('table', { name: 'Periods of 2027' }).getByRole('row')).toHaveCount(13);
  for (const [button, state] of [['Open', 'Open'], ['Close for now', 'Closed for now'], ['Open again', 'Open'], ['Close for now', 'Closed for now']] as const) {
    await page.getByRole('button', { name: `${button}: Period 1`, exact: true }).click();
    await dialog(page).getByRole('button', { name: button, exact: true }).click();
    await expect(page.getByRole('row').filter({ has: page.getByRole('rowheader', { name: 'Period 1', exact: true }) })).toContainText(state);
  }
  await page.getByRole('button', { name: 'Close for good: Period 1', exact: true }).click();
  await expect(dialog(page)).toContainText('This cannot be undone');
  await dialog(page).getByRole('textbox').fill('Accounts signed');
  await accessible(page, 'close a period for good');
  await shot(page, 'financial-years-close-en-light-1280');
  await dialog(page).getByRole('button', { name: 'Close for good', exact: true }).click();
  const closed = page.getByRole('row').filter({ has: page.getByRole('rowheader', { name: 'Period 1', exact: true }) });
  await expect(closed).toContainText('Accounts signed');
  await expect(closed.getByRole('button')).toHaveCount(0);
  await everywhere(admin, '/organization/financial-years', 'financial-years', 'مالی سال', async (p) => { await expect(p.getByRole('table')).toContainText('Accounts signed'); });
});

test('FR-KRN-ORG-07 ownership is recorded and corrected, and a circle is refused in plain words', async () => {
  const page = admin.page;
  await page.goto('/organization/ownership');
  const record = async (owner: RegExp, owned: RegExp) => {
    await page.getByRole('button', { name: 'Record ownership' }).click();
    await pick(page, dialog(page), /Owner$/, owner);
    await pick(page, dialog(page), /Owned company$/, owned);
    await field(page, 'Share owned in per cent').fill('51.25');
    await typeDate(dialog(page), /^From/, '2026-01-01');
    await dialog(page).getByRole('button', { name: 'Save' }).click();
  };
  const mine = new RegExp(`Owned ${mark}`);
  await page.getByRole('button', { name: 'Record ownership' }).click();
  await dialog(page).getByRole('button', { name: /Owner$/ }).click();
  const first = (await page.getByRole('option').filter({ hasNotText: 'Owned ' }).first().innerText()).split('\n')[0]!.trim();
  await page.keyboard.press('Escape');
  await dialog(page).getByRole('button', { name: 'Cancel' }).click();
  const other = new RegExp(first.replace(/[.*+?^${}()|[\]\\]/g, '\\$&'));
  await record(other, mine);
  await expect(page.getByRole('row').filter({ hasText: `Owned ${mark}` })).toContainText('51.25%');
  await record(mine, other);
  await expect(dialog(page)).toContainText('owner of its own owner');
  await accessible(page, 'record ownership');
  await dialog(page).getByRole('button', { name: 'Cancel' }).click();
  await page.getByRole('row').filter({ hasText: `Owned ${mark}` }).getByRole('button', { name: /^Change/ }).click();
  await field(page, 'Share owned in per cent').fill('100');
  await dialog(page).getByRole('button', { name: 'Save' }).click();
  await expect(page.getByRole('row').filter({ hasText: `Owned ${mark}` })).toContainText('100%');
  await everywhere(admin, '/organization/ownership', 'ownership', 'کمپنیوں کی ملکیت', async (p) => { await expect(p.getByRole('table')).toBeVisible(); });
});

test('FR-HRM-EMP-06 a missing bank is added and switched off, never deleted', async () => {
  const page = admin.page;
  await page.goto('/settings/banks/new');
  await field(page, 'Code').fill(`BK${mark}`);
  await page.getByRole('textbox', { name: /English/ }).fill(`Test bank ${mark}`);
  await field(page, 'Country code').fill('PK');
  await accessible(page, 'add a bank');
  await page.getByRole('button', { name: 'Create', exact: true }).click();
  await expect(page.getByRole('button', { name: 'Deactivate' })).toBeVisible();
  await expect(page.getByRole('button', { name: /Delete/ })).toHaveCount(0);
  await page.getByRole('button', { name: 'Deactivate' }).click();
  await expect(page.getByRole('button', { name: 'Activate' })).toBeVisible();
  await page.goto('/settings/banks');
  await expect(page.getByText(`Test bank ${mark}`)).toBeVisible();
  await everywhere(admin, '/settings/banks', 'banks', 'بینک', async (p) => { await expect(p.locator('main')).toContainText(`BK${mark}`); });
});

test('FR-KRN-DOC-04 a file whose time is over is put under legal hold and released; a rule that destroys files needs a tick', async () => {
  const page = admin.page;
  await page.goto('/organization/companies');
  await page.getByRole('button', { name: `OWN${mark}` }).click();
  await page.locator('input[type="file"]').first().setInputFiles({ name: `logo-${mark}.png`, mimeType: 'image/png', buffer: Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==', 'base64') });
  await expect(page.getByRole('button', { name: 'Replace the file' })).toBeVisible();
  await page.goto('/settings/files');
  await page.getByRole('tab', { name: 'How long files are kept' }).click();
  await page.getByRole('button', { name: /^New/ }).click();
  await field(page, 'Type of file').fill('company_logo');
  await field(page, 'Keep for this many months').fill('0');
  await pick(page, dialog(page), /What happens afterwards$/, 'Destroy the file');
  await dialog(page).getByRole('button', { name: 'Save this rule' }).click();
  await expect(dialog(page)).toContainText('Tick this first.');
  await accessible(page, 'a rule that destroys files');
  await shot(page, 'files-rule-destroy-en-light-1280');
  await pick(page, dialog(page), /What happens afterwards$/, 'A person decides');
  await dialog(page).getByRole('button', { name: 'Save', exact: true }).click();
  await expect(dialog(page)).toBeHidden();
  await expect(page.getByRole('row').filter({ hasText: 'company_logo' })).toBeVisible();

  await page.getByRole('tab', { name: 'Due for review' }).click();
  const file = page.getByRole('row').filter({ hasText: `logo-${mark}` });
  await expect(file).toBeVisible();
  await file.getByRole('button', { name: /^Put under legal hold/ }).click();
  await dialog(page).getByRole('textbox').fill(`Court case ${mark}`);
  await dialog(page).getByRole('button', { name: 'Put under legal hold' }).click();
  await expect(dialog(page)).toBeHidden();
  await expect(file).toHaveCount(0);
  await page.getByRole('tab', { name: 'Under legal hold' }).click();
  await expect(page.getByRole('row').filter({ hasText: `Court case ${mark}` })).toBeVisible();
  await everywhere(admin, '/settings/files', 'files-kept', 'فائلوں کو محفوظ رکھنا', async (p) => {
    await p.getByRole('tab', { name: 'قانونی روک میں' }).click();
    await expect(p.locator('main')).toContainText(`Court case ${mark}`);
  });
  await page.getByRole('row').filter({ hasText: `Court case ${mark}` }).getByRole('button', { name: /^Release/ }).click();
  await dialog(page).getByRole('button', { name: 'Release', exact: true }).click();
  await expect(page.getByRole('row').filter({ hasText: `Court case ${mark}` })).toHaveCount(0);

  // A file is found by its name and held before any rule comes to it (R-3089).
  await page.getByRole('tab', { name: 'Find a file' }).click();
  await field(page, 'Part of the file name').fill(`logo-${mark}`);
  await page.getByRole('button', { name: 'Search', exact: true }).click();
  await accessible(page, 'find a file');
  await page.getByRole('button', { name: `Put under legal hold: logo-${mark}.png` }).click();
  await dialog(page).getByRole('textbox').fill(`legal.dept: letter ${mark}`);
  await dialog(page).getByRole('button', { name: 'Put under legal hold' }).click();
  await expect(page.getByText('No such file is found that you may read and that is not held already')).toBeVisible();
  await page.getByRole('tab', { name: 'Under legal hold' }).click();
  await expect(page.getByRole('row').filter({ hasText: `"legal.dept: letter ${mark}"` })).toBeVisible();
  noProblems(page);
});

test('R-3085 an administrator of one company of two reads the rules of keeping and the banks, and is told who may change them', async ({ browser }) => {
  const one = await person(browser, { permissions: [], companies: [`OWN${mark}`], removeBaseline: true, baselineRole: 'tenant_admin', displayName: 'Omar One' });
  const page = one.page;
  await page.goto('/settings/files');
  await page.getByRole('tab', { name: 'How long files are kept' }).click();
  await expect(page.locator('main')).toContainText('for all companies');
  await expect(page.getByRole('row').filter({ hasText: 'company_logo' })).toBeVisible();
  await expect(page.getByRole('button', { name: /^New/ })).toHaveCount(0);
  await page.getByRole('row').filter({ hasText: 'company_logo' }).getByText('company_logo').click();
  await expect(dialog(page)).toHaveCount(0);
  await accessible(page, 'rules of keeping, read only');
  await page.goto('/settings/banks');
  await expect(page.locator('main')).toContainText('for all companies');
  await expect(page.getByText(`Test bank ${mark}`)).toBeVisible();
  await expect(page.getByRole('button', { name: /^New/ })).toHaveCount(0);
  await accessible(page, 'banks, read only');
  noProblems(page);
  await one.context.close();
});
