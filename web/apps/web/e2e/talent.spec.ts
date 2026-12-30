// The talent and planning screens of S1.73e end to end (FR-HRM-PRF-05 to PRF-08, WFP-01, WFP-02, FR-XM-32, NFR-11, NFR-12): real API host, real access engine, real PostgreSQL. A manager plans a
// one-on-one with a team member and gives them feedback; HR drafts a headcount plan that a second person approves; the six pages open in English and Urdu, right to left in Urdu, with no serious axe finding.
import { expect, test } from '@playwright/test';
import { accessible, display, fitsWidth, noProblems, person, server, shot } from './support';

test.describe.configure({ mode: 'serial' });

// The manager also holds the shipped line-manager role: its team is the direct reports only, whatever other scenarios on the same server have seeded (a browser-test role alone sees every employee).
const MANAGER = ['org.companies.read'];
const PLANNER = ['hrm.headcount_plans.read', 'hrm.headcount_plans.manage', 'org.companies.read', 'org.org_units.read', 'hrm.positions.read', 'hrm.grades.read'];
const APPROVER = ['hrm.headcount_plans.read', 'hrm.headcount_plans.approve', 'org.companies.read', 'org.org_units.read'];
const EVERYTHING = ['hrm.check_ins.use', 'hrm.feedback_entries.give', 'hrm.feedback_entries.read_team', 'hrm.team.read', 'hrm.employments.read', 'hrm.persons.read', ...PLANNER, ...APPROVER, 'hrm.calibration_adjustments.manage', 'hrm.talent_placements.manage', 'hrm.review_cycles.read', 'hrm.improvement_plans.manage', 'hrm.improvement_plans.oversee',
  'hrm.improvement_plans.read_own', 'hrm.succession_candidates.read', 'hrm.succession_candidates.manage', 'hrm.critical_roles.read'];

test('FR-HRM-PRF-07 a manager plans a one-on-one with a team member and gives them feedback', async ({ browser }) => {
  const manager = await person(browser, { permissions: MANAGER, baselineRole: 'line_manager', displayName: 'Mina Coach' });
  await server.leaveSeed(manager.username);
  const page = manager.page;
  await page.goto('/people/team');
  await page.getByRole('tab', { name: 'People' }).click();
  const colleague = (await page.getByRole('table').getByRole('row').nth(1).getByRole('cell').first().innerText()).split('\n')[0]!.trim();

  await page.goto('/performance/check-ins');
  await page.getByRole('button', { name: 'Plan a one-on-one' }).click();
  const dialog = page.getByRole('dialog');
  await dialog.getByRole('combobox', { name: 'Team member' }).fill(colleague);
  await page.getByRole('option', { name: new RegExp(colleague) }).first().click();
  for (const [part, value] of [['month', '12'], ['day', '15'], ['year', '2026']] as const) await dialog.getByRole('spinbutton', { name: new RegExp(part, 'i') }).fill(value);
  await dialog.getByRole('textbox', { name: 'Agenda' }).fill('Workload\nTraining');
  await accessible(page, 'plan a one-on-one');
  await dialog.getByRole('button', { name: 'Save' }).click();
  await expect(dialog).toHaveCount(0);
  await expect(page.getByText('Workload')).toBeVisible();
  await page.getByRole('textbox', { name: 'New agenda item' }).fill('Leave plans');
  await page.getByRole('button', { name: 'Add to the agenda' }).click();
  await expect(page.getByText('Leave plans')).toBeVisible();
  await accessible(page, 'one-on-ones');

  await page.goto('/performance/feedback');
  await page.getByRole('button', { name: 'Give feedback' }).click();
  const give = page.getByRole('dialog');
  await give.getByRole('combobox', { name: 'Colleague' }).fill(colleague);
  await page.getByRole('option', { name: new RegExp(colleague) }).first().click();
  await give.getByRole('textbox', { name: 'Text' }).fill('Clear and calm in the review meeting.');
  await accessible(page, 'give feedback');
  await give.getByRole('button', { name: 'Send' }).click();
  await expect(give).toHaveCount(0);
  await page.getByRole('tab', { name: 'Given' }).click();
  await expect(page.getByText('Clear and calm in the review meeting.')).toBeVisible();
  await shot(page, 'talent-feedback');
  noProblems(page);
  await manager.context.close();
});

test('FR-HRM-WFP-01 FR-XM-32 a headcount plan is drafted by one person and approved by another', async ({ browser }) => {
  await server.orgStructure('TAL');
  const planner = await person(browser, { permissions: PLANNER, displayName: 'Pia Planner' });
  const page = planner.page;
  await page.goto('/planning/headcount');
  await page.getByRole('button', { name: 'New plan' }).click();
  const dialog = page.getByRole('dialog');
  await dialog.getByRole('button', { name: /Organization unit/ }).click();
  await page.getByRole('option', { name: /Unit TEAM/ }).first().click();
  await dialog.getByRole('textbox', { name: 'Name' }).fill('Team plan 2027');
  await dialog.getByRole('textbox', { name: 'Scenario' }).fill('base');
  for (const group of ['From', 'To']) {
    const field = dialog.getByRole('group', { name: group });
    for (const [part, value] of [['month', group === 'From' ? '1' : '12'], ['day', group === 'From' ? '1' : '31'], ['year', '2027']] as const) await field.getByRole('spinbutton', { name: new RegExp(part, 'i') }).fill(value);
  }
  await accessible(page, 'new headcount plan');
  await dialog.getByRole('button', { name: 'Save' }).click();
  await expect(page.getByRole('heading', { name: /Team plan 2027/ })).toBeVisible();
  await expect(page.getByRole('button', { name: 'Approve', exact: true })).toHaveCount(0);
  const address = new URL(page.url()).pathname;

  const approver = await person(browser, { permissions: APPROVER, displayName: 'Ali Approver' });
  await approver.page.goto(address);
  await approver.page.getByRole('button', { name: 'Approve', exact: true }).click();
  await expect(approver.page.getByText('Approved', { exact: true })).toBeVisible();
  await accessible(approver.page, 'approved headcount plan');
  noProblems(page);
  noProblems(approver.page);
  await planner.context.close();
  await approver.context.close();
});

test('S1.73e the six pages in English and Urdu, at three widths', async ({ browser }) => {
  const hr = await person(browser, { permissions: EVERYTHING, displayName: 'Hina Talent' });
  const pages = [['calibration', '/performance/calibration'], ['feedback', '/performance/feedback'], ['check-ins', '/performance/check-ins'], ['plans', '/performance/plans'], ['headcount', '/planning/headcount'], ['succession', '/planning/succession']] as const;
  for (const language of ['en', 'ur'] as const) {
    await display(hr.context, { language });
    for (const [name, path] of pages) {
      await hr.page.goto(path);
      await expect(hr.page.getByRole('heading', { level: 1 })).toBeVisible();
      await expect(hr.page.locator('main [aria-busy="true"]')).toHaveCount(0);
      await expect(hr.page.locator('html')).toHaveAttribute('dir', language === 'ur' ? 'rtl' : 'ltr');
      for (const width of [360, 768, 1280]) {
        await hr.page.setViewportSize({ width, height: 800 });
        await fitsWidth(hr.page);
      }
      await accessible(hr.page, `${name} ${language}`);
      await shot(hr.page, `talent-${name}-${language}`);
    }
  }
  noProblems(hr.page);
  await hr.context.close();
});
