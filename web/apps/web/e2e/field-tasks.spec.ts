// The field task screens of S1.67c end to end (FR-HRM-TFA-01 to -70, NFR-11, NFR-12): real API host, real access engine, real PostgreSQL. A manager opens every task screen in English and
// Urdu (light and dark) at 360, 768 and 1280 pixels: no sideways scroll, right to left in Urdu, a name and a way in for every state, no serious axe finding. A task type is made through the
// screen, a draft task is made from it and lands on the assignment page (so the screens' requests are the ones the server takes), the type dialog starts with no position moment ticked,
// and a person without the rights sees the denied states.
import { expect, test } from '@playwright/test';
import { accessible, display, fitsWidth, noProblems, openPage, PASSWORD, person, shot } from './support';

test.describe.configure({ mode: 'serial' });

const MANAGER = [
  'hrm.tasks.read', 'hrm.tasks.create', 'hrm.tasks.assign', 'hrm.tasks.cancel', 'hrm.tasks.update', 'hrm.tasks.review', 'hrm.tasks.view_evidence', 'hrm.tasks.reports.read', 'hrm.tasks.map',
  'hrm.task_types.manage', 'hrm.task_templates.manage', 'hrm.employments.read', 'org.companies.read',
];

test('FR-HRM-TFA-25 the task screens open in English and Urdu at three widths with nothing to scan or scroll sideways', async ({ browser }) => {
  const user = await person(browser, { permissions: MANAGER, displayName: 'Mina Tasks' });
  await user.context.close();
  const screens = [
    { path: '/tasks/mine', name: 'mine', ready: 'main h1' },
    { path: '/tasks', name: 'list', ready: 'main h1' },
    { path: '/tasks/new', name: 'form', ready: 'main h1' },
    { path: '/tasks/setup', name: 'setup', ready: 'main h1' },
    { path: '/tasks/map', name: 'map', ready: 'main h1' },
    { path: '/tasks/reports', name: 'reports', ready: 'main h1' },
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
            await accessible(page, `tasks ${screen.name} ${language} ${scheme}`);
            await shot(page, `tasks-${screen.name}-${language}-${scheme}-${width}`);
          }
        }
      }

      noProblems(page);
      await context.close();
    }
  }
});

test('FR-HRM-TFA-07, -01 a manager makes a task type and a draft task through the screens, and the draft waits on the assignment page', async ({ browser }) => {
  const user = await person(browser, { permissions: MANAGER, displayName: 'Mina Tasks Two' });
  const page = user.page;
  await page.goto('/tasks/setup');
  await expect(page.getByText('No task types yet')).toBeVisible();
  await page.getByRole('button', { name: 'New task type' }).click();
  const dialog = page.getByRole('dialog', { name: 'New task type' });
  await expect(dialog).toBeVisible();
  for (const name of ['At the start', 'At a progress update', 'At a checkpoint', 'When submitting']) await expect(dialog.getByRole('checkbox', { name })).not.toBeChecked();
  await expect(dialog.getByRole('button', { name: 'Save' })).toBeDisabled();
  await accessible(page, 'tasks type dialog');
  await dialog.getByRole('textbox', { name: /Code/ }).fill('gate_check');
  await dialog.getByRole('textbox', { name: /Name \(English\)/ }).fill('Gate check');
  await dialog.getByRole('button', { name: 'Save' }).click();
  await expect(page.getByText('Task type created.')).toBeVisible();
  await expect(page.getByRole('table', { name: 'Task types' }).getByText('Gate check')).toBeVisible();

  await page.goto('/tasks/new');
  await page.getByRole('button', { name: /Type of task/ }).click();
  await page.getByRole('option', { name: 'Gate check' }).click();
  await page.getByRole('textbox', { name: /^Title/ }).fill('Check the north gate');
  await page.getByRole('button', { name: 'Add a checkpoint' }).click();
  await page.getByRole('textbox', { name: 'Checkpoint 1' }).fill('Lock the door');
  await page.getByRole('button', { name: 'Save the draft' }).click();
  await expect(page.getByRole('heading', { name: 'Assign the task' })).toBeVisible();
  await expect(page.getByText('Check the north gate').first()).toBeVisible();
  await accessible(page, 'tasks assign page');

  await page.goto('/tasks');
  await expect(page.getByRole('table', { name: 'Field tasks' }).getByText('Check the north gate')).toBeVisible();
  await page.getByRole('table', { name: 'Field tasks' }).getByRole('button', { name: /TSK-/ }).click();
  await expect(page.getByRole('heading', { name: 'Check the north gate' })).toBeVisible();
  await expect(page.getByRole('button', { name: 'Assign the task' })).toBeVisible();
  await expect(page.getByRole('button', { name: 'Change the draft' })).toBeVisible();
  await accessible(page, 'tasks page draft');
  noProblems(page);
  await user.context.close();
});

test('FR-HRM-TFA-25 a person without the rights sees the denied states and an employee opens an empty task list', async ({ browser }) => {
  const nobody = await person(browser, { permissions: ['hrm.tasks.read'], displayName: 'Nobody Tasks' });
  await nobody.page.goto('/tasks/setup');
  await expect(nobody.page.getByRole('heading', { name: 'You cannot open this page' })).toBeVisible();
  await nobody.page.goto('/tasks/reports');
  await expect(nobody.page.getByRole('heading', { name: 'You cannot open this page' })).toBeVisible();
  noProblems(nobody.page);
  await nobody.context.close();

  const employee = await person(browser, { permissions: ['hrm.tasks.update'], displayName: 'Employee Tasks' });
  await employee.page.goto('/tasks/mine');
  await expect(employee.page.getByText('No tasks match')).toBeVisible();
  await accessible(employee.page, 'tasks mine empty');
  noProblems(employee.page);
  await employee.context.close();
});
