// The compliance screens of S1.46a end to end (FR-HRM-CPL-01, CPL-02, CPL-04, NFR-11, NFR-12): real API host, real access engine, real PostgreSQL. A compliance officer opens the calendar, the task list, the
// obligations, the registers and the pack release preview in English and Urdu (light and dark) at 360, 768 and 1280 pixels: no sideways scroll, right to left in Urdu, a name and a way in for every state,
// no serious axe finding. An obligation is added through the screen and its tasks appear; a person without the rights sees the denied state. No date is asserted: the tasks follow the company's own date.
import { expect, test } from '@playwright/test';
import { accessible, display, fitsWidth, noProblems, openPage, PASSWORD, person, shot } from './support';

test.describe.configure({ mode: 'serial' });

const OFFICER = [
  'hrm.compliance_tasks.read', 'hrm.compliance_tasks.update', 'hrm.compliance_obligations.read', 'hrm.compliance_obligations.create', 'hrm.compliance_obligations.update', 'hrm.compliance_obligations.delete',
  'hrm.statutory_return_templates.read', 'hrm.statutory_return_templates.create', 'hrm.statutory_return_templates.update', 'hrm.statutory_return_templates.delete', 'hrm.compliance_registers.run',
  'cfg.installed_packs.read', 'iam.roles.read', 'org.companies.read',
];

test('FR-HRM-CPL-01 the compliance screens open in English and Urdu at three widths with nothing to scan or scroll sideways', async ({ browser }) => {
  const user = await person(browser, { permissions: OFFICER, displayName: 'Cora Compliance' });
  await user.context.close();
  const tabs = [
    { name: { en: 'Calendar', ur: 'کیلنڈر' }, key: 'calendar' },
    { name: { en: 'Tasks', ur: 'کام' }, key: 'tasks' },
    { name: { en: 'Obligations', ur: 'ذمہ داریاں' }, key: 'obligations' },
    { name: { en: 'Registers', ur: 'رجسٹر' }, key: 'registers' },
    { name: { en: 'Pack releases', ur: 'پیک کے اجراء' }, key: 'packs' },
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
        await page.goto('/payroll/compliance');
        await expect(page.locator('main h1').first()).toBeVisible();
        expect(await page.evaluate(() => document.documentElement.dir)).toBe(language === 'ur' ? 'rtl' : 'ltr');
        for (const tab of tabs) {
          await page.getByRole('tab', { name: tab.name[language] }).click();
          await expect(page.locator('main [aria-busy="true"]')).toHaveCount(0);
          await fitsWidth(page).catch((e: Error) => { throw new Error(`${tab.key} ${language} ${scheme} ${width}: ${e.message}`); });
          if (width === 1280) {
            await accessible(page, `compliance ${tab.key} ${language} ${scheme}`);
            await shot(page, `compliance-${tab.key}-${language}-${scheme}-${width}`);
          }
        }
      }

      noProblems(page);
      await context.close();
    }
  }
});

test('FR-HRM-CPL-01 an obligation added on the screen makes its tasks, and nothing is sent until the form is complete', async ({ browser }) => {
  const user = await person(browser, { permissions: OFFICER, displayName: 'Cora Compliance Two' });
  const page = user.page;
  await page.goto('/payroll/compliance');
  await page.getByRole('tab', { name: 'Obligations' }).click();
  await expect(page.getByText('No obligations yet')).toBeVisible();
  await page.getByRole('button', { name: 'Add an obligation' }).click();
  const dialog = page.getByRole('dialog', { name: 'New obligation' });
  await expect(dialog).toBeVisible();
  await expect(dialog.getByRole('button', { name: 'Save' })).toBeDisabled();
  await accessible(page, 'compliance obligation dialog');
  await dialog.getByRole('textbox', { name: /^Code/ }).fill('E2E1');
  await dialog.getByRole('textbox', { name: /Name in English/ }).fill('Monthly check');
  await dialog.getByRole('textbox', { name: /^Authority/ }).fill('Test authority');
  await dialog.getByRole('textbox', { name: /Reminder days/ }).fill('7');
  await dialog.getByRole('button', { name: 'Save' }).click();
  await expect(page.getByRole('region', { name: 'Compliance obligations' }).getByText('Monthly check')).toBeVisible();

  await page.getByRole('tab', { name: 'Tasks' }).click();
  const tasks = page.getByRole('region', { name: 'Compliance tasks' });
  await expect(tasks.getByText('Monthly check').first()).toBeVisible();
  await tasks.getByRole('button', { name: 'Open' }).first().click();
  const task = page.getByRole('dialog', { name: 'Monthly check' });
  await expect(task).toBeVisible();
  await task.getByRole('button', { name: 'Not applicable' }).click();
  await expect(task.getByRole('button', { name: 'Mark not applicable' })).toBeDisabled();
  await accessible(page, 'compliance task dialog');
  await task.getByRole('textbox', { name: /Why does this not apply/ }).fill('Not for this test');
  await task.getByRole('button', { name: 'Mark not applicable' }).click();
  await expect(page.getByText('The task is marked not applicable.')).toBeVisible();
  noProblems(page);
  await user.context.close();
});

test('FR-HRM-CPL-01 a person without the rights sees the denied state and a reader sees no way to change anything', async ({ browser }) => {
  const nobody = await person(browser, { permissions: ['org.companies.read'], displayName: 'Nobody Compliance' });
  await nobody.page.goto('/payroll/compliance');
  await expect(nobody.page.getByRole('heading', { name: 'You cannot open this page' })).toBeVisible();
  noProblems(nobody.page);
  await nobody.context.close();

  const reader = await person(browser, { permissions: ['hrm.compliance_tasks.read', 'org.companies.read'], displayName: 'Reader Compliance' });
  await reader.page.goto('/payroll/compliance');
  await expect(reader.page.getByRole('tab', { name: 'Tasks' })).toBeVisible();
  await expect(reader.page.getByRole('tab', { name: 'Obligations' })).toHaveCount(0);
  await expect(reader.page.getByRole('tab', { name: 'Registers' })).toHaveCount(0);
  await accessible(reader.page, 'compliance reader');
  noProblems(reader.page);
  await reader.context.close();
});
