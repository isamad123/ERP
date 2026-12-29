// Choosing people and records on the forms (gap part G2; R-3255, R-3256): real API host, real access engine, real PostgreSQL. A headcount budget names one of more than
// 200 departments (a searching list in the shared form), and HR finds an employee on the leave account by typing a name (the one employee picker).
import { expect, test } from '@playwright/test';
import { accessible, field, person, server, shot, type Person } from './support';

test.describe.configure({ mode: 'serial' });

let hr: Person;
let seed: Awaited<ReturnType<typeof server.salarySeed>>;
const mark = `g2${Math.random().toString(36).slice(2, 7)}`;

test.beforeAll(async ({ browser }) => {
  hr = await person(browser, {
    permissions: ['hrm.headcount_budgets.create', 'hrm.headcount_budgets.read', 'hrm.grades.read', 'org.org_units.read', 'org.companies.read', 'hrm.employments.read', 'hrm.persons.read',
      'hrm.leave_ledger.read', 'hrm.leave_ledger.post', 'hrm.leave_types.read'],
    displayName: 'Gul Picker',
  });
  seed = await server.salarySeed();
  await server.orgStructure(mark, 230);
});
test.afterAll(async () => {
  await hr.context.close();
});

test('FR-HRM-POS-01 a headcount budget names a department past the first 200, by keyboard', async () => {
  const page = hr.page;
  await page.goto('/hr/headcount/new');
  const unit = page.getByRole('combobox', { name: /Org unit/ });
  await expect(unit).toBeEnabled();
  await unit.pressSequentially(`${mark} 230`);
  await expect(page.getByRole('option', { name: new RegExp(`Unit ${mark} 230`) })).toBeVisible();
  await unit.press('ArrowDown');
  await unit.press('Enter');
  await expect(unit).toHaveValue(`Unit ${mark} 230`);
  await field(page, 'Sanctioned count').fill('3');
  await accessible(page, 'headcount budget with a searched department');
  await shot(page, 'pickers-department');
});

test('FR-HRM-LVE-10 HR finds an employee on the leave account by typing their name', async () => {
  const page = hr.page;
  await page.goto('/time/leave-admin/ledger');
  const who = page.getByRole('combobox', { name: /Employee/ });
  await who.pressSequentially(seed.name);
  await page.getByRole('option', { name: new RegExp(seed.name) }).click();
  await expect(who).not.toHaveValue('');
  await accessible(page, 'leave account with a chosen employee');
});
