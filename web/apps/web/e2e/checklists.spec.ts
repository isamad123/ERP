// The checklist screens of S1.25a end to end (FR-HRM-ONB-01, ONB-04, NFR-11, NFR-12): real API host, real access engine, real PostgreSQL. HR opens the onboarding overview and the checklist templates and
// every employee opens "My checklist tasks", in English and Urdu (light and dark) at 360, 768 and 1280 pixels: no sideways scroll, right to left in Urdu, a name and a way in for every state, no serious
// axe finding. The start and template dialogs are opened and checked, and a person without the rights sees the denied state.
import { expect, test } from '@playwright/test';
import { accessible, display, fitsWidth, noProblems, openPage, PASSWORD, person, shot } from './support';

test.describe.configure({ mode: 'serial' });

const HR = [
  'hrm.checklists.read', 'hrm.checklists.create', 'hrm.checklists.update', 'hrm.checklist_items.read', 'hrm.checklist_items.update', 'hrm.checklist_items.waive',
  'hrm.checklist_templates.read', 'hrm.checklist_templates.create', 'hrm.checklist_templates.update', 'hrm.checklist_templates.delete', 'hrm.employments.read', 'hrm.persons.read', 'org.companies.read',
];

test('FR-HRM-ONB-01 the checklist screens open in English and Urdu at three widths with nothing to scan or scroll sideways', async ({ browser }) => {
  const user = await person(browser, { permissions: HR, displayName: 'Hira Checklists' });
  await user.context.close();
  const screens = [
    { path: '/people/onboarding', name: 'overview', ready: 'main h1' },
    { path: '/people/checklist-templates', name: 'templates', ready: 'main h1' },
    { path: '/me/tasks', name: 'tasks', ready: 'main h1' },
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
            await accessible(page, `checklists ${screen.name} ${language} ${scheme}`);
            await shot(page, `checklists-${screen.name}-${language}-${scheme}-${width}`);
          }
        }
      }

      noProblems(page);
      await context.close();
    }
  }
});

test('FR-HRM-ONB-01 HR can open the start dialog and the template editor, and nothing is sent until the form is complete', async ({ browser }) => {
  const user = await person(browser, { permissions: HR, displayName: 'Hira Checklists Two' });
  const page = user.page;
  await page.goto('/people/onboarding');
  await expect(page.getByText('No checklists yet')).toBeVisible();
  await page.getByRole('button', { name: 'Start a checklist' }).click();
  await expect(page.getByRole('dialog', { name: 'Start an onboarding checklist' })).toBeVisible();
  await expect(page.getByRole('button', { name: 'Start the checklist' })).toBeDisabled();
  await accessible(page, 'checklists start dialog');
  await page.keyboard.press('Escape');

  await page.goto('/people/checklist-templates');
  await expect(page.getByText('No templates yet')).toBeVisible();
  await page.getByRole('button', { name: 'Add a template' }).click();
  await expect(page.getByRole('dialog', { name: 'Add a checklist template' })).toBeVisible();
  await expect(page.getByRole('button', { name: 'Save the template' })).toBeDisabled();
  await page.getByRole('button', { name: 'Add a task' }).click();
  await expect(page.getByRole('textbox', { name: /Title in English/ })).toBeVisible();
  await accessible(page, 'checklists template dialog');
  noProblems(page);
  await user.context.close();
});

test('FR-HRM-ONB-01 a person without the rights sees the denied states and an employee opens an empty task list', async ({ browser }) => {
  const nobody = await person(browser, { permissions: ['hrm.checklists.read'], displayName: 'Nobody Checklists' });
  await nobody.page.goto('/people/checklist-templates');
  await expect(nobody.page.getByRole('heading', { name: 'You cannot open this page' })).toBeVisible();
  await nobody.page.goto('/me/tasks');
  await expect(nobody.page.getByRole('heading', { name: 'You cannot open this page' })).toBeVisible();
  noProblems(nobody.page);
  await nobody.context.close();

  const employee = await person(browser, { permissions: ['hrm.checklist_items.read', 'hrm.checklist_items.update'], displayName: 'Employee Checklists' });
  await employee.page.goto('/me/tasks');
  await expect(employee.page.getByText('No tasks for you')).toBeVisible();
  await accessible(employee.page, 'checklists tasks empty');
  noProblems(employee.page);
  await employee.context.close();
});
