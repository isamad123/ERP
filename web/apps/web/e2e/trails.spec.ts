// Work trails end to end (slice S1.81d, CR-199 Part B3; R-1934 to R-1936, R-1949, R-2210): real API host, real access engine, real PostgreSQL, licence with trails. HR writes
// the company's rules, publishes the notice, records the legal review, names one employee and sees it wait for a second person; the employee reads the notice with who
// sees a trail and accepts it, in English, and reads it right to left in Urdu. The looking screens' map and tables are shown with a stubbed answer (a trail needs a
// phone, which the browser has none of; the server's own rules for it are tested in tests/Erp.IntegrationTests/Trails).
import { expect, test, type Page } from '@playwright/test';
import { accessible, display, noProblems, openPage, PASSWORD, person, server, shot } from './support';

test.describe.configure({ mode: 'serial' });

const HR = ['hrm.trails.configure', 'hrm.trails.assign', 'hrm.employments.read', 'org.companies.read', 'org.org_units.read'];

test('CR_199 HR sets up trails and the person reads and accepts the notice', async ({ browser }) => {
  const employee = await person(browser, { permissions: ['hrm.attendance.punch'], displayName: 'Tariq Trail' });
  const { meNo } = await server.attendanceSeed(employee.username);
  const hr = await person(browser, { permissions: HR, displayName: 'Huma Trails' });
  const page = hr.page;
  await page.goto('/time/trails');
  await expect(page.locator('main h1')).toHaveText('Work trails');

  // Rules: nothing has a built-in value.
  await page.getByRole('tab', { name: 'Rules' }).click();
  for (const [label, value] of [['Minutes between points', '5'], ['Least movement in metres', '50'], ['Worst accuracy accepted, in metres', '40'], ['Most points in a day', '200'],
    ['Most recording minutes in a day', '600'], ['Minutes after the shift ends', '30'], ['Days positions are kept', '60']] as const) {
    await page.getByLabel(label, { exact: true }).fill(value);
  }
  await page.getByRole('button', { name: 'Save the rules' }).click();
  await expect(page.getByText('Saved', { exact: true })).toBeVisible();
  await expect(page.getByText('Rules version 1')).toBeVisible();
  await accessible(page, 'trail rules en');
  await shot(page, 'trails-rules-en-1280');

  await page.getByRole('tab', { name: 'Notice' }).click();
  await page.getByRole('button', { name: 'New notice version' }).click();
  const draft = page.getByRole('dialog', { name: 'New notice version' });
  await draft.getByLabel('Title (English)').fill('Your work trail');
  await draft.getByLabel('Text (English)').fill('While you work, your way may be recorded between your check-in and check-out.');
  await draft.getByLabel('Title (Urdu)').fill('آپ کے کام کا راستہ');
  await draft.getByLabel('Text (Urdu)').fill('کام کے دوران حاضری لگانے اور ختم کرنے کے درمیان آپ کا راستہ ریکارڈ ہو سکتا ہے۔');
  await draft.getByRole('button', { name: 'Save' }).click();
  await expect(draft).toHaveCount(0);
  await page.getByRole('button', { name: 'Publish' }).click();
  await page.getByRole('alertdialog').getByRole('button', { name: 'Publish' }).click();
  await expect(page.getByText(/Your direct manager/).first()).toBeVisible();

  await page.getByRole('tab', { name: 'Switch' }).click();
  await expect(page.getByText('Work trails are OFF for this company.', { exact: false })).toBeVisible();
  await page.getByLabel('Who confirmed the legal review').fill('Counsel A');
  await page.getByLabel('Date of the confirmation').fill('2026-12-24');
  await page.getByLabel('Reason for the change').fill('Opinion received');
  await page.getByRole('button', { name: 'Save', exact: true }).click();
  await expect(page.getByText('Saved', { exact: true }).first()).toBeVisible();
  await accessible(page, 'trail switch en');

  await page.getByRole('tab', { name: 'Who is recorded' }).click();
  await page.getByRole('button', { name: 'New assignment' }).click();
  const dialog = page.getByRole('dialog', { name: 'New assignment' });
  await dialog.getByLabel('Employee numbers').fill(meNo);
  await dialog.getByRole('textbox', { name: /^Reason/ }).fill('Meter round');
  const last = dialog.getByRole('group', { name: 'Last day' });
  for (const [segment, text] of [['month', '12'], ['day', '31'], ['year', '2030']] as const) {
    await last.getByRole('spinbutton', { name: new RegExp(`^${segment},`, 'i') }).click();
    await page.keyboard.type(text);
  }
  await dialog.getByRole('button', { name: 'Check who this covers' }).click();
  await expect(dialog.getByText('A second person must approve it in the approvals screen.')).toBeVisible();
  await dialog.getByRole('button', { name: 'Send for approval' }).click();
  await expect(page.getByText('Sent for a second person to approve')).toBeVisible();
  noProblems(page);
  await hr.context.close();

  const mine = employee.page;
  await mine.goto('/me/trails');
  await expect(mine.locator('main h1')).toHaveText('My work trail');
  await expect(mine.getByRole('heading', { name: 'Who sees this' })).toBeVisible();
  await expect(mine.getByText(/Your direct manager/)).toBeVisible();
  await mine.getByRole('button', { name: 'Accept' }).click();
  await expect(mine.getByText(/You accepted on/)).toBeVisible();
  await accessible(mine, 'my trail en');
  await shot(mine, 'trails-mine-en-1280');
  noProblems(mine);
  await employee.context.close();

  const context = await browser.newContext({ viewport: { width: 1280, height: 900 } });
  await display(context, { language: 'ur' });
  const ur = await openPage(context);
  await ur.goto('/sign-in');
  await ur.locator('input[name="username"]').fill(employee.username);
  await ur.locator('input[name="password"]').fill(PASSWORD);
  await ur.locator('button[type="submit"]').click();
  await expect(ur.locator('.erp-shell main h1')).toBeVisible();
  await ur.goto('/me/trails');
  await expect(ur.locator('main h1')).toHaveText('میرا کام کا راستہ');
  await expect(ur.getByRole('heading', { name: 'اسے کون دیکھتا ہے' })).toBeVisible();
  expect(await ur.evaluate(() => document.documentElement.dir)).toBe('rtl');
  await accessible(ur, 'my trail ur');
  await shot(ur, 'trails-mine-ur-1280');
  noProblems(ur);
  await context.close();
});

async function stub(page: Page) {
  await page.route('**/api/hrm/trails/people?*', (route) => route.fulfill({ json: { date: '2027-03-10', total: 1, people: [{ employmentId: 'e1', employeeNo: 'E-101', name: 'Ali Example', state: 'accepted' }] } }));
  await page.route('**/api/hrm/trails/team?*', (route) => route.fulfill({ json: {
    employmentId: 'e1', employeeNo: 'E-101', from: '2027-03-10', to: '2027-03-10', shows: { periods: true, route: true, times: true }, map: { tileUrl: null, attribution: null },
    sessions: [{ date: '2027-03-10', sessionId: 's1', openedAt: '2027-03-10T04:00:00Z', closedAt: '2027-03-10T09:00:00Z', gaps: [{ from: '2027-03-10T06:00:00Z', to: '2027-03-10T06:20:00Z' }],
      line: [[[24.86, 67.0], [24.864, 67.004], [24.866, 67.01]], [[24.87, 67.014], [24.874, 67.012]]],
      places: [{ at: '2027-03-10T04:05:00Z', place: [24.86, 67.0] }, { at: '2027-03-10T05:00:00Z', place: [24.866, 67.01] }, { at: '2027-03-10T07:00:00Z', place: [24.874, 67.012] }] }],
  } }));
}

test('CR_199 R_1949 the supervisor view draws only the answer, on a plain grid with tables', async ({ browser }) => {
  const viewer = await person(browser, { permissions: ['hrm.trails.read_team', 'org.companies.read'], displayName: 'Sana Supervisor' });
  const page = viewer.page;
  await stub(page);
  await page.goto('/time/trails');
  await page.getByRole('button', { name: /Employee/ }).click();
  await page.getByRole('option', { name: /E-101/ }).click();
  await page.getByRole('button', { name: 'Show', exact: true }).click();
  await expect(page.getByRole('img', { name: /Trail of E-101/ })).toBeVisible();
  await expect(page.getByRole('table', { name: 'Times and places of recording 1' })).toBeVisible();
  await expect(page.locator('svg.erp-map-canvas image')).toHaveCount(0);
  await expect(page.locator('.erp-map-line polyline')).toHaveCount(2);
  await accessible(page, 'trail team en');
  await shot(page, 'trails-team-en-1280');
  noProblems(page);
  await viewer.context.close();

  // The same answer read right to left: the map is geographic and not mirrored, its tables are.
  const context = await browser.newContext({ viewport: { width: 1280, height: 900 } });
  await display(context, { language: 'ur' });
  const ur = await openPage(context);
  await stub(ur);
  await ur.goto('/sign-in');
  await ur.locator('input[name="username"]').fill(viewer.username);
  await ur.locator('input[name="password"]').fill(PASSWORD);
  await ur.locator('button[type="submit"]').click();
  await expect(ur.locator('.erp-shell main h1')).toBeVisible();
  await ur.goto('/time/trails');
  await ur.getByRole('button', { name: /ملازم/ }).click();
  await ur.getByRole('option', { name: /E-101/ }).click();
  await ur.getByRole('button', { name: 'دکھائیں', exact: true }).click();
  await expect(ur.locator('.erp-map-line polyline')).toHaveCount(2);
  expect(await ur.evaluate(() => document.documentElement.dir)).toBe('rtl');
  await accessible(ur, 'trail team ur');
  await shot(ur, 'trails-team-ur-1280');
  noProblems(ur);
  await context.close();
});
