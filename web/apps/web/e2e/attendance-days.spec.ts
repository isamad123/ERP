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

test('G22 FR-HRM-SSP-01 FR-HRM-MOB-40 My attendance opens after a check-in from the phone', async ({ browser }) => {
  const user = await person(browser, { permissions: ['hrm.attendance.punch', 'org.companies.read'], displayName: 'Parvez Phone' });
  await server.attendanceSeed(user.username);
  await user.page.goto('/time/punch');
  await expect(user.page.getByRole('cell', { name: 'Phone app' })).toBeVisible();
  await accessible(user.page, 'my attendance after a phone punch');
  noProblems(user.page);
  await user.context.close();
});

test('G22 FR-HRM-ATT-07 a roster that gives somebody a second shift opens, names the other roster and can be corrected', async ({ browser }) => {
  const planner = await person(browser, {
    permissions: ['hrm.rosters.read', 'hrm.rosters.create', 'hrm.rosters.update', 'hrm.rosters.publish', 'hrm.roster_lines.read', 'hrm.shifts.read', 'hrm.employments.read', 'org.companies.read', 'org.org_units.read'], displayName: 'Rubina Roster',
  });
  const page = planner.page;
  const seed = await server.attendanceSeed(planner.username); // everybody of the seed works a published roster today
  const [year = '', month = '', day = ''] = seed.today.split('-');
  await page.goto('/time/rosters/new');
  await page.locator('#field-name input').fill('Second shift');
  for (const name of ['periodStart', 'periodEnd']) {
    const parts = page.locator(`#field-${name}`);
    await parts.getByRole('spinbutton', { name: /^month/ }).pressSequentially(month);
    await parts.getByRole('spinbutton', { name: /^day/ }).pressSequentially(day);
    await parts.getByRole('spinbutton', { name: /^year/ }).pressSequentially(year);
  }
  await page.locator('main form button[type="submit"]').click();
  await page.getByRole('button', { name: 'Assign a shift' }).click();
  await page.getByRole('dialog').getByRole('button', { name: /Shift/ }).click();
  await page.getByRole('option', { name: new RegExp(seed.shiftCode) }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Save' }).click();
  await expect(page.getByRole('dialog')).toHaveCount(0);

  // The planner belongs to the group too and is left out of it: nobody plans their own days (R-3239).
  const twice = page.getByRole('listitem').filter({ hasText: 'Two shifts on the same day' });
  const found = twice.filter({ hasText: seed.punchedNo });
  await expect(found.getByText('Also in the roster:')).toBeVisible();
  await expect(twice.filter({ hasText: seed.meNo })).toHaveCount(0);
  await accessible(page, 'roster with a second shift');
  await shot(page, 'roster-second-shift-en-1280');

  // A day off does not correct it: the other roster still has the day, and the finding says what to do (R-3816). Each look waits until the checks were read after the change.
  const change = async (kind: string) => {
    await page.getByRole('button', { name: new RegExp(`^${seed.punchedNo}, `) }).click();
    await page.getByRole('dialog').getByRole('button', { name: /Day/ }).click();
    await page.getByRole('option', { name: kind, exact: true }).click();
    const read = page.waitForResponse((r) => r.request().method() === 'GET' && r.url().endsWith('/checks'));
    await page.getByRole('dialog').getByRole('button', { name: 'Save' }).click();
    await expect(page.getByRole('dialog')).toHaveCount(0);
    await (await read).finished();
  };
  const taken = page.getByRole('listitem').filter({ hasText: 'take the day out here' }).filter({ hasText: seed.punchedNo });
  await change('Weekly off');
  await expect(taken).toBeVisible();
  await expect(found).toHaveCount(0);
  await shot(page, 'roster-day-taken-en-1280');

  // The day comes out of this roster, and nothing is found about the person any more; the others are still there.
  await change('Take the days out');
  await expect(taken).toHaveCount(0);
  await expect(found).toHaveCount(0);
  await expect(twice.first()).toBeVisible();
  noProblems(page);
  await planner.context.close();
});

test('G25 FR-HRM-ATT-07 FR-HRM-ATT-39 a planner gives a shift to chosen people, hands the draft over, HR publishes it, and the employee reads their shifts in English and Urdu', async ({ browser }) => {
  const planning = ['hrm.rosters.read', 'hrm.rosters.create', 'hrm.rosters.update', 'hrm.roster_lines.read', 'hrm.shifts.read', 'hrm.employments.read', 'hrm.shift_effective.read', 'org.companies.read'];
  const planner = await person(browser, { permissions: planning, displayName: 'Mahnoor Manager' });
  const hr = await person(browser, { permissions: [...planning, 'hrm.rosters.publish', 'hrm.rosters.amend'], displayName: 'Hina Publisher' });
  const seed = await server.attendanceSeed(planner.username);
  const page = planner.page;
  await page.goto('/time/rosters/new');
  await page.locator('#field-name input').fill('April ahead');
  for (const [name, month, day] of [['periodStart', '04', '01'], ['periodEnd', '04', '30']] as const) {
    const parts = page.locator(`#field-${name}`);
    await parts.getByRole('spinbutton', { name: /^month/ }).pressSequentially(month);
    await parts.getByRole('spinbutton', { name: /^day/ }).pressSequentially(day);
    await parts.getByRole('spinbutton', { name: /^year/ }).pressSequentially('2032');
  }
  await page.locator('main form button[type="submit"]').click();
  await page.getByRole('button', { name: 'Assign a shift' }).click();
  const dialog = page.getByRole('dialog');
  await dialog.getByRole('button', { name: /Shift/ }).click();
  await page.getByRole('option', { name: new RegExp(seed.shiftCode) }).click();
  await dialog.getByRole('button', { name: /Who/ }).click();
  await page.getByRole('option', { name: 'Chosen people' }).click();
  await dialog.getByRole('combobox', { name: /Add a person/ }).fill(seed.punchedNo);
  await page.getByRole('option', { name: new RegExp(seed.punchedNo) }).click();
  await accessible(page, 'assign a shift to chosen people');
  await shot(page, 'roster-assign-people-en-1280');
  await dialog.getByRole('button', { name: 'Save' }).click();
  await expect(page.getByRole('dialog')).toHaveCount(0);
  await expect(page.getByRole('button', { name: new RegExp(`^${seed.punchedNo}, `) }).first()).toBeVisible();

  // Who may not publish says that it is ready; HR sees the mark and publishes.
  await expect(page.getByRole('button', { name: 'Publish', exact: true })).toHaveCount(0);
  await page.getByRole('button', { name: 'Ready to publish' }).click();
  await expect(page.getByText(/^Marked as ready to publish on/)).toBeVisible();
  const address = page.url();
  await hr.page.goto(address);
  await expect(hr.page.getByText(/^Marked as ready to publish on/)).toBeVisible();
  await accessible(hr.page, 'roster ready to publish');
  await hr.page.getByRole('button', { name: 'Publish', exact: true }).click();
  await expect(hr.page.getByRole('button', { name: 'Add people' })).toBeVisible();

  // The copy goes to the whole next month, and a draft nobody needs is thrown away.
  await page.reload();
  await page.getByRole('button', { name: 'Copy forward' }).click();
  await expect(dialog.getByRole('spinbutton', { name: /^day/ }).nth(1)).toHaveText('31');
  await dialog.getByRole('button', { name: 'Save' }).click();
  await expect(page).not.toHaveURL(address);
  await page.getByRole('button', { name: 'Throw away' }).click();
  await dialog.getByRole('button', { name: 'Throw away' }).click();
  await expect(page).toHaveURL(/\/time\/rosters$/);

  // The planned shifts of a person: own page, or somebody the reader may see.
  await page.goto('/me/shifts');
  await expect(page.getByRole('heading', { level: 1, name: 'My shifts' })).toBeVisible();
  await expect(page.locator('main table tbody tr')).toHaveCount(28);
  await expect(page.getByText(/\d\d:\d\d to \d\d:\d\d/).first()).toBeVisible();
  await accessible(page, 'my shifts');
  await display(planner.context, { language: 'ur' });
  await page.setViewportSize({ width: 360, height: 800 });
  await page.reload();
  await expect(page.getByRole('heading', { level: 1, name: 'میری شفٹیں' })).toBeVisible();
  await expect(page.locator('main table tbody tr')).toHaveCount(28);
  await fitsWidth(page);
  await accessible(page, 'my shifts in Urdu');
  await shot(page, 'my-shifts-ur-360');
  noProblems(page);
  noProblems(hr.page);
  await planner.context.close();
  await hr.context.close();
});
