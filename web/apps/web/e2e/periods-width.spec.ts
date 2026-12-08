// E2E-F5 (docs/release/e2e-test-plan-1.0.md): the attendance periods screen with real periods on it fits 360 pixels in Urdu and English (FR-UX-I18-08, FR-UX-I18-13): no sideways scroll of the page.
import { expect, test } from '@playwright/test';
import { display, fitsWidth, noProblems, openPage, PASSWORD, person, server } from './support';

const PERMISSIONS = ['hrm.attendance_periods.read', 'hrm.attendance_periods.lock', 'hrm.pay_groups.read', 'hrm.pay_periods.read', 'org.companies.read', 'wf.workflow_tasks.read'];

test('FR-UX-I18-08 FR-UX-I18-13 the periods and adjustments screens with data fit 360, 768 and 1280 pixels in English and Urdu', async ({ browser }) => {
  await server.payrollSeed();
  const user = await person(browser, { permissions: [...PERMISSIONS, 'hrm.attendance_adjustments.read'], displayName: 'Hira Periods' });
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
    for (const width of [360, 768, 1280] as const) {
      await page.setViewportSize({ width, height: 900 });
      for (const path of ['/time/periods', '/time/adjustments']) {
        await page.goto(path);
        await expect(page.locator('main h1').first()).toBeVisible();
        await expect(page.locator('main [aria-busy="true"]')).toHaveCount(0);
        await fitsWidth(page).catch((e: Error) => { throw new Error(`${path} ${language} ${width}: ${e.message}`); });
      }
    }
    noProblems(page);
    await context.close();
  }
});
