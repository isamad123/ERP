// Attendance sites end to end (slice S1.64a; FR-HRM-ATT-23 to -33, FR-KRN-GEO-02): real API host, real access engine, real PostgreSQL. An HR person makes a site on a location,
// types a circular boundary that the server checks and seals, sees it on the shared map (a plain grid: no tile provider is set, nothing is fetched from another host) and in
// the table beside it, and activates the site; the pages show in English and Urdu at 360 and 1280 pixels with no sideways scroll and no serious or critical axe finding.
import { expect, test } from '@playwright/test';
import { accessible, display, fitsWidth, noProblems, openPage, PASSWORD, person, server, shot } from './support';

test.describe.configure({ mode: 'serial' });

const PERMISSIONS = [
  'hrm.attendance_sites.read', 'hrm.attendance_sites.manage', 'hrm.geo_fences.read', 'hrm.geo_fences.manage', 'hrm.site_applicability.read', 'hrm.site_applicability.manage',
  'org.locations.read', 'org.companies.read', 'hrm.policies.read', 'hrm.employments.read',
];

test('FR-HRM-ATT-23 FR-HRM-ATT-25 FR-KRN-GEO-02 a site with a typed boundary on the map, in English and Urdu at two widths', async ({ browser }) => {
  const hr = await person(browser, { permissions: PERMISSIONS, displayName: 'Saima Sites' });
  const { location } = await server.sitesSeed();
  const page = hr.page;
  await page.goto('/time/sites');
  await expect(page.locator('main h1')).toHaveText('Attendance sites');
  await page.getByRole('button', { name: 'New site' }).click();
  const dialog = page.getByRole('dialog');
  await dialog.getByRole('button', { name: /Location/ }).click();
  await page.getByRole('option', { name: new RegExp(location) }).click();
  await dialog.getByRole('button', { name: 'Save' }).click();
  await expect(page.locator('main h1')).toHaveText('Browser factory');

  // A typed boundary is checked by the server and saved; the map draws it on a plain grid and the table says the same.
  await page.getByRole('textbox', { name: 'Latitude' }).fill('24.8607');
  await page.getByRole('textbox', { name: 'Longitude' }).fill('67.0011');
  await page.getByRole('textbox', { name: 'Radius (metres)' }).fill('150');
  await page.getByRole('button', { name: 'Check' }).click();
  await expect(page.getByText('The boundary is valid and overlaps no other site.')).toBeVisible();
  await page.getByRole('button', { name: 'Save boundary' }).click();
  await expect(page.getByText('Boundary saved.')).toBeVisible();
  await expect(page.getByRole('img', { name: 'Map of Browser factory' })).toBeVisible();
  await expect(page.locator('svg.erp-map-canvas image')).toHaveCount(0);
  await expect(page.getByRole('table', { name: 'Boundaries in words' }).getByText('radius 150 m')).toBeVisible();
  await page.getByRole('button', { name: 'Activate' }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Activate' }).click();
  await expect(page.getByText('Saved.')).toBeVisible();
  await expect(page.locator('main [aria-busy="true"]')).toHaveCount(0);
  const site = page.url();
  await accessible(page, 'site en');
  await shot(page, 'sites-site-en-1280');
  noProblems(page);
  await hr.context.close();

  for (const language of ['en', 'ur'] as const) {
    const context = await browser.newContext({ viewport: { width: 1280, height: 900 } });
    await display(context, { language });
    const p = await openPage(context);
    await p.goto('/sign-in');
    await p.locator('input[name="username"]').fill(hr.username);
    await p.locator('input[name="password"]').fill(PASSWORD);
    await p.locator('button[type="submit"]').click();
    await expect(p.locator('.erp-shell main h1')).toBeVisible();
    for (const width of [360, 1280] as const) {
      await p.setViewportSize({ width, height: 900 });
      for (const [name, path] of [['list', '/time/sites'], ['site', new URL(site).pathname]] as const) {
        await p.goto(path);
        await expect(p.locator('main h1')).toBeVisible();
        await expect(p.locator('main [aria-busy="true"]')).toHaveCount(0);
        await expect(p.locator('main table').first()).toBeVisible();
        expect(await p.evaluate(() => document.documentElement.dir)).toBe(language === 'ur' ? 'rtl' : 'ltr');
        await fitsWidth(p).catch((e: Error) => { throw new Error(`${name} ${language} ${width}: ${e.message}`); });
        if (width === 1280) {
          await accessible(p, `sites ${name} ${language}`);
          await shot(p, `sites-${name}-${language}-${width}`);
        }
      }
    }

    noProblems(p);
    await context.close();
  }
});
