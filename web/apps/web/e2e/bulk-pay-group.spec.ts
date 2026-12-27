// One pay group for many employees through the pages alone (slice S1.87b; FR-HRM-EMP-12, FR-HRM-PAY-01, FR-XM-32): real API host, real access engine, real PostgreSQL, shipped roles only. HR hires two people without a
// pay group, chooses the group for the whole unit, sees by name who would change, and sends it; a second HR administrator sees the same people under the task and approves; HR applies it and later puts it back the same way.
import { expect, test, type Browser, type Locator, type Page } from '@playwright/test';
import { accessible, display, field, fitsWidth, noProblems, openPage, PASSWORD, person, server, shot } from './support';

test.describe.configure({ mode: 'serial' });

const mark = Math.random().toString(36).slice(2, 7).toUpperCase();
const [GROUP, PAYGROUP, NAMES] = [`G${mark}`, `Monthly ${mark}`, [`Amna${mark}`, `Bilal${mark}`]];
const who = (browser: Browser, baselineRole: string, displayName: string) => person(browser, { permissions: [], baselineRole, displayName });
const english = (page: Page) => page.getByRole('textbox', { name: /English/ });
let maker = '';
let made = '';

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

async function hire(page: Page, name: string, joined: string) {
  const form = page.getByRole('main');
  const next = () => page.getByRole('button', { name: 'Next', exact: true }).click();
  await page.goto('/people/employees/new');
  await field(page, 'First name').fill(name);
  await field(page, 'Last name').fill('Unpaid');
  await pick(form, /Gender/, /Female/);
  await typeDate(form, /Date of birth/, '1990-02-11');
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
  await field(page, 'Title').fill('Clerk');
  await next();
  await next();
  await page.getByRole('button', { name: 'Hire', exact: true }).click();
  await expect(page.getByRole('heading', { name: `${name} Unpaid`, level: 1 })).toBeVisible();
  return new URL(page.url()).pathname;
}

async function approve(page: Page, title: RegExp) {
  await page.goto('/approvals');
  await page.getByRole('button', { name: title }).first().click();
  const card = page.getByRole('region', { name: 'What would change' });
  for (const name of NAMES) await expect(card.getByRole('row', { name: new RegExp(name) })).toBeVisible();
  await expect(card).toContainText(PAYGROUP);
  await accessible(page, 'approval of a bulk update');
  await shot(page, 'bulk-pay-group-approval-en-light-1280');
  await page.getByRole('button', { name: 'Take this request' }).click();
  await page.getByRole('group', { name: 'Your decision' }).getByRole('button', { name: 'Approve' }).click();
  await page.getByRole('dialog').getByRole('button', { name: /^Approve/ }).click();
  await expect(page.getByRole('button', { name: title })).toHaveCount(0);
}

test('S1.87b FR-HRM-EMP-12 FR-HRM-PAY-01 FR-XM-32 a unit without a pay group is put into one: preview by name, a second person approves, applied, and changed back', async ({ browser }) => {
  test.setTimeout(300_000);
  const [admin, payroll] = [await who(browser, 'tenant_admin', 'Adil Admin'), await who(browser, 'payroll_manager', 'Mina Maker')];
  const [hr, second] = [await who(browser, 'hr_admin', 'Hina Hr'), await who(browser, 'hr_admin', 'Hamid Hr')];
  maker = hr.username;
  const [y, m] = new Date(await server.now()).toLocaleDateString('en-CA', { timeZone: 'Asia/Karachi' }).split('-').map(Number) as [number, number];
  const first = (back: number) => new Date(Date.UTC(y, m - 1 - back, 1)).toISOString().slice(0, 10);

  let page = admin.page;
  await page.goto('/organization/org-units/types/new');
  await field(page, 'Code').fill(`T${mark}`);
  await english(page).fill(`Department ${mark}`);
  await page.getByRole('button', { name: 'Create', exact: true }).click();
  await expect(page).not.toHaveURL(/new$/);
  await page.goto('/organization/org-units/new');
  await field(page, 'Code').fill(`U${mark}`);
  await english(page).fill(`Team ${mark}`);
  await pick(page.getByRole('main'), /Unit type/, new RegExp(`Department ${mark}`));
  await page.getByRole('button', { name: 'Create', exact: true }).click();
  await expect(page).not.toHaveURL(/new$/);
  page = payroll.page;
  await page.goto('/payroll/pay-groups/new');
  await field(page, 'Code').fill(GROUP);
  await english(page).fill(PAYGROUP);
  await pick(page.getByRole('main'), /Frequency/, 'Monthly');
  await field(page, 'Tax year start month').fill('7');
  await page.getByRole('button', { name: 'Create', exact: true }).click();
  await expect(page).not.toHaveURL(/new$/);

  page = hr.page;
  const profile = await hire(page, NAMES[0]!, first(3));
  await hire(page, NAMES[1]!, first(2));

  // HR starts from the employee list; nothing is typed but the day.
  await page.goto('/people/employees');
  await page.getByRole('button', { name: 'Pay group for many' }).click();
  const form = page.getByRole('region', { name: 'New change' });
  await pick(form, /Pay group/, PAYGROUP);
  await pick(form, /Unit/, `Team ${mark}`);
  await typeDate(form, /^From/, first(0));
  await accessible(page, 'pay group for many employees');
  await shot(page, 'bulk-pay-group-form-en-light-1280');
  await form.getByRole('button', { name: 'Show who would change' }).click();
  const people = page.getByRole('table', { name: 'Who is changed' });
  await expect(people.getByRole('row')).toHaveCount(3);
  for (const name of NAMES) await expect(people.getByRole('row', { name: new RegExp(`${name}.*No pay group.*Will change`) })).toBeVisible();
  made = new URL(page.url()).pathname;
  await page.getByRole('button', { name: 'Send for approval' }).click();
  await expect(page.getByText('Waiting for approval')).toBeVisible();
  await expect(page.getByRole('button', { name: 'Apply the change' })).toHaveCount(0);

  await approve(second.page, /Open Bulk update of/);
  await page.reload();
  await page.getByRole('button', { name: 'Apply the change' }).click();
  await expect(people.getByRole('row', { name: /Changed$/ })).toHaveCount(2);
  await accessible(page, 'bulk update applied');
  const employment = () => page.getByRole('tab', { name: 'Employment', exact: true }).click();
  await page.goto(profile);
  await employment();
  await expect(page.getByRole('main')).toContainText(PAYGROUP);

  // A mistake is put right the same way: everybody goes back to no pay group, after the second person agreed.
  await page.goto(made);
  await page.getByRole('button', { name: 'Change back' }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Send for approval' }).click();
  await expect(page.getByText('Change back waits for approval')).toBeVisible();
  await approve(second.page, /Open Rollback of the bulk update/);
  await page.reload();
  await page.getByRole('button', { name: 'Change everybody back' }).click();
  await expect(people.getByRole('row', { name: /Changed back$/ })).toHaveCount(2);
  await expect(page.getByRole('main').locator('dl')).toContainText('People changed2');
  await page.goto(profile);
  await employment();
  await expect(page.getByRole('main')).toContainText('No pay group');
  await expect(page.getByRole('main')).not.toContainText(PAYGROUP);
  for (const p of [admin, payroll, hr, second]) { noProblems(p.page); await p.context.close(); }
});

test('NFR-11 NFR-12 the pages of the bulk change in English and Urdu at three widths', async ({ browser }) => {
  test.setTimeout(180_000);
  for (const language of ['en', 'ur'] as const) {
    const context = await browser.newContext({ colorScheme: language === 'ur' ? 'dark' : 'light', viewport: { width: 1280, height: 900 } });
    await display(context, { language });
    const page = await openPage(context);
    await page.goto('/sign-in');
    await page.locator('input[name="username"]').fill(maker);
    await page.locator('input[name="password"]').fill(PASSWORD);
    await page.locator('button[type="submit"]').click();
    await expect(page.locator('.erp-shell main h1')).toBeVisible();
    for (const width of [360, 768, 1280] as const) {
      await page.setViewportSize({ width, height: 900 });
      for (const [name, path] of [['start', '/people/employees/bulk'], ['page', made]] as const) {
        await page.goto(path);
        await expect(page.locator('main table').first()).toBeVisible();
        await expect(page.locator('main [aria-busy="true"]')).toHaveCount(0);
        expect(await page.evaluate(() => document.documentElement.dir)).toBe(language === 'ur' ? 'rtl' : 'ltr');
        await fitsWidth(page).catch((e: Error) => { throw new Error(`${name} ${language} ${width}: ${e.message}`); });
        if (width !== 768) { await accessible(page, `bulk ${name} ${language} ${width}`); await shot(page, `bulk-pay-group-${name}-${language}-${width}`); }
      }
    }
    noProblems(page);
    await context.close();
  }
});
