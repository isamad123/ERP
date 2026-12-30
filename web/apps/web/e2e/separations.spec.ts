// The separation screens of S1.25b end to end (FR-HRM-ONB-03, -12, -13, -14, NFR-11, NFR-12): real API host, real access engine, real PostgreSQL. An employee opens Resign and HR opens the separations list, the
// alumni list and the probation reviews, in English and Urdu (light and dark) at 360, 768 and 1280 pixels: no sideways scroll, right to left in Urdu, a name and a way in for every state, no serious axe
// finding. The record-an-exit dialog is opened and checked, a person without an employment is refused in words, and an employee with only the baseline role cannot open the alumni or probation screens. The data of leavers and probations is
// proved by the integration tests of S1.25b (the control server has no helper that makes an employment, so the lists show their empty states here).
import { expect, test } from '@playwright/test';
import { accessible, display, fitsWidth, menuEntries, noProblems, openPage, PASSWORD, person, server, shot } from './support';

test.describe.configure({ mode: 'serial' });

const HR = [
  'hrm.separations.read', 'hrm.separations.record', 'hrm.separations.exit_data', 'hrm.separations.reverse', 'hrm.separations.submit', 'hrm.probation_records.read', 'hrm.probation_records.propose',
  'hrm.employments.read', 'hrm.persons.read', 'org.companies.read',
];

test('FR-HRM-ONB-14 the separation screens open in English and Urdu at three widths with nothing to scan or scroll sideways', async ({ browser }) => {
  const user = await person(browser, { permissions: HR, displayName: 'Hira Separations' });
  await user.context.close();
  const screens = [
    { path: '/me/resignation', name: 'resign' },
    { path: '/people/separations', name: 'separations' },
    { path: '/people/alumni', name: 'alumni' },
    { path: '/people/probations', name: 'probations' },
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
          await expect(page.locator('main h1').first()).toBeVisible();
          await expect(page.locator('main [aria-busy="true"]')).toHaveCount(0);
          expect(await page.evaluate(() => document.documentElement.dir)).toBe(language === 'ur' ? 'rtl' : 'ltr');
          await fitsWidth(page).catch((e: Error) => { throw new Error(`${screen.name} ${language} ${scheme} ${width}: ${e.message}`); });
          if (width === 1280) {
            await accessible(page, `separations ${screen.name} ${language} ${scheme}`);
            await shot(page, `separations-${screen.name}-${language}-${scheme}-${width}`);
          }
        }
      }
      noProblems(page);
      await context.close();
    }
  }
});

test('FR-HRM-ONB-03 HR sees the empty states and the record dialog sends nothing until an employee is found', async ({ browser }) => {
  const user = await person(browser, { permissions: HR, displayName: 'Hira Separations Two' });
  const page = user.page;
  await page.goto('/people/separations');
  await expect(page.getByText('No separations')).toBeVisible();
  await page.getByRole('button', { name: 'Record an exit' }).click();
  await expect(page.getByRole('dialog', { name: 'Record an exit' })).toBeVisible();
  await expect(page.getByRole('button', { name: 'Record the exit' })).toBeDisabled();
  await accessible(page, 'separations record dialog');
  await page.keyboard.press('Escape');

  await page.goto('/people/alumni');
  await expect(page.getByText('No alumni yet')).toBeVisible();
  await page.goto('/people/probations');
  await expect(page.getByText('No probations here')).toBeVisible();
  await accessible(page, 'probations empty');
  noProblems(page);
  await user.context.close();
});

test('FR-HRM-ONB-14 an employee without an employment is refused in words when resigning, and an employee with only the baseline role cannot open the alumni or probation screens', async ({ browser }) => {
  const employee = await person(browser, { permissions: ['hrm.separations.submit'], displayName: 'Employee Separations' });
  await employee.page.goto('/me/resignation');
  await expect(employee.page.getByRole('heading', { name: 'Resign from your job' })).toBeVisible();
  await employee.page.getByRole('button', { name: 'Submit my resignation' }).click();
  await expect(employee.page.getByText('There is no current employment to submit a resignation for.')).toBeVisible();
  await accessible(employee.page, 'resign refusal');
  noProblems(employee.page);
  await employee.context.close();

  const nobody = await person(browser, { displayName: 'Nobody Separations' });
  for (const path of ['/people/alumni', '/people/probations']) {
    await nobody.page.goto(path);
    await expect(nobody.page.getByRole('heading', { name: 'You cannot open this page' })).toBeVisible();
  }
  noProblems(nobody.page);
  await nobody.context.close();
});

test('G30 FR-HRM-ONB-05 FR-HRM-ONB-12 with the shipped roles: the leaver sends the exit form and closes the task; the manager and HR sign the form of the probation review', async ({ browser }) => {
  const shipped = (baselineRole: string, displayName: string) => person(browser, { permissions: [], baselineRole, displayName });
  const manager = await shipped('line_manager', 'Mahnoor Manager');
  const employee = await shipped('employee', 'Bilal Employee');
  const hr = await shipped('hr_admin', 'Hina Signs');
  const seed = await server.reviewFormSeed(manager.username, employee.username);

  // The exit form, on the web, by the person who leaves.
  await employee.page.goto('/me/tasks');
  const task = employee.page.getByRole('listitem', { name: 'Exit form' });
  await expect(task.getByText('Fill in a form (not done yet)')).toBeVisible();
  await expect(task.getByRole('button', { name: 'Mark done' })).toHaveCount(0);
  await accessible(employee.page, 'leaver tasks');
  await task.getByRole('button', { name: 'Open the form' }).click();
  await expect(employee.page.getByRole('heading', { name: seed.exitForm })).toBeVisible();
  await employee.page.getByRole('button', { name: 'Send to HR' }).click(); // nothing answered: refused, and it can be sent afterwards
  await expect(employee.page.getByText('Some answers need attention. They are marked below.')).toBeVisible();
  await employee.page.getByRole('textbox', { name: /Why are you leaving/ }).fill('TEST the way to work is too long');
  await employee.page.getByRole('button', { name: 'Send to HR' }).click();
  await expect(employee.page.getByText('Go back to your tasks and mark this one done.')).toBeVisible();
  await expect(employee.page.getByText('TEST the way to work')).toHaveCount(0);
  await accessible(employee.page, 'exit form sent');
  await shot(employee.page, 'exit-form-sent-en-light-1280');
  await employee.page.getByRole('button', { name: 'Back to my tasks' }).click();
  await task.getByRole('button', { name: 'Mark done' }).click();
  await expect(employee.page.getByText('No tasks for you')).toBeVisible();

  // The manager fills in the review form; the outcome can be proposed when it is complete.
  const row = (page: typeof manager.page) => page.getByRole('row', { name: new RegExp(seed.number) });
  await manager.page.goto('/people/probations');
  await expect(row(manager.page).getByText(/not begun yet/)).toBeVisible();
  await expect(row(manager.page).getByRole('button', { name: /Propose outcome/ })).toHaveCount(0);
  await row(manager.page).getByRole('button', { name: /Open the review form/ }).click();
  await expect(manager.page.getByRole('heading', { name: seed.form })).toBeVisible();
  await expect(manager.page.getByText('For HR')).toHaveCount(0);
  await manager.page.getByRole('button', { name: 'Save and go to the outcome' }).click();
  await expect(manager.page.getByText('Some answers need attention. They are marked below.')).toBeVisible();
  await manager.page.getByRole('button', { name: /Quality of work/ }).click();
  await manager.page.getByRole('option', { name: '4' }).click();
  await accessible(manager.page, 'review form of the manager');
  await shot(manager.page, 'review-form-manager-en-light-1280');
  await manager.page.getByRole('button', { name: 'Save and go to the outcome' }).click();

  // HR finds the manager's draft: HR's own questions and, if need be, a form of its own; the manager's answers are the manager's (R-3703).
  await hr.page.goto('/people/probations');
  await expect(row(hr.page).getByRole('button', { name: /Propose outcome/ })).toHaveCount(0);
  await row(hr.page).getByRole('button', { name: /Open the review form/ }).click();
  await expect(hr.page.getByText(/Somebody else writes this form/)).toBeVisible();
  await expect(hr.page.getByRole('button', { name: /Quality of work/ })).toBeDisabled();
  await hr.page.getByRole('button', { name: 'Begin a form of my own' }).click();
  await expect(hr.page.getByText(/is removed with everything written in it/)).toBeVisible();
  await accessible(hr.page, 'a form of my own');
  await shot(hr.page, 'review-form-of-somebody-else-en-light-1280');
  await hr.page.getByRole('button', { name: 'Leave it as it is' }).click();

  await row(manager.page).getByRole('button', { name: /Propose outcome/ }).click();
  await manager.page.getByRole('button', { name: 'Send the proposal' }).click();
  await expect(row(manager.page).getByText(/signed by the manager with the proposal/)).toBeVisible();
  await accessible(manager.page, 'probation reviews with a form');
  await shot(manager.page, 'probation-reviews-form-en-light-1280');

  // The words of the exit form are HR's alone: the manager finds the review among the forms, and no exit form.
  await manager.page.goto('/people/forms');
  await expect(manager.page.getByRole('region', { name: 'My reviews' }).getByText('Waiting for sign-off')).toBeVisible();
  await expect(manager.page.getByText('Exit form')).toHaveCount(0);

  // HR reads the form, answers HR's question and approves in the inbox.
  await hr.page.goto('/people/probations');
  await row(hr.page).getByRole('link', { name: 'Read the form' }).click();
  await expect(hr.page.getByText(/The manager's part is signed/)).toBeVisible();
  await hr.page.getByRole('button', { name: /Papers complete/ }).click();
  await hr.page.getByRole('option', { name: 'Yes' }).click();
  await accessible(hr.page, 'review form of HR');
  await shot(hr.page, 'review-form-hr-en-light-1280');
  await hr.page.getByRole('button', { name: "Save HR's answers" }).click();
  await expect(hr.page.getByText('Your answers were saved.')).toBeVisible();
  await hr.page.goto('/approvals');
  await hr.page.getByText(new RegExp(`Probation review of ${seed.number}`)).first().click();
  await expect(hr.page.getByRole('region', { name: 'Review form' }).getByRole('link', { name: 'Read the form' })).toBeVisible();
  await shot(hr.page, 'review-form-approval-en-light-1280');
  await hr.page.getByRole('button', { name: 'Approve', exact: true }).first().click();
  await hr.page.getByRole('dialog').getByRole('button', { name: 'Approve', exact: true }).click();
  await expect(hr.page.getByText(new RegExp(`Probation review of ${seed.number}`))).toHaveCount(0);

  await hr.page.goto('/people/forms');
  await expect(hr.page.getByRole('row', { name: new RegExp(`Probation review.*${seed.number}.*Signed off`) })).toBeVisible();
  await expect(hr.page.getByRole('row', { name: new RegExp(`Exit form.*${seed.number}.*Sent to HR`) })).toBeVisible();
  for (const who of [employee, manager, hr]) { noProblems(who.page); await who.context.close(); }
});

test('G24 R-3861 FR-HRM-ONB-17 a person who left finds the own settlement, payslips and certificates and nothing else, in English and Urdu at three widths', async ({ browser }) => {
  const leaver = await person(browser, { permissions: [], baselineRole: 'employee', displayName: 'Lena Left' });
  await server.attendanceSeed(leaver.username); // the employment
  await server.leaverLimit(leaver.username, 30);

  for (const language of ['en', 'ur'] as const) {
    const context = await browser.newContext({ viewport: { width: 1280, height: 900 } });
    await display(context, { language });
    const page = await openPage(context);
    const refused: string[] = [];
    page.on('response', (r) => { if (r.url().includes('/api/') && r.status() >= 400 && r.status() !== 401) refused.push(`${r.status()} ${new URL(r.url()).pathname}`); });
    await page.goto('/sign-in');
    await page.locator('input[name="username"]').fill(leaver.username);
    await page.locator('input[name="password"]').fill(PASSWORD);
    await page.locator('button[type="submit"]').click();
    await expect(page.locator('.erp-shell main h1').first()).toBeVisible();
    if (language === 'en') {
      await expect(page.getByRole('heading', { name: 'Your documents after leaving', level: 1 })).toBeVisible();
      await expect(page.getByText(/You can sign in here up to and including/)).toBeVisible();
      expect(await menuEntries(page)).toEqual(['My payslips', 'Settlement and tax certificates']);
    }
    for (const width of [360, 768, 1280] as const) {
      await page.setViewportSize({ width, height: 900 });
      for (const path of ['/', '/me/payslips']) {
        await page.goto(path);
        await expect(page.locator('.erp-shell main h1').first()).toBeVisible();
        await expect(page.locator('main [aria-busy="true"]')).toHaveCount(0);
        expect(await page.evaluate(() => document.documentElement.dir)).toBe(language === 'ur' ? 'rtl' : 'ltr');
        await fitsWidth(page);
        if (width !== 768) await shot(page, `leaver-${path === '/' ? 'home' : 'payslips'}-${language}-${width}`);
        if (width === 1280) await accessible(page, `leaver ${path} ${language}`);
      }
    }

    // The frame and the two pages ask for nothing a leaver may not have; every other page is not there, and neither is the search or a notice.
    expect(refused).toEqual([]);
    for (const path of ['/me/profile', '/people/employees', '/approvals']) {
      await page.goto(path);
      await expect(page.locator('.erp-shell main h1').first()).toBeVisible();
      await expect(page.getByRole('heading', { name: language === 'ur' ? 'صفحہ نہیں ملا' : 'Page not found' })).toBeVisible();
    }
    noProblems(page);
    await context.close();
  }
  await leaver.context.close();
});
