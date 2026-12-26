// The early salary screens of S1.82b end to end (CR-201; FR-HRM-PAY-10, PAY-15, GHR-06, NFR-11, NFR-12): real API host, real access engine, real PostgreSQL. A payroll officer opens the start
// dialog, chooses an early salary release and finds its terms with nothing preselected; an early run (seeded as rows without people, so the screens, not the arithmetic, are on show: the
// arithmetic is proved by the S1.82a integration tests) shows its early payments tab, in English and Urdu at 360 and 1280 pixels: no sideways scroll, right to left in Urdu, no serious axe finding.
import { expect, test } from '@playwright/test';
import { accessible, display, fitsWidth, noProblems, openPage, PASSWORD, person, server, shot } from './support';

test.describe.configure({ mode: 'serial' });

const PERMISSIONS = [
  'hrm.pay_runs.read', 'hrm.pay.run', 'hrm.pay.results.read', 'hrm.pay_groups.read', 'hrm.pay_periods.read', 'hrm.pay_components.read', 'hrm.employments.read', 'hrm.persons.read', 'org.companies.read',
];

test('FR-HRM-PAY-15 the early salary terms of the start dialog have nothing preselected and the start button waits for them', async ({ browser }) => {
  await server.payrollSeed();
  const user = await person(browser, { permissions: PERMISSIONS, displayName: 'Hira Early' });
  const page = user.page;
  await page.goto('/payroll/runs');
  await page.getByRole('button', { name: /^New/ }).click();
  const dialog = page.getByRole('dialog');
  await dialog.getByRole('button', { name: /Kind/ }).click();
  await page.getByRole('option', { name: 'Early salary release' }).click();
  await expect(async () => {
    await dialog.getByRole('button', { name: /Pay group/ }).click();
    await page.getByRole('option').first().click({ timeout: 2_000 });
  }).toPass(); // the list opens once the pay groups have arrived
  await expect(dialog.getByText('Early salary release is off for this pay group. Switch it on in the pay group first.')).toBeVisible();
  await expect(dialog.getByRole('group', { name: 'Release date' })).toBeVisible();
  await expect(dialog.getByRole('textbox', { name: 'Share in percent' })).toHaveValue('');
  await expect(dialog.getByRole('button', { name: 'Start run' })).toBeDisabled();
  await accessible(page, 'early salary start dialog');
  await shot(page, 'early-salary-start-en-light-1280');
  noProblems(page);
  await user.context.close();
});

test('FR-HRM-PAY-15 an early run shows its early payments tab and offers no reopen, in English and Urdu', async ({ browser }) => {
  const seed = await server.payrollSeed(false, 'early_salary');
  const user = await person(browser, { permissions: PERMISSIONS, displayName: 'Hira Early Two' });
  await user.context.close();
  for (const language of ['en', 'ur'] as const) {
    const context = await browser.newContext({ viewport: { width: 1280, height: 900 } });
    await display(context, { language });
    const page = await openPage(context);
    await page.goto('/sign-in');
    await page.locator('input[name="username"]').fill(user.username);
    await page.locator('input[name="password"]').fill(PASSWORD);
    await page.locator('button[type="submit"]').click();
    await expect(page.locator('.erp-shell main h1')).toBeVisible();
    for (const width of [360, 1280] as const) {
      await page.setViewportSize({ width, height: 900 });
      await page.goto(`/payroll/runs/${seed.run}`);
      await expect(page.getByRole('tab', { name: language === 'en' ? 'Early payments' : 'قبل از وقت ادائیگیاں' })).toHaveAttribute('aria-selected', 'true');
      await expect(page.locator('main [aria-busy="true"]')).toHaveCount(0);
      expect(await page.evaluate(() => document.documentElement.dir)).toBe(language === 'ur' ? 'rtl' : 'ltr');
      await fitsWidth(page);
      await accessible(page, `early run ${language} ${width}`);
      await shot(page, `early-salary-run-${language}-light-${width}`);
    }

    await expect(page.getByRole('button', { name: /Reopen/ })).toHaveCount(0);
    noProblems(page);
    await context.close();
  }
});
