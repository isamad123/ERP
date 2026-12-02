// The Languages screen end to end (slice S1.19a Acceptance; FR-ADM-LOC-01, FR-KRN-LOC-01, NFR-11, NFR-12, NFR-13): real API host, real access
// engine and real PostgreSQL. An administrator opens Languages from the menu and sees the enabled, default and fallback languages and the
// completeness of English and Urdu per kind of text and per module; a person without the settings permission has no entry and is refused;
// the screen works in English and Urdu, light and dark, at 360, 768 and 1280 pixels with no overflow and no axe finding.
import { expect, test } from '@playwright/test';
import { accessible, display, menu, noProblems, openPage, PASSWORD, person, shot } from './support';

test.describe.configure({ mode: 'serial' });

const ADMIN = ['cfg.setting_values.read'];

test('FR-ADM-LOC-01 the Languages screen shows the settings and the completeness of each language, and a person without the permission has no entry', async ({ browser }) => {
  const admin = await person(browser, { permissions: ADMIN, displayName: 'Ayesha Admin' });
  const page = admin.page;
  await page.reload();
  await menu(page).getByRole('link', { name: 'Languages' }).click();
  await expect(page.getByRole('heading', { name: 'Languages', level: 1 })).toBeVisible();
  await expect(page.getByRole('region', { name: 'Language settings' })).toContainText('English, Urdu');
  await expect(page.getByRole('table', { name: 'By kind of text' })).toBeVisible();
  await expect(page.getByRole('table', { name: 'By module' })).toBeVisible();
  // The release does not build with a gap, so every row reads complete.
  await expect(page.getByRole('table', { name: 'By kind of text' }).getByText('Gaps')).toHaveCount(0);
  await accessible(page, 'languages');
  await shot(page, 'languages-en-light-1280');
  noProblems(page);
  await admin.context.close();

  const reader = await person(browser, { permissions: ['job.runs.read'], displayName: 'Omar Reader' });
  await reader.page.reload();
  await expect(menu(reader.page).getByRole('link', { name: 'Languages' })).toHaveCount(0);
  await reader.page.goto('/settings/languages');
  await expect(reader.page.getByRole('heading', { name: 'You cannot open this page', level: 1 })).toBeVisible();
  await reader.context.close();
});

test('FR-KRN-LOC-01 NFR-11 NFR-12 the Languages screen in English and Urdu, light and dark, at 360, 768 and 1280 pixels', async ({ browser }) => {
  const viewer = await person(browser, { permissions: ADMIN, displayName: 'Nadia Viewer' });
  await viewer.context.close();
  for (const language of ['en', 'ur'] as const) {
    for (const scheme of ['light', 'dark'] as const) {
      const context = await browser.newContext({ colorScheme: scheme, viewport: { width: 1280, height: 900 } });
      await display(context, { language });
      const page = await openPage(context);
      await page.goto('/sign-in');
      await page.locator('input[name="username"]').fill(viewer.username);
      await page.locator('input[name="password"]').fill(PASSWORD);
      await page.locator('button[type="submit"]').click();
      await expect(page.locator('.erp-shell main h1')).toBeVisible();
      for (const width of [360, 768, 1280] as const) {
        await page.setViewportSize({ width, height: 900 });
        await page.goto('/settings/languages');
        await expect(page.locator('main h1')).toBeVisible();
        await expect(page.locator('main [aria-busy="true"]')).toHaveCount(0);
        await expect(page.locator('main table').first()).toBeVisible();
        expect(await page.evaluate(() => document.documentElement.dir)).toBe(language === 'ur' ? 'rtl' : 'ltr');
        const overflow = await page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth);
        expect(overflow, `languages ${language} ${scheme} ${width}`).toBeLessThanOrEqual(0);
        if (width === 1280) await accessible(page, `languages ${language} ${scheme}`);
        if (scheme === 'light' || width === 1280) await shot(page, `languages-${language}-${scheme}-${width}`);
      }
      noProblems(page);
      await context.close();
    }
  }
});
