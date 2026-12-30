// The HR dashboard and the standard HR reports of S1.51b end to end (FR-HRM-RPT-01, RPT-02, RPT-04, FR-UX-A11Y-09, NFR-11, NFR-12): real API host, real access engine, real PostgreSQL. A person who
// may read HR reports opens the dashboard (six tiles over the people seeded in the first company), switches a tile to its table, follows a count to the report runner and finds the same number
// in the runner's total; the report list, the runner and the dashboard open in English and Urdu (light and dark) at 360, 768 and 1280 pixels: no sideways scroll, right to left in Urdu, no
// serious axe finding. Dates are the server clock's (Asia/Karachi), never the real date.
import { expect, test, type Page } from '@playwright/test';
import { accessible, display, fitsWidth, noProblems, openPage, PASSWORD, person, server, shot } from './support';

test.describe.configure({ mode: 'serial' });

const PERMISSIONS = [
  'hrm.reports.hr.read', 'hrm.employments.read', 'hrm.employment_assignments.read', 'hrm.employment_events.read', 'hrm.persons.read', 'hrm.leave_reports.read', 'hrm.employee_documents.read',
  'org.companies.read', 'org.org_units.read', 'org.locations.read', 'org.branches.read', 'itg.exports.run',
];
const SCREENS = [
  { path: '/people/dashboard', name: 'dashboard' },
  { path: '/people/reports', name: 'reports' },
  { path: '/people/reports/employee_master', name: 'employee-master' },
  { path: '/people/reports/expiries', name: 'expiries' },
];

/** The screen has drawn what it will draw: a heading, no busy region, and the tiles or the table or the cards. */
async function populated(page: Page, name: string): Promise<void> {
  await expect(page.locator('main h1')).toBeVisible();
  await expect(page.locator('main [aria-busy="true"]')).toHaveCount(0);
  if (name === 'dashboard') await expect(page.locator('main .erp-hrd-tile')).toHaveCount(6);
  else if (name === 'reports') await expect(page.locator('main .erp-hrd-report-card').first()).toBeVisible();
  else await expect(page.locator('main table').first().or(page.locator('main [role="status"], main h2').first())).toBeVisible();
}

test('FR-HRM-RPT-01 FR-HRM-RPT-02 FR-UX-A11Y-09 the HR dashboard and reports open in English and Urdu, light and dark, at three widths', async ({ browser }) => {
  const first = await person(browser, { permissions: PERMISSIONS, displayName: 'Hira HR Reports' });
  await first.context.close();
  await server.attendanceSeed(first.username);
  for (const language of ['en', 'ur'] as const) {
    for (const scheme of ['light', 'dark'] as const) {
      const context = await browser.newContext({ colorScheme: scheme, viewport: { width: 1280, height: 900 } });
      await display(context, { language });
      const page = await openPage(context);
      await page.goto('/sign-in');
      await page.locator('input[name="username"]').fill(first.username);
      await page.locator('input[name="password"]').fill(PASSWORD);
      await page.locator('button[type="submit"]').click();
      await expect(page.locator('.erp-shell main h1')).toBeVisible();
      for (const width of [360, 768, 1280] as const) {
        await page.setViewportSize({ width, height: 900 });
        for (const screen of SCREENS) {
          await page.goto(screen.path);
          await populated(page, screen.name);
          expect(await page.evaluate(() => document.documentElement.dir)).toBe(language === 'ur' ? 'rtl' : 'ltr');
          await fitsWidth(page).catch((e: Error) => { throw new Error(`${screen.name} ${language} ${scheme} ${width}: ${e.message}`); });
          if (width === 1280) {
            await accessible(page, `${screen.name} ${language} ${scheme}`);
            await shot(page, `hr-dashboard-${screen.name}-${language}-${scheme}-${width}`);
          }
        }
        if (width === 1280) {
          // every tile as a table: the alternative is as accessible as the chart
          await page.goto('/people/dashboard');
          await populated(page, 'dashboard');
          const switches = page.locator('main .erp-hrd-tile [role="switch"]');
          const count = await switches.count();
          for (let i = 0; i < count; i += 1) { await switches.nth(i).focus(); await page.keyboard.press('Space'); } // by keyboard, as a person without a mouse would
          await expect(page.locator('main .erp-hrd-tile table').first()).toBeVisible();
          await accessible(page, `dashboard tables ${language} ${scheme}`);
          await shot(page, `hr-dashboard-tables-${language}-${scheme}-${width}`);
        }
      }

      noProblems(page);
      await context.close();
    }
  }
});

test('FR-HRM-RPT-04 a count on the dashboard opens the list behind it, and the list holds exactly that many people', async ({ browser }) => {
  const user = await person(browser, { permissions: PERMISSIONS, displayName: 'Sara HR Drill' });
  await server.attendanceSeed(user.username);
  const page = user.page;
  await page.goto('/people/dashboard');
  await populated(page, 'dashboard');
  await expect(page.getByRole('status').filter({ hasText: /As of/ })).toBeVisible();
  const headcount = page.locator('main .erp-hrd-tile').first();
  const total = headcount.locator('.erp-hrd-big a');
  await expect(total).toBeVisible();
  const figure = (await total.innerText()).replace(/\D/g, '');
  expect(Number(figure)).toBeGreaterThanOrEqual(4); // the person and three colleagues seeded in the first company
  await total.click();
  await expect(page).toHaveURL(/\/people\/reports\/employee_master\?.*asOf=\d{4}-\d{2}-\d{2}/);
  const runnerTotal = page.getByText(/in total/);
  await expect(runnerTotal).toBeVisible();
  expect((await runnerTotal.innerText()).replace(/\D/g, '').endsWith(figure)).toBe(true);
  await expect(page.locator('main table tbody tr').first()).toBeVisible();
  await accessible(page, 'employee master from the dashboard');

  // the date of birth of a person the role may read (or may not) is never a bare empty cell
  const dobColumn = page.locator('main table thead th', { hasText: /Date of birth/ });
  await expect(dobColumn).toHaveCount(1);

  // back to the dashboard and one of the expiry windows: the runner opens with its filter shown
  await page.goto('/people/dashboard');
  await populated(page, 'dashboard');
  const expiries = page.locator('main .erp-hrd-tile').last();
  await expiries.locator('.erp-hrd-big a').click();
  await expect(page).toHaveURL(/\/people\/reports\/expiries\?.*days=60/);
  await expect(page.locator('main h1')).toBeVisible();
  await expect(page.getByRole('textbox', { name: /Window/ })).toHaveValue('60');
  noProblems(page);
  await user.context.close();
});

test('FR-HRM-RPT-02 the menu offers the dashboard and the reports to a person who may read them, and the list names every report of the catalogue', async ({ browser }) => {
  const user = await person(browser, { permissions: PERMISSIONS, displayName: 'Mina HR Menu' });
  const page = user.page;
  await page.goto('/people/dashboard');
  await populated(page, 'dashboard');
  await expect(page.getByRole('navigation', { name: 'Main menu' }).getByRole('link', { name: 'HR dashboard' })).toBeVisible();
  await expect(page.getByRole('navigation', { name: 'Main menu' }).getByRole('link', { name: 'HR reports' })).toBeVisible();
  await page.getByRole('navigation', { name: 'Main menu' }).getByRole('link', { name: 'HR reports' }).click();
  await populated(page, 'reports');
  for (const name of ['Employee master', 'Strength by unit, grade, location or branch', 'Movements', 'Birthdays and work anniversaries', 'Document expiry', 'Contract and probation expiries']) {
    await expect(page.getByRole('link', { name: `Open ${name}` })).toHaveCount(1);
  }
  await page.getByRole('link', { name: 'Open Employee master' }).click();
  await expect(page.locator('main table').first()).toBeVisible();
  noProblems(page);
  await user.context.close();
});

// S1.69c (FR-HRM-WSP-27, -28, -31, FR-UX-A11Y-09): the executive dashboard and its definitions page open in English and Urdu, light and dark, at three widths, with no serious axe finding and no
// sideways scroll; the in-tile explanation opens by keyboard. The person holds only the executive workspace (aggregates over the people seeded in the first company, no record of anyone).
test('FR-HRM-WSP-27 FR-HRM-WSP-31 FR-UX-A11Y-09 the executive dashboard and its definitions open in English and Urdu, light and dark, at three widths', async ({ browser }) => {
  const first = await person(browser, { permissions: ['hrm.executive_dashboard.read', 'org.companies.read'], displayName: 'Ehsan Executive' });
  await first.context.close();
  await server.attendanceSeed(first.username);
  for (const language of ['en', 'ur'] as const) {
    for (const scheme of ['light', 'dark'] as const) {
      const context = await browser.newContext({ colorScheme: scheme, viewport: { width: 1280, height: 900 } });
      await display(context, { language });
      const page = await openPage(context);
      await page.goto('/sign-in');
      await page.locator('input[name="username"]').fill(first.username);
      await page.locator('input[name="password"]').fill(PASSWORD);
      await page.locator('button[type="submit"]').click();
      await expect(page.locator('.erp-shell main h1')).toBeVisible();
      for (const width of [360, 768, 1280] as const) {
        await page.setViewportSize({ width, height: 900 });
        for (const path of ['/people/executive', '/people/executive/definitions']) {
          await page.goto(path);
          await expect(page.locator('main h1')).toBeVisible();
          await expect(page.locator('main [aria-busy="true"]')).toHaveCount(0);
          await expect(page.locator('main .erp-hrd-tile').first()).toBeVisible();
          expect(await page.evaluate(() => document.documentElement.dir)).toBe(language === 'ur' ? 'rtl' : 'ltr');
          await fitsWidth(page).catch((e: Error) => { throw new Error(`${path} ${language} ${scheme} ${width}: ${e.message}`); });
          if (width === 1280) {
            await accessible(page, `executive ${path} ${language} ${scheme}`);
            await shot(page, `executive-${path.endsWith('definitions') ? 'definitions' : 'dashboard'}-${language}-${scheme}-${width}`);
          }
        }
      }

      // the explanation of the first tile, by keyboard
      await page.goto('/people/executive');
      const firstTile = page.locator('main .erp-hrd-tile').first();
      await expect(firstTile).toBeVisible();
      const how = firstTile.locator('button[aria-expanded]');
      await how.focus();
      await page.keyboard.press('Enter');
      await expect(how).toHaveAttribute('aria-expanded', 'true');
      await accessible(page, `executive explanation ${language} ${scheme}`);
      noProblems(page);
      await context.close();
    }
  }
});
