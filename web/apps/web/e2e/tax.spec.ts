// The income tax screens of S1.36b end to end (FR-HRM-PAY-19, PAY-21, NFR-11, NFR-12): real API host, real access engine, real PostgreSQL. A payroll officer opens the declarations queue, the
// statutory tables (with the note that the product supplies no tax value) and the preview in English and Urdu (light and dark) at 360 and 1280 pixels: no sideways scroll, right to left in Urdu, a
// name for every state and no serious axe finding. An employee with an employment opens "My tax declarations": with no tax rule set up it says so (or shows the form when a rule applies).
// No tax value is entered anywhere (AS-4).
import { expect, test } from '@playwright/test';
import { accessible, display, fitsWidth, noProblems, openPage, PASSWORD, person, server, shot } from './support';

test.describe.configure({ mode: 'serial' });

const OFFICER = [
  'hrm.tax_declarations.read', 'hrm.pay.tax.verify', 'hrm.statutory_tables.read', 'hrm.statutory_tables.create', 'hrm.pay.tax.preview', 'hrm.pay_runs.read', 'org.companies.read',
];
const EMPLOYEE = ['hrm.tax_declarations.declare', 'hrm.persons.read', 'hrm.employments.read', 'org.companies.read'];

test('FR-HRM-PAY-19 FR-HRM-PAY-21 the income tax screen opens in English and Urdu with nothing to scroll sideways and no serious axe finding', async ({ browser }) => {
  const user = await person(browser, { permissions: OFFICER, displayName: 'Tara Tax' });
  await user.context.close();
  const tabs = [
    { name: { en: 'Declarations', ur: 'اعلامیے' }, key: 'declarations' },
    { name: { en: 'Tables', ur: 'جدولیں' }, key: 'tables' },
    { name: { en: 'Preview', ur: 'پیشگی جائزہ' }, key: 'preview' },
  ];
  for (const language of ['en', 'ur'] as const) {
    for (const scheme of ['light', 'dark'] as const) {
      const context = await browser.newContext({ colorScheme: scheme, viewport: { width: 1280, height: 900 } });
      await display(context, { language });
      const page = await openPage(context);
      await page.goto('/sign-in');
      await page.locator('input[name="username"]').fill(user.username);
      await page.locator('input[name="password"]').fill(PASSWORD);
      await page.locator('button[type="submit"]').click();
      await expect(page.locator('.erp-shell main h1')).toBeVisible();
      for (const width of [360, 1280] as const) {
        await page.setViewportSize({ width, height: 900 });
        await page.goto('/payroll/tax');
        await expect(page.locator('main h1').first()).toBeVisible();
        expect(await page.evaluate(() => document.documentElement.dir)).toBe(language === 'ur' ? 'rtl' : 'ltr');
        for (const tab of tabs) {
          await page.getByRole('tab', { name: tab.name[language] }).click();
          await expect(page.locator('main [aria-busy="true"]')).toHaveCount(0);
          await fitsWidth(page).catch((e: Error) => { throw new Error(`${tab.key} ${language} ${scheme} ${width}: ${e.message}`); });
          if (width === 1280) {
            await accessible(page, `tax ${tab.key} ${language} ${scheme}`);
            await shot(page, `tax-${tab.key}-${language}-${scheme}-${width}`);
          }
        }
      }
      noProblems(page);
      await context.close();
    }
  }
});

test('FR-HRM-PAY-19 the queue starts with declarations sent for verification and the tables say no value is supplied', async ({ browser }) => {
  const user = await person(browser, { permissions: OFFICER, displayName: 'Tara Tax Two' });
  const page = user.page;
  await page.goto('/payroll/tax');
  await expect(page.getByRole('button', { name: /Status/ })).toContainText('Sent for verification');
  await expect(page.getByText('No declarations with this status.').or(page.getByRole('table', { name: 'Tax declarations' }))).toBeVisible();
  await page.getByRole('tab', { name: 'Tables' }).click();
  await expect(page.getByText('The product supplies no tax values')).toBeVisible();
  await page.getByRole('button', { name: 'New version' }).click();
  const dialog = page.getByRole('dialog', { name: 'New table version' });
  await expect(dialog).toBeVisible();
  await accessible(page, 'tax new table version dialog');
  await dialog.getByRole('button', { name: 'Save the version' }).click();
  await expect(dialog.getByText(/Some values are missing/)).toBeVisible();
  await page.keyboard.press('Escape');
  noProblems(page);
  await user.context.close();
});

test('FR-HRM-PAY-19 an employee opens My tax declarations in English and Urdu: no rule yet, or the form', async ({ browser }) => {
  const employee = await person(browser, { permissions: EMPLOYEE, displayName: 'Emad Employee' });
  await server.attendanceSeed(employee.username);
  const page = employee.page;
  await page.goto('/me/tax');
  await expect(page.getByRole('heading', { name: 'My tax declarations', level: 1 })).toBeVisible();
  const state = page.getByText('No tax rule applies to you yet').or(page.getByRole('heading', { name: /^Tax year / }));
  await expect(state.first()).toBeVisible();
  await accessible(page, 'my tax en');
  await shot(page, 'tax-my-en-1280');
  await employee.context.close();

  const context = await browser.newContext({ viewport: { width: 360, height: 900 } });
  await display(context, { language: 'ur' });
  const urdu = await openPage(context);
  await urdu.goto('/sign-in');
  await urdu.locator('input[name="username"]').fill(employee.username);
  await urdu.locator('input[name="password"]').fill(PASSWORD);
  await urdu.locator('button[type="submit"]').click();
  await expect(urdu.locator('.erp-shell main h1')).toBeVisible();
  await urdu.goto('/me/tax');
  await expect(urdu.getByRole('heading', { name: 'میرے ٹیکس اعلامیے', level: 1 })).toBeVisible();
  await expect(urdu.getByText('ابھی آپ پر کوئی ٹیکس قاعدہ لاگو نہیں').or(urdu.getByRole('heading', { name: /^ٹیکس سال / })).first()).toBeVisible();
  expect(await urdu.evaluate(() => document.documentElement.dir)).toBe('rtl');
  await fitsWidth(urdu);
  await accessible(urdu, 'my tax ur');
  await shot(urdu, 'tax-my-ur-360');
  noProblems(urdu);
  await context.close();
});
