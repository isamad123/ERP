// The attendance day, overtime and deduction screens end to end (slice S1.89a; FR-HRM-ATT-10, ATT-12, ATT-13, FR-KRN-LOC-01, NFR-11, NFR-12): real API host, real
// access engine, real PostgreSQL. A person sees their days, asks for overtime in advance (refused in words: no policy) and opens their deductions, in English and
// Urdu at 360 and 1280 pixels: no sideways scroll, right to left in Urdu, no serious axe finding.
import { expect, test } from '@playwright/test';
import { accessible, display, fitsWidth, noProblems, openPage, PASSWORD, person, server, shot } from './support';

const PERMISSIONS = [
  'hrm.attendance_days.read', 'hrm.overtime_entries.read', 'hrm.overtime_entries.submit', 'hrm.attendance_penalties.read', 'hrm.attendance_penalties.waive', 'hrm.employments.read', 'org.companies.read',
];
const SCREENS = [{ path: '/time/attendance', name: 'days' }, { path: '/time/overtime', name: 'overtime' }, { path: '/time/penalties', name: 'penalties' }];

test('FR-HRM-ATT-10 FR-HRM-ATT-12 FR-HRM-ATT-13 the days, overtime and deductions of the seeded person, in English and Urdu at two widths', async ({ browser }) => {
  const first = await person(browser, { permissions: PERMISSIONS, displayName: 'Ayesha Days' });
  await first.context.close();
  await server.attendanceSeed(first.username);
  for (const language of ['en', 'ur'] as const) {
    const context = await browser.newContext({ viewport: { width: 1280, height: 900 } });
    await display(context, { language });
    const page = await openPage(context);
    await page.goto('/sign-in');
    await page.locator('input[name="username"]').fill(first.username);
    await page.locator('input[name="password"]').fill(PASSWORD);
    await page.locator('button[type="submit"]').click();
    await expect(page.locator('.erp-shell main h1')).toBeVisible();
    for (const width of [360, 1280] as const) {
      await page.setViewportSize({ width, height: 900 });
      for (const screen of SCREENS) {
        await page.goto(screen.path);
        await expect(page.locator('main h1')).toBeVisible();
        await expect(page.locator('main [aria-busy="true"]')).toHaveCount(0);
        expect(await page.evaluate(() => document.documentElement.dir)).toBe(language === 'ur' ? 'rtl' : 'ltr');
        await fitsWidth(page).catch((e: Error) => { throw new Error(`${screen.name} ${language} ${width}: ${e.message}`); });
        await accessible(page, `${screen.name} ${language} ${width}`);
        await shot(page, `attendance-own-${screen.name}-${language}-${width}`);
      }
    }
    noProblems(page);
    await context.close();
  }
});

test('FR-HRM-ATT-10 FR-HRM-ATT-12 the seeded day is explained on request and overtime without a policy is refused in words', async ({ browser }) => {
  const user = await person(browser, { permissions: PERMISSIONS, displayName: 'Bilal Days' });
  await server.attendanceSeed(user.username);
  const page = user.page;
  await page.goto('/time/attendance');
  await expect(page.locator('main table tbody tr').first()).toBeVisible();
  await page.locator('main table tbody tr').first().getByRole('button').press('Enter');
  await expect(page.locator('main table ul, main table p').first()).toBeVisible();

  await page.goto('/time/overtime');
  await page.getByRole('button', { name: 'Ask for overtime in advance' }).click();
  const dialog = page.getByRole('dialog');
  await dialog.getByRole('spinbutton').first().pressSequentially('12');
  await dialog.getByRole('spinbutton').nth(1).pressSequentially('31');
  await dialog.getByRole('spinbutton').nth(2).pressSequentially('2035');
  await dialog.getByRole('textbox', { name: /Minutes/ }).fill('60');
  await dialog.getByRole('textbox', { name: /Reason/ }).fill('Stock count');
  await dialog.getByRole('button', { name: 'Send request' }).click();
  await expect(dialog.getByRole('alert')).toBeVisible();
  noProblems(page);
  await user.context.close();
});
