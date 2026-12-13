// The parallel-run comparison screen end to end (slice S1.62a; FR-HRM-PAY-35, GHR-06): real API host, real access engine, real PostgreSQL. It checks only what needs no payroll run: the screen opens from the
// menu for a person with the permission, shows the empty state, the new-comparison dialog opens and refuses to create before the required fields are filled, and a person without the permission has no menu
// entry and is refused. The comparison itself is covered by the integration tests of the server and the component tests of the screen.
import { expect, test } from '@playwright/test';
import { accessible, menu, noProblems, person } from './support';

test.describe.configure({ mode: 'serial' });

const OFFICER = ['hrm.parallel_runs.read', 'hrm.parallel_runs.manage', 'hrm.pay_runs.read', 'org.companies.read'];

test('FR-HRM-PAY-35 the parallel run screen opens from the menu, shows the empty state and the new comparison dialog asks for what it needs', async ({ browser }) => {
  const officer = await person(browser, { permissions: OFFICER, displayName: 'Pia Payroll' });
  const page = officer.page;
  await page.reload();
  await menu(page).getByRole('link', { name: 'Parallel run' }).click();
  await expect(page).toHaveURL(/\/payroll\/parallel$/);
  await expect(page.getByRole('heading', { name: 'Parallel run comparison', level: 1 })).toBeVisible();
  await expect(page.getByText('There are no comparisons yet. Start one from a locked pay run.')).toBeVisible();
  for (const tab of ['Comparisons', 'Differences', 'Report', 'Mappings']) await expect(page.getByRole('tab', { name: tab })).toBeVisible();
  await accessible(page, 'parallel run empty');

  await page.getByRole('button', { name: 'New comparison' }).click();
  const dialog = page.getByRole('dialog');
  await expect(dialog.getByRole('heading', { name: 'New comparison' })).toBeVisible();
  await expect(dialog.getByRole('button', { name: 'Create' })).toBeDisabled();
  await dialog.getByRole('textbox', { name: /Name of the legacy payroll/ }).fill('Old system');
  await expect(dialog.getByRole('button', { name: 'Create' })).toBeDisabled(); // a locked pay run is still needed
  await dialog.getByRole('button', { name: 'Cancel' }).click();
  await expect(dialog).toHaveCount(0);

  await page.getByRole('tab', { name: 'Mappings' }).click();
  await expect(page.getByText('There are no mappings yet.')).toBeVisible();
  noProblems(page);
  await officer.context.close();
});

test('FR-HRM-PAY-35 a person without the permission has no menu entry and the page refuses them', async ({ browser }) => {
  const reader = await person(browser, { permissions: ['hrm.pay_runs.read'], displayName: 'Omar Reader' });
  await reader.page.reload();
  await expect(menu(reader.page).getByRole('link', { name: 'Parallel run' })).toHaveCount(0);
  await reader.page.goto('/payroll/parallel');
  await expect(reader.page.getByRole('heading', { name: 'You cannot open this page', level: 1 })).toBeVisible();
  noProblems(reader.page);
  await reader.context.close();
});
