// Attendance map, evidence and purpose register end to end (slice S1.64c; FR-HRM-ATT-67 to -73, ROL-03, PRV-08): real API host, real access engine, real PostgreSQL. An HR person
// opens the map, is asked to acknowledge the acceptable use of punch locations before any position is shown, sees the seeded phone punch on the map (a plain grid: no tile
// provider is set, nothing is fetched from another host) and in the table beside it, and opens its evidence; the map in Urdu is right to left, fits the width and has no
// serious or critical axe finding; the purpose register adds the suggested rows, with the legal basis left for counsel.
import { expect, test } from '@playwright/test';
import { accessible, display, fitsWidth, noProblems, openPage, PASSWORD, person, server, shot } from './support';

test.describe.configure({ mode: 'serial' });

const PERMISSIONS = [
  'hrm.location_map.read', 'hrm.location_evidence.read', 'hrm.location_purposes.read', 'hrm.location_purposes.manage', 'hrm.attendance_sites.read', 'hrm.employments.read',
  'org.locations.read', 'org.companies.read', 'org.org_units.read',
];

test('FR-HRM-ATT-67 FR-HRM-ATT-72 FR-HRM-ROL-03 the map after the acceptable use, a punch and its evidence, in English and Urdu', async ({ browser }) => {
  const { employeeNo, site } = await server.locationSeed();
  const hr = await person(browser, { permissions: PERMISSIONS, displayName: 'Mehreen Map' });
  const page = hr.page;
  await page.goto('/time/map');
  await expect(page.locator('main h1')).toHaveText('Attendance map');

  // Positions are shown only after the acceptable use is acknowledged.
  const use = page.getByRole('dialog', { name: 'Before you see positions' });
  await expect(use.getByText('Acceptable use of punch locations')).toBeVisible();
  await use.getByRole('button', { name: 'I have read this and will follow it' }).click();
  await expect(use).toHaveCount(0);

  const table = page.getByRole('table', { name: 'Punches in words' });
  await expect(table.getByText(employeeNo, { exact: true })).toBeVisible();
  await expect(table.getByRole('row').filter({ hasText: employeeNo }).getByText('Outside the site', { exact: true })).toBeVisible();
  await expect(table.getByRole('row').filter({ hasText: employeeNo }).getByText(site, { exact: true })).toBeVisible();
  await expect(page.getByRole('img', { name: /Map of phone punches/ })).toBeVisible();
  await expect(page.locator('svg.erp-map-canvas image')).toHaveCount(0);
  await expect(page.getByRole('radiogroup', { name: 'Show positions' })).toBeVisible();

  await table.getByRole('button', { name: `Evidence of ${employeeNo}` }).click();
  const drawer = page.getByRole('dialog', { name: 'Evidence of a phone punch' });
  await expect(drawer.getByText('Gate 2 was closed')).toBeVisible();
  await expect(drawer.getByText('24.86,67.01')).toBeVisible();
  await expect(drawer.getByText('Not kept', { exact: true })).toBeVisible();
  await accessible(page, 'location evidence en');
  await page.keyboard.press('Escape');
  await expect(drawer).toHaveCount(0);
  await expect(page.locator('main [aria-busy="true"]')).toHaveCount(0);
  await accessible(page, 'location map en');
  await shot(page, 'location-map-en-1280');
  noProblems(page);
  await hr.context.close();

  const context = await browser.newContext({ viewport: { width: 1280, height: 900 } });
  await display(context, { language: 'ur' });
  const p = await openPage(context);
  await p.goto('/sign-in');
  await p.locator('input[name="username"]').fill(hr.username);
  await p.locator('input[name="password"]').fill(PASSWORD);
  await p.locator('button[type="submit"]').click();
  await expect(p.locator('.erp-shell main h1')).toBeVisible();
  for (const width of [360, 1280] as const) {
    await p.setViewportSize({ width, height: 900 });
    await p.goto('/time/map');
    await expect(p.locator('main h1')).toBeVisible();
    await expect(p.locator('main [aria-busy="true"]')).toHaveCount(0);
    await expect(p.locator('main table').filter({ hasText: employeeNo }).first()).toBeVisible();
    expect(await p.evaluate(() => document.documentElement.dir)).toBe('rtl');
    await fitsWidth(p).catch((e: Error) => { throw new Error(`map ur ${width}: ${e.message}`); });
    if (width === 1280) {
      await accessible(p, 'location map ur');
      await shot(p, `location-map-ur-${width}`);
    }
  }
  noProblems(p);
  await context.close();
});

test('FR-HRM-PRV-08 the purpose register adds the suggested rows and leaves the legal basis to counsel', async ({ browser }) => {
  const hr = await person(browser, { permissions: PERMISSIONS, displayName: 'Parveen Purposes' });
  const page = hr.page;
  await page.goto('/time/location-purposes');
  await expect(page.locator('main h1')).toHaveText('Location data purposes');
  await expect(page.getByText('The legal basis is for your counsel to write')).toBeVisible();
  await expect(page.locator('main [aria-busy="true"]')).toHaveCount(0);
  const add = page.getByRole('button', { name: /suggested row/ });
  if (await add.count() > 0) {
    await add.click();
    await expect(page.getByText(/rows? added\./)).toBeVisible();
  }
  const table = page.getByRole('table', { name: 'Purpose register' });
  await expect(table.getByRole('row').filter({ hasText: 'punch_position' })).toBeVisible();
  await expect(table.getByRole('row').filter({ hasText: 'punch_position' }).getByText('To be written by counsel')).toBeVisible();
  await expect(page.getByRole('button', { name: /suggested row/ })).toHaveCount(0);
  await accessible(page, 'location purposes en');
  await shot(page, 'location-purposes-en-1280');
  noProblems(page);
  await hr.context.close();
});
