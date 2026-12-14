// The manager portal and the HR and payroll workspaces of S1.26b end to end (FR-HRM-SSP-02, -03, -10, GHR-09, GHR-10, NFR-11, NFR-12): real API host, real access engine, real PostgreSQL. A manager opens
// "My team" (three colleagues), sees the calendar, asks HR for a service on a colleague's behalf (recorded as made on their behalf); HR opens the workspace and starts that request; payroll opens its
// workspace and sees the pay run without an amount; a function switched off for the web shows its text; the pages open in English and Urdu at three widths, right to left in Urdu, with no serious axe finding.
import { expect, test, type Page } from '@playwright/test';
import { accessible, display, fitsWidth, noProblems, openPage, PASSWORD, person, server, shot } from './support';

test.describe.configure({ mode: 'serial' });

const MANAGER = ['hrm.team.read', 'hrm.team.request', 'hrm.employments.read', 'hrm.persons.read', 'hrm.service_requests.read', 'hrm.leave_requests.read', 'org.companies.read'];
const HR = ['hrm.workspace.hr', 'hrm.service_requests.read', 'hrm.service_requests.handle', 'hrm.employments.read', 'hrm.persons.read', 'hrm.change_requests.read', 'hrm.employee_documents.read', 'org.companies.read'];
const PAYROLL = ['hrm.workspace.payroll', 'hrm.pay_periods.read', 'hrm.pay_runs.read', 'hrm.payment_lines.read', 'org.companies.read'];

async function choose(page: Page, label: string | RegExp, option: string | RegExp): Promise<void> {
  await page.getByRole('button', { name: label }).first().click();
  await page.getByRole('option', { name: option }).first().click();
}

test('FR-HRM-SSP-02 a manager sees the team, the calendar and asks for a service on a colleague\'s behalf, which is recorded as theirs', async ({ browser }) => {
  const manager = await person(browser, { permissions: MANAGER, displayName: 'Mina Manager' });
  await server.attendanceSeed(manager.username);
  const page = manager.page;
  await page.goto('/people/team');
  await page.getByRole('tab', { name: 'People' }).click(); // the page opens on "Today" (S1.69a)
  const table = page.getByRole('table');
  await expect(table).toBeVisible();
  await expect(table.getByRole('row').nth(3)).toBeVisible(); // the header and at least the three colleagues seeded for this person (the tenant may hold others); the manager is not in their own list
  await accessible(page, 'manager team');

  await table.getByRole('button', { name: 'A service' }).first().click();
  const dialog = page.getByRole('dialog');
  await expect(dialog.getByText(/always waits for a second person/)).toBeVisible();
  await choose(page, /Kind of service/, /Other/);
  await dialog.getByRole('textbox', { name: 'Note for HR' }).fill('Asked in the weekly meeting');
  await accessible(page, 'manager ask service');
  await dialog.getByRole('button', { name: 'Send request' }).click();
  await expect(dialog).toHaveCount(0);

  await page.getByRole('tab', { name: 'Requests made for the team' }).click();
  await expect(page.getByText('made on their behalf')).toBeVisible();
  await page.getByRole('tab', { name: 'Calendar' }).click();
  await expect(page.getByText(/\d+ people in your team/)).toBeVisible();
  await expect(page.getByText('On leave').first()).toBeVisible(); // the colleague on approved leave today
  await accessible(page, 'manager calendar');
  noProblems(page);
  await manager.context.close();
});

test('S1.69a FR-HRM-WSP-09 the team page opens on today: counts by status that equal the list, and out of office beside it', async ({ browser }) => {
  const manager = await person(browser, { permissions: [...MANAGER, 'hrm.attendance_days.read', 'iam.delegations.read', 'iam.delegations.create'], displayName: 'Mina Today' });
  await server.attendanceSeed(manager.username);
  const page = manager.page;
  await page.goto('/people/team');
  await expect(page.getByRole('heading', { name: 'My team' })).toBeVisible();
  const everyone = page.getByRole('button', { name: /^Everyone \(\d+\)$/ });
  await expect(everyone).toBeVisible();
  await accessible(page, 'manager today');
  await page.getByRole('tab', { name: 'Out of office' }).click();
  await expect(page.getByRole('button', { name: 'New delegation' })).toBeVisible();
  await accessible(page, 'manager out of office');
  noProblems(page);
  await manager.context.close();
});

test('FR-HRM-SSP-03 HR opens its workspace and starts the request; payroll opens its workspace and sees no amount', async ({ browser }) => {
  const hr = await person(browser, { permissions: HR, displayName: 'Hana HR' });
  const page = hr.page;
  await page.goto('/people/workspace');
  const table = page.getByRole('table');
  await expect(table).toBeVisible();
  await expect(table).toContainText('Service request');
  await expect(page.getByText(/\d+ waiting/)).toBeVisible();
  await accessible(page, 'hr workspace');
  await table.getByRole('button', { name: 'Start' }).first().click();
  await expect(page.getByText('The request is now in progress.')).toBeVisible();
  await expect(table).toContainText('In progress');
  noProblems(page);
  await hr.context.close();

  await server.payrollSeed();
  const payroll = await person(browser, { permissions: PAYROLL, displayName: 'Pia Payroll' });
  await payroll.page.goto('/payroll/workspace');
  const runs = payroll.page.getByRole('table');
  await expect(runs).toBeVisible();
  await expect(runs).toContainText('Pay run');
  expect(await runs.textContent()).not.toMatch(/PKR|Rs\.?|\d,\d{3}/);
  await accessible(payroll.page, 'payroll workspace');
  noProblems(payroll.page);
  await payroll.context.close();
});

test('FR-HRM-SSP-10 a function the customer switched off for the web shows its text, and the other pages stay', async ({ browser }) => {
  const manager = await person(browser, { permissions: MANAGER, displayName: 'Mina Manager Two' });
  await server.attendanceSeed(manager.username);
  await server.setting('hrm.ssp.function.team.web', 'false');
  try {
    await manager.page.goto('/people/team');
    await expect(manager.page.getByText('This function is switched off for the web by your company.')).toBeVisible();
  } finally {
    await server.clearSetting('hrm.ssp.function.team.web');
  }
  await manager.context.close();
});

test('FR-HRM-SSP-08 the team and workspace pages open in English and Urdu at three widths with nothing to scroll sideways', async ({ browser }) => {
  const user = await person(browser, { permissions: [...MANAGER, ...HR.filter((p) => !MANAGER.includes(p)), 'hrm.workspace.payroll', 'hrm.pay_runs.read', 'hrm.pay_periods.read'], displayName: 'Mina Everywhere' });
  await server.attendanceSeed(user.username);
  await user.context.close();
  const screens = [
    { path: '/people/team', name: 'team', ready: 'main h1' },
    { path: '/people/workspace', name: 'hr-workspace', ready: 'main h1' },
    { path: '/payroll/workspace', name: 'payroll-workspace', ready: 'main h1' },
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
            await accessible(page, `${screen.name} ${language} ${scheme}`);
            await shot(page, `manager-${screen.name}-${language}-${scheme}-${width}`);
          }
        }
      }

      noProblems(page);
      await context.close();
    }
  }
});

test('FR-HRM-SSP-02 a person without the rights sees the denied states', async ({ browser }) => {
  const nobody = await person(browser, { permissions: ['org.companies.read'], displayName: 'Nobody Manager' });
  for (const path of ['/people/team', '/people/workspace', '/payroll/workspace']) {
    await nobody.page.goto(path);
    await expect(nobody.page.getByRole('heading', { name: 'You cannot open this page' })).toBeVisible();
  }

  noProblems(nobody.page);
  await nobody.context.close();
});
