// The document vault screens of S1.24a end to end (FR-HRM-DOC-01 to DOC-03, GHR-02, NFR-11, NFR-12): real API host, real access engine, real PostgreSQL. HR opens the vault (papers and document types)
// and the employee opens "My documents", in English and Urdu (light and dark) at 360, 768 and 1280 pixels: no sideways scroll, right to left in Urdu, a name and a way in for every state, no serious
// axe finding. The request dialog is opened and checked, and a person without the rights sees the denied state.
import { expect, test } from '@playwright/test';
import { accessible, display, fitsWidth, noProblems, openPage, PASSWORD, person, shot } from './support';

test.describe.configure({ mode: 'serial' });

const HR = [
  'hrm.employee_documents.read', 'hrm.employee_documents.create', 'hrm.employee_documents.update', 'hrm.employee_documents.delete', 'hrm.employee_documents.verify', 'hrm.document_requests.create',
  'hrm.document_types.manage', 'hrm.employments.read', 'hrm.persons.read', 'org.companies.read',
];

test('FR-HRM-DOC-01 FR-HRM-DOC-02 the document screens open in English and Urdu at three widths with nothing to scan or scroll sideways', async ({ browser }) => {
  const user = await person(browser, { permissions: HR, displayName: 'Hira Documents' });
  await user.context.close();
  const screens = [
    { path: '/people/documents', name: 'vault', ready: 'main [role="tablist"]' },
    { path: '/me/documents', name: 'mine', ready: 'main h1' },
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
            await accessible(page, `documents ${screen.name} ${language} ${scheme}`);
            await shot(page, `documents-${screen.name}-${language}-${scheme}-${width}`);
          }
        }
      }

      noProblems(page);
      await context.close();
    }
  }
});

test('FR-HRM-DOC-02 HR can open the request dialog and the document types, and the request is not sent until it is complete', async ({ browser }) => {
  const user = await person(browser, { permissions: HR, displayName: 'Hira Documents Two' });
  const page = user.page;
  await page.goto('/people/documents');
  await expect(page.getByRole('tab', { name: 'Papers' })).toBeVisible();
  await expect(page.getByText('No papers match')).toBeVisible();
  await page.getByRole('button', { name: 'Ask for papers' }).click();
  await expect(page.getByRole('dialog')).toBeVisible();
  await expect(page.getByRole('button', { name: 'Send the request' })).toBeDisabled();
  await accessible(page, 'documents request dialog');
  await page.keyboard.press('Escape');
  await page.getByRole('tab', { name: 'Document types' }).click();
  await expect(page.getByRole('region', { name: 'Document types' })).toBeVisible();
  await expect(page.getByText('National identity card')).toBeVisible();
  await page.getByRole('button', { name: 'Add a type' }).click();
  await expect(page.getByRole('dialog', { name: 'Add a document type' })).toBeVisible();
  await expect(page.getByRole('button', { name: 'Save' })).toBeDisabled();
  await accessible(page, 'documents type dialog');
  noProblems(page);
  await user.context.close();
});

test('FR-HRM-DOC-01 a person without the rights sees the denied states and the employee page opens empty with a way to add a paper', async ({ browser }) => {
  const nobody = await person(browser, { permissions: ['hrm.employee_documents.read'], displayName: 'Nobody Documents' });
  await nobody.page.goto('/people/documents');
  await expect(nobody.page.getByRole('heading', { name: 'You cannot open this page' })).toBeVisible();
  await expect(nobody.page.getByText('Permission needed: Verify or reject a handed-in paper')).toBeVisible();
  await nobody.page.goto('/me/documents');
  await expect(nobody.page.getByRole('heading', { name: 'You cannot open this page' })).toBeVisible();
  noProblems(nobody.page);
  await nobody.context.close();

  const employee = await person(browser, { permissions: ['hrm.employee_documents.read', 'hrm.employee_documents.create'], displayName: 'Employee Documents' });
  await employee.page.goto('/me/documents');
  await expect(employee.page.getByText('You have no papers yet')).toBeVisible();
  await expect(employee.page.getByRole('button', { name: 'Add a paper' })).toBeVisible();
  await accessible(employee.page, 'documents mine empty');
  noProblems(employee.page);
  await employee.context.close();
});
