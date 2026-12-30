// Four functions the server had without a page (slice S1.100; FR-HRM-SSP-01, FR-HRM-EMP-06, FR-HRM-REC-12, FR-HRM-LON-04, FR-HRM-ATT-07): real API host, real access engine with the shipped roles, real
// PostgreSQL. An employee sees their own account and one full number for a short time; HR reads a candidate's consents; HR holds and moves an installment and reads why, the borrower no word of it; HR changes
// a draft roster, once with an answer that gets lost. Each page at 360 pixels and right to left in Urdu, scanned.
import { expect, test, type Page } from '@playwright/test';
import { accessible, display, field, fitsWidth, noProblems, person, server, shot, type Person } from './support';

test.describe.configure({ mode: 'serial' });

let hr: Person;
let payroll: Person; // the shipped HR Admin sees no salary data, so holds an installment only through somebody who does
let me: Person;
let seed: Awaited<ReturnType<typeof server.lastFunctionsSeed>>;
const dialog = (page: Page) => page.getByRole('dialog');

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
  hr = await person(browser, { permissions: ['org.org_units.read', 'org.companies.read'], baselineRole: 'hr_admin', displayName: 'Hina Hr' });
  payroll = await person(browser, { permissions: [], baselineRole: 'payroll_manager', displayName: 'Parveen Payroll' });
  me = await person(browser, { permissions: [], baselineRole: 'employee', displayName: 'Emad Employee' });
  await server.privacySeed(me.username);
  seed = await server.lastFunctionsSeed(me.username);
  await server.orgStructure(`lf${Math.random().toString(36).slice(2, 7)}`);
});
test.afterAll(async () => { for (const p of [hr, payroll, me]) await p.context.close(); });

test('FR-HRM-SSP-01 FR-HRM-EMP-06 my own account: masked, in full on a press, gone again', async () => {
  const page = me.page;
  await page.goto('/me/profile');
  const card = page.getByRole('region', { name: 'Accounts your pay goes to' });
  await expect(card.getByText(seed.bank)).toBeVisible();
  await expect(page.locator('body')).not.toContainText(seed.iban);
  await expect(card.getByRole('button', { name: 'Ask for a new account' })).toBeVisible();
  await accessible(page, 'own accounts');

  await card.getByRole('button', { name: 'Show the full number' }).press('Enter');
  await expect(card.getByText(seed.iban)).toBeVisible();
  await expect(card.getByText(seed.number, { exact: true })).toBeVisible();
  await accessible(page, 'own account in full');
  await page.context().clock.runFor(16_000); // the setting's 15 seconds
  await expect(page.locator('body')).not.toContainText(seed.iban);

  // Shown again, then the page is left inside the application and opened anew: masked, and nothing in the browser's storage or the address.
  await card.getByRole('button', { name: 'Show the full number' }).click();
  await expect(card.getByText(seed.iban)).toBeVisible();
  await page.getByRole('link', { name: 'My requests' }).first().click();
  await expect(page.getByRole('heading', { name: 'My requests', level: 1 })).toBeVisible();
  await expect(page.locator('body')).not.toContainText(seed.iban);
  await page.goBack();
  await expect(card.getByText(seed.bank)).toBeVisible();
  await expect(page.locator('body')).not.toContainText(seed.iban);
  expect(await page.evaluate(() => JSON.stringify({ ...localStorage, ...sessionStorage }) + location.href + document.title)).not.toContain(seed.number);
  await onAPhone(page, 'last-own-account', () => expect(page.getByRole('button', { name: 'مکمل نمبر دکھائیں' })).toBeVisible());
  noProblems(page);
});

test('FR-HRM-MOB-62 FR-HRM-EMP-06 FR-XM-32 I ask for a second account for a quarter of my pay; HR approves it, nobody else can', async () => {
  const page = me.page;
  const number = `77${Math.random().toString().slice(2, 12)}`;
  await page.goto('/me/profile');
  const card = page.getByRole('region', { name: 'Accounts your pay goes to' });
  await card.getByRole('button', { name: 'Ask for a new account' }).click();
  const form = dialog(page);
  await form.getByRole('button', { name: / Bank$/ }).click();
  await page.getByRole('option', { name: seed.bank }).click();
  await form.getByRole('textbox', { name: /Name on the account/ }).fill('Emad Employee');
  await form.getByRole('textbox', { name: /^Account number/ }).fill(number);
  await expect(form.getByRole('button', { name: /What happens to/ })).toBeVisible(); // the whole pay: the account before has to make room
  await accessible(page, 'ask for an account');
  await shot(page, 'own-account-ask-en-1280');
  await form.getByRole('button', { name: /What goes to this account/ }).click();
  await page.getByRole('option', { name: 'A percentage of the pay' }).click();
  await form.getByRole('textbox', { name: /^Percent/ }).fill('25');
  await form.getByRole('button', { name: 'Send the request' }).click();
  await expect(card.getByText(/waits for approval/)).toBeVisible();
  await expect(page.locator('body')).not.toContainText(number);
  await expect(card.getByRole('button', { name: 'Ask for a new account' })).toHaveCount(0);
  await accessible(page, 'own request waits');
  expect(await page.evaluate(() => JSON.stringify({ ...localStorage, ...sessionStorage }) + location.href + document.title)).not.toContain(number);

  const desk = hr.page;
  await desk.goto('/approvals/changes');
  const asked = desk.getByRole('listitem', { name: /asks to change their own payment account/ }).filter({ hasText: `****${number.slice(-4)}` });
  await expect(asked).not.toContainText(number);
  await accessible(desk, 'approval of an own account request');
  await asked.getByRole('button', { name: 'Approve' }).click();
  await dialog(desk).getByRole('button', { name: 'Approve' }).click();
  await expect(asked).toHaveCount(0);

  await page.reload();
  await expect(card.getByText('25 percent of the pay')).toBeVisible();
  await expect(card.getByText(/was approved/)).toBeVisible();
  await onAPhone(page, 'own-account-approved', () => expect(page.getByRole('button', { name: 'نئے اکاؤنٹ کی درخواست کریں' })).toBeVisible());
  noProblems(page);
  noProblems(desk);
});

test('FR-HRM-REC-12 the consents of a candidate with the notice, when given and when withdrawn', async () => {
  const page = hr.page;
  const open = async (tab: string) => {
    await page.goto('/recruitment');
    await page.getByRole('tab', { name: tab, exact: true }).click();
    await page.getByRole('row').filter({ hasText: seed.candidate }).getByRole('button', { name: /^Open/ }).click();
  };
  await open('Candidates');
  const consents = dialog(page).getByRole('list', { name: 'Consents' }).getByRole('listitem');
  await expect(consents).toHaveCount(2);
  const pool = consents.filter({ hasText: 'Being kept in the talent pool' });
  await expect(pool).toContainText('notice-1');
  await expect(pool.getByRole('definition').last()).toHaveText(/202[67]/);
  await expect(pool.getByText('Withdrawn')).toBeInViewport(); // never beyond the edge of the narrow panel
  await expect(consents.filter({ hasText: 'Handling the application' }).getByRole('definition').last()).toHaveText('No');
  await accessible(page, 'candidate consents');
  await shot(page, 'last-consents-en-1280');
  await onAPhone(page, 'last-consents', async () => {
    await page.getByRole('tab', { name: 'امیدوار', exact: true }).click();
    await page.getByRole('row').filter({ hasText: seed.candidate }).getByRole('button', { name: /کھولیں/ }).click();
    await expect(dialog(page).getByRole('list', { name: 'رضامندیاں' })).toBeVisible();
  });
  noProblems(page);
});

test('FR-HRM-LON-04 why an installment was held: payroll and HR read it, the borrower gets no word of it', async () => {
  const page = payroll.page;
  await page.goto(`/payroll/loans/${seed.loan}`);
  await expect(page.getByText('No installment of this loan was held, released or moved.')).toBeVisible();
  await page.getByRole('button', { name: 'Hold', exact: true }).first().click();
  await field(page, 'Reason').fill('Dispute about the amount');
  await dialog(page).getByRole('button', { name: 'Hold installment' }).click();
  const row = page.getByRole('region', { name: 'Installments held, released or moved' }).getByRole('row').filter({ hasText: 'Dispute about the amount' });
  await expect(row).toContainText('Held');
  await expect(row).toContainText('You');
  await accessible(page, 'loan adjustments');
  await shot(page, 'last-loan-en-1280');
  await onAPhone(page, 'last-loan', () => expect(page.getByRole('region', { name: 'روکی، چھوڑی یا منتقل کی گئی قسطیں' })).toBeVisible());

  await hr.page.goto(`/payroll/loans/${seed.loan}`);
  await expect(hr.page.getByRole('row').filter({ hasText: 'Dispute about the amount' })).toContainText('Somebody without an employee number');

  await me.page.goto(`/payroll/loans/${seed.loan}`);
  await expect(me.page.getByRole('heading', { name: new RegExp(seed.loanNo) })).toBeVisible();
  await expect(me.page.getByRole('region', { name: 'Installments' })).toBeVisible();
  await expect(me.page.getByText(/held, released or moved/)).toHaveCount(0);
  await expect(me.page.getByText('Dispute about the amount')).toHaveCount(0);
  noProblems(page);
  noProblems(me.page);
});

test('FR-HRM-ATT-07 a draft roster gets another name and unit, once with an answer that is lost', async () => {
  const page = hr.page;
  await page.goto('/time/rosters/new');
  await page.locator('#field-name input').fill('Draft week');
  for (const [name, day] of [['periodStart', '04'], ['periodEnd', '10']] as const) {
    const parts = page.locator(`#field-${name}`);
    await parts.getByRole('spinbutton', { name: /^month/ }).pressSequentially('05');
    await parts.getByRole('spinbutton', { name: /^day/ }).pressSequentially(day);
    await parts.getByRole('spinbutton', { name: /^year/ }).pressSequentially('2027');
  }
  await page.locator('main form button[type="submit"]').click();
  await expect(page.getByRole('heading', { name: 'Draft week' })).toBeVisible();

  await page.getByRole('button', { name: 'Change the roster' }).click();
  await field(page, 'Name').fill('Week with a unit');
  await dialog(page).getByRole('button', { name: /^Unit|Unit$/ }).first().click();
  await page.getByRole('option', { name: /Unit TEAM/ }).first().click();
  await accessible(page, 'change a roster');
  await shot(page, 'last-roster-en-1280');
  await dialog(page).getByRole('button', { name: 'Save' }).click();
  await expect(page.getByRole('heading', { name: 'Week with a unit' })).toBeVisible();
  await page.getByRole('button', { name: 'Change the roster' }).click();
  // The server kept it. With many units the choice is a search box, whose name stands in the field and not in the text.
  await expect.poll(async () => `${await dialog(page).innerText()} ${await dialog(page).getByRole('combobox').evaluateAll((all) => all.map((x) => (x as HTMLInputElement).value).join(' '))}`).toContain('Unit TEAM');

  // The change is carried out and its answer is lost: the page finds it when it reads again and sends nothing twice.
  let sent = 0;
  page.on('request', (r) => { if (r.method() === 'PUT' && r.url().includes('/api/hrm/rosters/')) sent++; });
  await page.evaluate(() => {
    const real = window.fetch;
    window.fetch = async (input, init) => {
      if (init?.method !== 'PUT') return real(input, init);
      window.fetch = real;
      await real(input, init);
      throw new TypeError('Failed to fetch');
    };
  });
  await field(page, 'Name').fill('Week after a lost answer');
  await dialog(page).getByRole('button', { name: 'Save' }).click();
  await expect(page.getByRole('heading', { name: 'Week after a lost answer' })).toBeVisible();
  await expect(dialog(page)).toHaveCount(0);
  expect(sent).toBe(1);
  await onAPhone(page, 'last-roster', async () => {
    await page.getByRole('button', { name: 'روسٹر تبدیل کریں' }).click();
    await expect(dialog(page)).toBeVisible();
  });
  noProblems(page);
});
