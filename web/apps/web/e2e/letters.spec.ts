// The letter screens of S1.24b end to end (FR-HRM-DOC-04, DOC-05, DOC-07, NFR-11, NFR-12): real API host, real access engine, real PostgreSQL. HR opens the letters screen (letters and letter types) and the
// employee opens "Letters and policies to acknowledge", in English and Urdu (light and dark) at 360, 768 and 1280 pixels: no sideways scroll, right to left in Urdu, a name and a way in for every state, no
// serious axe finding. The draft dialog is opened and checked, and a person without the rights sees the denied state.
import { expect, test } from '@playwright/test';
import { accessible, display, fitsWidth, noProblems, openPage, PASSWORD, person, shot } from './support';

test.describe.configure({ mode: 'serial' });

const HR = [
  'hrm.employee_letters.read', 'hrm.employee_letters.create', 'hrm.employee_letters.update', 'hrm.employee_letters.issue', 'hrm.employee_letters.cancel', 'hrm.letter_types.manage',
  'hrm.employee_letters.acknowledge', 'hrm.letter_requests.create', 'hrm.employments.read', 'hrm.persons.read', 'org.companies.read',
];

test('FR-HRM-DOC-05 the letter screens open in English and Urdu at three widths with nothing to scan or scroll sideways', async ({ browser }) => {
  const user = await person(browser, { permissions: HR, displayName: 'Hira Letters' });
  await user.context.close();
  const screens = [
    { path: '/people/letters', name: 'letters', ready: 'main [role="tablist"]' },
    { path: '/me/letters', name: 'mine', ready: 'main h1' },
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
      for (const width of [360, 768, 1280] as const) {
        await page.setViewportSize({ width, height: 900 });
        for (const screen of screens) {
          await page.goto(screen.path);
          await expect(page.locator(screen.ready).first()).toBeVisible();
          await expect(page.locator('main [aria-busy="true"]')).toHaveCount(0);
          expect(await page.evaluate(() => document.documentElement.dir)).toBe(language === 'ur' ? 'rtl' : 'ltr');
          await fitsWidth(page).catch((e: Error) => { throw new Error(`${screen.name} ${language} ${scheme} ${width}: ${e.message}`); });
          if (width === 1280) {
            await accessible(page, `letters ${screen.name} ${language} ${scheme}`);
            await shot(page, `letters-${screen.name}-${language}-${scheme}-${width}`);
          }
        }
      }

      noProblems(page);
      await context.close();
    }
  }
});

test('FR-HRM-DOC-04 HR can open the draft dialog and the letter types, and nothing is drafted until the employee and the type are chosen', async ({ browser }) => {
  const user = await person(browser, { permissions: HR, displayName: 'Hira Letters Two' });
  const page = user.page;
  await page.goto('/people/letters');
  await expect(page.getByRole('tab', { name: 'Letters' })).toBeVisible();
  await expect(page.getByText('No letters')).toBeVisible();
  await page.getByRole('button', { name: 'Draft a letter' }).click();
  await expect(page.getByRole('dialog')).toBeVisible();
  await expect(page.getByRole('button', { name: 'Draft', exact: true })).toBeDisabled();
  // G9 (R-3301, R-3306): the dialog says what becomes of the salary and that a warning needs HR's own words.
  const kind = async (name: string) => { await page.getByRole('dialog').getByRole('button', { name: /Letter type/ }).click(); await page.getByRole('option', { name, exact: true }).click(); };
  await kind('Salary certificate');
  await expect(page.getByText('This letter states the salary, which you may not see. Ask payroll to make it.')).toBeVisible();
  await kind('Offer letter');
  await expect(page.getByText(/the letter is made without the amount/)).toBeVisible();
  await kind('Warning letter');
  await expect(page.getByText(/cannot be sent or issued without your words/)).toBeVisible();
  await page.getByRole('textbox', { name: /Your own words/ }).fill('Late on three days in November.');
  await accessible(page, 'letters draft dialog');
  await page.keyboard.press('Escape');
  await page.getByRole('tab', { name: 'Letter types' }).click();
  await expect(page.getByRole('region', { name: 'Letter types' })).toBeVisible();
  await expect(page.getByRole('cell', { name: 'Experience letter', exact: true })).toBeVisible();
  await expect(page.getByRole('button', { name: /Salary certificate: states the salary/ })).toContainText('Always');
  await expect(page.getByRole('button', { name: /Final settlement statement: states the salary/ })).toHaveCount(0);
  // A type says who handles it (X3, R-3353): a warning is HR's alone and states no salary.
  await expect(page.getByRole('button', { name: /Warning letter: handled by/ })).toContainText('HR only');
  await expect(page.getByRole('button', { name: /Warning letter: states the salary/ })).toHaveCount(0);
  await accessible(page, 'letters types');
  noProblems(page);
  await user.context.close();
});

test('FR-HRM-DOC-05 a person without the rights sees the denied states and the employee page opens empty', async ({ browser }) => {
  const nobody = await person(browser, { permissions: ['hrm.employee_letters.read'], displayName: 'Nobody Letters' });
  await nobody.page.goto('/people/letters');
  await expect(nobody.page.getByRole('heading', { name: 'You cannot open this page' })).toBeVisible();
  await nobody.page.goto('/me/letters');
  await expect(nobody.page.getByRole('heading', { name: 'You cannot open this page' })).toBeVisible();
  noProblems(nobody.page);
  await nobody.context.close();

  const employee = await person(browser, { permissions: ['hrm.employee_letters.read', 'hrm.employee_letters.acknowledge'], displayName: 'Employee Letters' });
  await employee.page.goto('/me/letters');
  await expect(employee.page.getByText('No letters')).toBeVisible();
  await accessible(employee.page, 'letters mine empty');
  noProblems(employee.page);
  await employee.context.close();
});
