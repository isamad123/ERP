// The separation screens of S1.25b end to end (FR-HRM-ONB-03, -12, -13, -14, NFR-11, NFR-12): real API host, real access engine, real PostgreSQL. An employee opens Resign and HR opens the separations list, the
// alumni list and the probation reviews, in English and Urdu (light and dark) at 360, 768 and 1280 pixels: no sideways scroll, right to left in Urdu, a name and a way in for every state, no serious axe
// finding. The record-an-exit dialog is opened and checked, a person without an employment is refused in words, and an employee with only the baseline role cannot open the alumni or probation screens. The data of leavers and probations is
// proved by the integration tests of S1.25b (the control server has no helper that makes an employment, so the lists show their empty states here).
import { expect, test } from '@playwright/test';
import { accessible, display, fitsWidth, noProblems, openPage, PASSWORD, person, shot } from './support';

test.describe.configure({ mode: 'serial' });

const HR = [
  'hrm.separations.read', 'hrm.separations.record', 'hrm.separations.exit_data', 'hrm.separations.reverse', 'hrm.separations.submit', 'hrm.probation_records.read', 'hrm.probation_records.propose',
  'hrm.employments.read', 'hrm.persons.read', 'org.companies.read',
];

test('FR-HRM-ONB-14 the separation screens open in English and Urdu at three widths with nothing to scan or scroll sideways', async ({ browser }) => {
  const user = await person(browser, { permissions: HR, displayName: 'Hira Separations' });
  await user.context.close();
  const screens = [
    { path: '/me/resignation', name: 'resign' },
    { path: '/people/separations', name: 'separations' },
    { path: '/people/alumni', name: 'alumni' },
    { path: '/people/probations', name: 'probations' },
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
          await expect(page.locator('main h1').first()).toBeVisible();
          await expect(page.locator('main [aria-busy="true"]')).toHaveCount(0);
          expect(await page.evaluate(() => document.documentElement.dir)).toBe(language === 'ur' ? 'rtl' : 'ltr');
          await fitsWidth(page).catch((e: Error) => { throw new Error(`${screen.name} ${language} ${scheme} ${width}: ${e.message}`); });
          if (width === 1280) {
            await accessible(page, `separations ${screen.name} ${language} ${scheme}`);
            await shot(page, `separations-${screen.name}-${language}-${scheme}-${width}`);
          }
        }
      }
      noProblems(page);
      await context.close();
    }
  }
});

test('FR-HRM-ONB-03 HR sees the empty states and the record dialog sends nothing until an employee is found', async ({ browser }) => {
  const user = await person(browser, { permissions: HR, displayName: 'Hira Separations Two' });
  const page = user.page;
  await page.goto('/people/separations');
  await expect(page.getByText('No separations')).toBeVisible();
  await page.getByRole('button', { name: 'Record an exit' }).click();
  await expect(page.getByRole('dialog', { name: 'Record an exit' })).toBeVisible();
  await expect(page.getByRole('button', { name: 'Record the exit' })).toBeDisabled();
  await accessible(page, 'separations record dialog');
  await page.keyboard.press('Escape');

  await page.goto('/people/alumni');
  await expect(page.getByText('No alumni yet')).toBeVisible();
  await page.goto('/people/probations');
  await expect(page.getByText('No probations here')).toBeVisible();
  await accessible(page, 'probations empty');
  noProblems(page);
  await user.context.close();
});

test('FR-HRM-ONB-14 an employee without an employment is refused in words when resigning, and an employee with only the baseline role cannot open the alumni or probation screens', async ({ browser }) => {
  const employee = await person(browser, { permissions: ['hrm.separations.submit'], displayName: 'Employee Separations' });
  await employee.page.goto('/me/resignation');
  await expect(employee.page.getByRole('heading', { name: 'Resign from your job' })).toBeVisible();
  await employee.page.getByRole('button', { name: 'Submit my resignation' }).click();
  await expect(employee.page.getByText('There is no current employment to submit a resignation for.')).toBeVisible();
  await accessible(employee.page, 'resign refusal');
  noProblems(employee.page);
  await employee.context.close();

  const nobody = await person(browser, { displayName: 'Nobody Separations' });
  for (const path of ['/people/alumni', '/people/probations']) {
    await nobody.page.goto(path);
    await expect(nobody.page.getByRole('heading', { name: 'You cannot open this page' })).toBeVisible();
  }
  noProblems(nobody.page);
  await nobody.context.close();
});
