// The policy publication screens of S1.24c end to end (FR-HRM-DOC-06, NFR-11, NFR-12): real API host, real access engine, real PostgreSQL. HR opens the policy publications screen and the employee opens
// "Letters and policies to acknowledge" with its policies section, in English and Urdu (light and dark) at 360, 768 and 1280 pixels: no sideways scroll, right to left in Urdu, a name and a way in for
// every state, no serious axe finding. The new policy dialog is opened and checked, and a person without the rights sees the denied state.
import { expect, test } from '@playwright/test';
import { accessible, display, fitsWidth, noProblems, openPage, PASSWORD, person, shot } from './support';

test.describe.configure({ mode: 'serial' });

const HR = [
  'hrm.policy_publications.read', 'hrm.policy_publications.create', 'hrm.policy_publications.update', 'hrm.policy_publications.publish', 'hrm.policy_publications.withdraw',
  'hrm.policy_acknowledgements.create', 'hrm.employee_letters.read', 'hrm.employee_letters.acknowledge', 'hrm.employments.read', 'hrm.persons.read', 'org.companies.read',
];

test('FR-HRM-DOC-06 the publication screens open in English and Urdu at three widths with nothing to scan or scroll sideways', async ({ browser }) => {
  const user = await person(browser, { permissions: HR, displayName: 'Hira Publications' });
  await user.context.close();
  const screens = [
    { path: '/people/policy-publications', name: 'publications', ready: 'main h1' },
    { path: '/me/letters', name: 'mine', ready: 'main h1' },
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
            await accessible(page, `publications ${screen.name} ${language} ${scheme}`);
            await shot(page, `publications-${screen.name}-${language}-${scheme}-${width}`);
          }
        }
      }

      noProblems(page);
      await context.close();
    }
  }
});

test('FR-HRM-DOC-06 HR can open the new policy dialog and nothing is saved until the code and the PDF are given', async ({ browser }) => {
  const user = await person(browser, { permissions: HR, displayName: 'Hira Publications Two' });
  const page = user.page;
  await page.goto('/people/policy-publications');
  await expect(page.getByText('No policy publications')).toBeVisible();
  await page.getByRole('button', { name: 'New policy' }).click();
  await expect(page.getByRole('dialog')).toBeVisible();
  await expect(page.getByRole('button', { name: 'Save the draft' })).toBeDisabled();
  await accessible(page, 'publications new dialog');
  await page.keyboard.press('Escape');
  noProblems(page);
  await user.context.close();
});

test('FR-HRM-DOC-06 a person without the rights sees the denied state and the employee section opens empty', async ({ browser }) => {
  const nobody = await person(browser, { permissions: ['hrm.policy_publications.read'], displayName: 'Nobody Publications' });
  await nobody.page.goto('/people/policy-publications');
  await expect(nobody.page.getByRole('heading', { name: 'You cannot open this page' })).toBeVisible();
  noProblems(nobody.page);
  await nobody.context.close();

  const employee = await person(browser, { permissions: ['hrm.employee_letters.read', 'hrm.employee_letters.acknowledge', 'hrm.policy_acknowledgements.create'], displayName: 'Employee Publications' });
  await employee.page.goto('/me/letters');
  await expect(employee.page.getByText('No policies to accept')).toBeVisible();
  await accessible(employee.page, 'publications mine empty');
  noProblems(employee.page);
  await employee.context.close();
});
