// Insurance, medical claims and raise rounds end to end (G8, CR-236; FR-HRM-CMP-05, FR-HRM-CMP-02, GHR-06, NFR-11, NFR-12): real API host, real access engine with the shipped roles, real PostgreSQL. HR, who may
// not read pay components, makes a plan with a deduction, a yearly limit and the way its claims are paid; an employee sends a bill with its receipt; HR sees both and pays less with a reason; the employee
// reads it. Then the round of raises with who takes part and its percentages. Amounts are made up. Each page at 360 pixels and right to left in Urdu, scanned.
import { expect, test, type Page } from '@playwright/test';
import { accessible, display, field, fitsWidth, person, server, shot, type Person } from './support';

test.describe.configure({ mode: 'serial' });

const mark = Math.random().toString(36).slice(2, 7).toUpperCase();
const [PREMIUM, REFUND, BASIC, PLAN] = ['PRM', 'MED', 'BSC', 'OPD'].map((x) => x + mark) as [string, string, string, string];
let hr: Person;
let payroll: Person;
let me: Person;
let seed: Awaited<ReturnType<typeof server.privacySeed>>;
const dialog = (page: Page) => page.getByRole('dialog');
const today = (page: Page) => page.evaluate(() => new Date().toLocaleDateString('en-CA', { timeZone: 'Asia/Karachi' }));

async function pick(page: Page, scope: ReturnType<Page['getByRole']>, name: RegExp, option: RegExp | string) {
  await scope.getByRole('button', { name }).click();
  await page.getByRole('option', { name: option }).click();
}

async function typeDate(scope: ReturnType<Page['getByRole']>, name: RegExp, iso: string) {
  const [year, month, day] = iso.split('-') as [string, string, string];
  const group = scope.getByRole('group', { name });
  for (const [type, text] of [['day', day], ['month', month], ['year', year]] as const) {
    await group.locator(`[data-type="${type}"]`).focus();
    await group.page().keyboard.type(text);
  }
}

async function component(page: Page, code: string, kind: string, order: string, oneTime: boolean) {
  await page.goto('/payroll/components/new');
  await field(page, 'Code').fill(code);
  await page.getByRole('textbox', { name: /English/ }).fill(`Test ${code}`);
  await page.getByRole('button', { name: /Kind$/ }).click();
  await page.getByRole('option', { name: kind, exact: true }).click();
  await field(page, 'Payslip order').fill(order);
  if (oneTime) await page.getByRole('switch', { name: /One time/i }).click({ force: true });
  await page.getByRole('button', { name: 'Create', exact: true }).click();
  await page.getByRole('button', { name: 'New version' }).click();
  await typeDate(dialog(page), /Applies from/, '2020-01-01');
  if (oneTime) await pick(page, dialog(page), /Calculation/, 'Entered for each period');
  await dialog(page).getByRole('button', { name: 'Save the version' }).click();
  await expect(dialog(page)).toBeHidden();
}

async function onAPhone(page: Page, name: string, ready: () => Promise<void>) {
  const size = page.viewportSize()!;
  await page.setViewportSize({ width: 360, height: 780 });
  await fitsWidth(page);
  await shot(page, `${name}-en-360`);
  await display(page.context(), { language: 'ur' });
  await page.reload();
  await expect(page.locator('html')).toHaveAttribute('dir', 'rtl');
  await ready();
  await fitsWidth(page);
  await accessible(page, `${name} ur`);
  await shot(page, `${name}-ur-360`);
  await display(page.context(), { language: 'en' });
  await page.setViewportSize(size);
  await page.reload();
  await expect(page.locator('html')).toHaveAttribute('dir', 'ltr');
}

test.beforeAll(async ({ browser }) => {
  hr = await person(browser, { permissions: ['org.org_units.read', 'org.branches.read', 'org.locations.read', 'org.companies.read'], baselineRole: 'hr_admin', displayName: 'Hina Hr' });
  payroll = await person(browser, { permissions: ['org.companies.read'], baselineRole: 'payroll_manager', displayName: 'Parveen Payroll' });
  me = await person(browser, { permissions: [], baselineRole: 'employee', displayName: 'Emad Employee' });
  seed = await server.privacySeed(me.username);
});
test.afterAll(async () => { for (const p of [hr, payroll, me]) await p.context.close(); });

test('A12 FR-HRM-CMP-05 HR makes a plan with a deduction, a yearly limit and the way claims are paid, and enrols an employee', async () => {
  test.setTimeout(180_000);
  await component(payroll.page, PREMIUM, 'Deduction', '80', true);
  await component(payroll.page, REFUND, 'Reimbursement', '81', true);
  await component(payroll.page, BASIC, 'Earning', '82', false);
  const page = hr.page;
  await page.goto('/payroll/benefits');
  await page.getByRole('button', { name: 'New plan' }).click();
  await field(page, 'Code').fill(PLAN);
  await dialog(page).getByRole('textbox', { name: /^Name/ }).fill('Test staff medical');
  await pick(page, dialog(page), /Pay component for the employee's premium/, new RegExp(PREMIUM));
  await dialog(page).getByRole('textbox', { name: 'Yearly limit', exact: true }).fill('50,000');
  await pick(page, dialog(page), /The benefit year starts in/, 'January');
  await pick(page, dialog(page), /How approved claims are paid/, 'By the company, in a payment run');
  await pick(page, dialog(page), /Pay component that carries the claims/, new RegExp(REFUND));
  await accessible(page, 'new benefit plan');
  await shot(page, 'benefits-plan-en-light-1280');
  await dialog(page).getByRole('button', { name: 'Create plan' }).click();
  await expect(dialog(page)).toBeHidden();
  await expect(page.getByRole('table', { name: 'Benefit plans' })).toContainText('By the company, in a payment run');
  await onAPhone(page, 'benefits-plans', async () => { await expect(page.getByRole('table')).toContainText(PLAN); });

  await page.getByRole('tab', { name: 'Enrolments' }).click();
  await page.getByRole('button', { name: 'Enrol an employee' }).click();
  await dialog(page).getByRole('combobox', { name: /Employee number/ }).fill(seed.number);
  await page.getByRole('option', { name: new RegExp(seed.number) }).click();
  await pick(page, dialog(page), /^Plan|Plan$/, /Test staff medical/);
  await typeDate(dialog(page), /Covered from/, `${(await today(page)).slice(0, 4)}-01-01`);
  await dialog(page).getByRole('button', { name: 'Enrol', exact: true }).click();
  await expect(dialog(page)).toBeHidden();
  await expect(page.getByRole('table', { name: 'Enrolments' })).toContainText(seed.number);
});

test('B42 GHR-06 a bill with its receipt is sent, decided with a reason, and read again by the person', async () => {
  test.setTimeout(180_000);
  const mine = me.page;
  await mine.goto('/me/benefits');
  await expect(mine.getByRole('table', { name: 'Enrolments' })).toContainText('50,000');
  await mine.getByRole('button', { name: 'Submit a claim' }).click();
  await typeDate(dialog(mine), /Date of treatment/, await today(mine));
  await dialog(mine).getByRole('textbox', { name: /Amount claimed/ }).fill('1,250.50');
  await mine.getByTestId('proof-input').setInputFiles({ name: 'hospital-bill.png', mimeType: 'image/png', buffer: Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==', 'base64') });
  await accessible(mine, 'own claim');
  await dialog(mine).getByRole('button', { name: 'Submit claim' }).click();
  await expect(dialog(mine)).toBeHidden();
  await expect(mine.getByRole('table', { name: 'Claims' })).toContainText('Waiting for a decision');

  const page = hr.page;
  await page.goto('/payroll/benefits');
  await page.getByRole('tab', { name: 'Claims' }).click();
  await page.getByRole('button', { name: new RegExp(`^Open claim ${seed.number}`) }).click();
  await expect(dialog(page)).toContainText('hospital-bill.png');
  await expect(dialog(page)).toContainText('of the yearly limit of');
  await dialog(page).getByRole('textbox', { name: 'Amount approved' }).fill('1000');
  await dialog(page).getByRole('textbox', { name: 'Reason' }).fill('Test: the pharmacy bill is not covered');
  await accessible(page, 'claim to decide');
  await shot(page, 'benefits-claim-en-light-1280');
  await dialog(page).getByRole('button', { name: 'Approve' }).click();
  await expect(dialog(page)).toBeHidden();
  await expect(page.getByRole('table', { name: 'Claims' })).toContainText('Approved, waiting for the payment');
  await page.getByRole('button', { name: new RegExp(`^Open claim ${seed.number}`) }).click();
  await expect(dialog(page).getByRole('button', { name: 'Mark paid' })).toHaveCount(0); // the payment run says so

  await mine.reload();
  await mine.getByRole('button', { name: /^Open claim/ }).click();
  await expect(dialog(mine)).toContainText('the pharmacy bill is not covered');
  await expect(dialog(mine)).toContainText('hospital-bill.png');
  await expect(mine.getByTestId('proof-input')).toHaveCount(0);
  await accessible(mine, 'own claim decided');
  await mine.keyboard.press('Escape');
  await onAPhone(mine, 'my-benefits', async () => { await expect(mine.getByRole('table').first()).toBeVisible(); });
  expect(await mine.evaluate(() => JSON.stringify({ ...localStorage, ...sessionStorage }) + document.title + location.href)).not.toMatch(/pharmacy|1,?250|hospital/);
});

test('B41 FR-HRM-CMP-02 a round of raises says who takes part and what each rating suggests', async () => {
  const page = hr.page;
  await page.goto('/payroll/increments');
  await page.getByRole('button', { name: 'New cycle' }).click();
  await dialog(page).getByRole('textbox', { name: /^Name/ }).fill(`Test round ${mark}`);
  await typeDate(dialog(page), /Effective from/, await today(page));
  await pick(page, dialog(page), /Pay component raised/, BASIC);
  await dialog(page).getByRole('button', { name: 'Add a condition' }).click();
  await dialog(page).getByRole('textbox', { name: 'Another rating' }).fill('5');
  await dialog(page).getByRole('button', { name: 'Add the rating' }).click();
  await dialog(page).getByRole('textbox', { name: 'Rating 5, percent' }).fill('7.5');
  await accessible(page, 'raise round');
  await shot(page, 'raise-round-en-light-1280');
  await dialog(page).getByRole('button', { name: /^Remove the condition/ }).click();
  await dialog(page).getByRole('button', { name: 'Create cycle' }).click();
  await expect(dialog(page)).toBeHidden();
  await expect(page.getByText(/Everybody employed in the company with pay in the component takes part/)).toBeVisible();
  await page.getByRole('button', { name: `Change Test round ${mark}` }).click();
  await expect(dialog(page).getByRole('textbox', { name: 'Rating 5, percent' })).toHaveValue('7.5');
});
