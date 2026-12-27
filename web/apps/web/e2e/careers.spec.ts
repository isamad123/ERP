// The public careers page and the internal recruitment screen end to end (slice S1.66a; FR-HRM-REC-01, REC-03, BR-12, D-02): real API host, real access engine, real PostgreSQL.
// The careers page is closed until the customer switches it on with a privacy notice and both rate limits; then it opens without a sign-in on the customer's own address and
// an unknown posting is "not found". The recruitment screen opens from the menu for a person with the permission and its new hiring request dialog asks for what it needs.
// Applying (code, files, consent) is covered by the integration tests of the server and the component tests of the page.
import { expect, test } from '@playwright/test';
import { accessible, freshContext, menu, noProblems, openPage, person, server } from './support';

test.describe.configure({ mode: 'serial' });

const CAREERS = [
  ['hrm.rec.careers_enabled', 'true'],
  ['hrm.rec.privacy_notice_version', '"test-notice-1"'],
  ['hrm.rec.privacy_notice_en', '"TEST privacy notice."'],
  ['hrm.rec.privacy_notice_ur', '"TEST رازداری کا نوٹس۔"'],
  ['hrm.rec.public_rate_per_minute', '60'],
  ['hrm.rec.public_customer_rate_per_minute', '600'],
] as const;

test('FR-HRM-REC-03 the careers page stays closed until set up, then opens without a sign-in', async ({ browser }) => {
  const context = await freshContext(browser);
  const page = await openPage(context);
  try {
    await page.goto('/careers');
    await expect(page.getByRole('heading', { name: 'Careers', level: 1, exact: true })).toBeVisible();
    await expect(page.getByText('The careers page is not available at the moment.')).toBeVisible();

    for (const [key, value] of CAREERS) await server.setting(key, value);
    await page.reload();
    await expect(page.getByRole('search')).toBeVisible();
    await expect(page.getByRole('textbox', { name: 'Search jobs' })).toBeVisible();
    await expect(page.getByRole('link', { name: 'My applications' })).toBeVisible();
    await accessible(page, 'careers list');

    await page.goto(`/careers/${'0'.repeat(32)}`);
    await expect(page.getByText('This job is not open for applications.')).toBeVisible();

    await page.goto('/careers/account');
    await expect(page.getByRole('heading', { name: 'My applications', level: 1 })).toBeVisible();
    await expect(page.getByRole('textbox', { name: 'E-mail' })).toBeVisible();
    await accessible(page, 'careers account');
    // Nothing of the candidate is kept in the browser's storage (BR-12).
    // (only the display preference the test itself set: language, theme and density).
    expect(await page.evaluate(() => [Object.keys(localStorage).filter((k) => k !== 'erp.display'), sessionStorage.length])).toEqual([[], 0]);
    noProblems(page);
  } finally {
    for (const [key] of CAREERS) await server.clearSetting(key);
    await context.close();
  }
});

test('FR-HRM-REC-01 the recruitment screen opens from the menu and the new hiring request asks for what it needs', async ({ browser }) => {
  const recruiter = await person(browser, { permissions: ['hrm.requisitions.read', 'hrm.requisitions.manage', 'hrm.job_postings.read', 'hrm.applications.read', 'org.companies.read', 'org.org_units.read'], displayName: 'Rafi Recruiter' });
  const page = recruiter.page;
  await page.reload();
  await menu(page).getByRole('link', { name: 'Recruitment' }).click();
  await expect(page).toHaveURL(/\/recruitment$/);
  await expect(page.getByRole('heading', { name: 'Recruitment', level: 1 })).toBeVisible();
  for (const tab of ['Hiring requests', 'Job postings', 'Applications']) await expect(page.getByRole('tab', { name: tab })).toBeVisible();
  await expect(page.getByRole('tab', { name: 'Candidates' })).toHaveCount(0);
  await expect(page.getByText('No hiring requests yet.')).toBeVisible();
  await accessible(page, 'recruitment empty');

  await page.getByRole('button', { name: 'New hiring request' }).click();
  const dialog = page.getByRole('dialog');
  await expect(dialog.getByRole('button', { name: 'Save' })).toBeDisabled();
  await dialog.getByRole('textbox', { name: /Job title/ }).fill('TEST Clerk');
  await expect(dialog.getByRole('button', { name: 'Save' })).toBeDisabled(); // a unit is still needed
  noProblems(page);
  await recruiter.context.close();
});

test('FR-HRM-REC-01 a person without the permission has no menu entry and the page refuses them', async ({ browser }) => {
  const reader = await person(browser, { permissions: ['hrm.employments.read'], displayName: 'Nadia Nobody' });
  await reader.page.reload();
  await expect(menu(reader.page).getByRole('link', { name: 'Recruitment' })).toHaveCount(0);
  await reader.page.goto('/recruitment');
  await expect(reader.page.getByRole('heading', { name: 'You cannot open this page', level: 1 })).toBeVisible();
  noProblems(reader.page);
  await reader.context.close();
});
