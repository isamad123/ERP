// The payroll run screens of S1.38c end to end (FR-HRM-PAY-10, PAY-11, PAY-13, GHR-06, NFR-11, NFR-12): real API host, real access engine, real PostgreSQL. A payroll officer opens the run list and
// a calculated run (seeded as rows: a pay group, an open period and a regular run with no employees, so the stages, not the arithmetic, are on show; the arithmetic is proved by the S1.35 and S1.38
// integration tests), in English and Urdu (light and dark) at 360, 768 and 1280 pixels: no sideways scroll, right to left in Urdu, no serious axe finding. Then the stage moves are driven in the
// browser: validate, then send for approval; the run waits and the page shows no decision button of its own (FR-XM-32). Locking without go-live is refused in words.
import { expect, test } from '@playwright/test';
import { accessible, display, fitsWidth, noProblems, openPage, PASSWORD, person, server, shot } from './support';

test.describe.configure({ mode: 'serial' });

const PERMISSIONS = [
  'hrm.pay_runs.read', 'hrm.pay.run', 'hrm.pay.results.read', 'hrm.pay.trace.read', 'hrm.pay.flags.accept', 'hrm.pay.run.reopen', 'hrm.pay.run.close',
  'hrm.pay_groups.read', 'hrm.pay_periods.read', 'hrm.employments.read', 'hrm.persons.read', 'org.companies.read', 'itg.exports.run', 'wf.workflow_tasks.read',
];

test('FR-HRM-PAY-10 the run list and the run page open in English and Urdu at three widths with nothing to scroll sideways', async ({ browser }) => {
  const seed = await server.payrollSeed();
  const user = await person(browser, { permissions: PERMISSIONS, displayName: 'Hira Payroll' });
  await user.context.close();
  const screens = [
    { path: '/payroll/runs', name: 'list', ready: 'main h1' },
    { path: `/payroll/runs/${seed.run}`, name: 'run', ready: 'main [role="tablist"]' },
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
            await accessible(page, `pay runs ${screen.name} ${language} ${scheme}`);
            await shot(page, `pay-runs-${screen.name}-${language}-${scheme}-${width}`);
          }
        }
      }

      noProblems(page);
      await context.close();
    }
  }
});

test('FR-HRM-PAY-11 FR-XM-32 validate and send for approval in the browser: the run waits and the page has no decision button', async ({ browser }) => {
  const seed = await server.payrollSeed();
  const user = await person(browser, { permissions: PERMISSIONS, displayName: 'Hira Payroll Two' });
  const page = user.page;
  await page.goto(`/payroll/runs/${seed.run}`);
  await expect(page.getByRole('navigation', { name: 'Stages of the run' })).toContainText('Calculated (now)');
  await page.getByRole('button', { name: 'Validate' }).click();
  await expect(page.getByRole('navigation', { name: 'Stages of the run' })).toContainText('Validated (now)');
  await shot(page, 'pay-runs-validated-en-light-1280');
  await page.getByRole('button', { name: 'Send for approval' }).first().click();
  await page.getByRole('dialog').getByRole('button', { name: 'Send for approval' }).click();
  await expect(page.getByRole('navigation', { name: 'Stages of the run' })).toContainText('In review (now)');
  await expect(page.getByText(/The decision is made on the approvals screen, never here/)).toBeVisible();
  await expect(page.getByRole('button', { name: /Approve|Lock the run/ })).toHaveCount(0);
  await accessible(page, 'pay runs in review');
  await shot(page, 'pay-runs-in-review-en-light-1280');
  noProblems(page);
  await user.context.close();
});

test('FR-HRM-PAY-10 a read-only person sees the run but is offered no action', async ({ browser }) => {
  const seed = await server.payrollSeed();
  const nobody = await person(browser, { permissions: ['hrm.pay_runs.read'], displayName: 'Nobody Payroll' });
  await nobody.page.goto(`/payroll/runs/${seed.run}`);
  await expect(nobody.page.getByRole('heading', { name: /Run / })).toBeVisible();
  await expect(nobody.page.getByRole('button', { name: /Validate|Lock the run|Reopen|Close the run/ })).toHaveCount(0);
  noProblems(nobody.page);
  await nobody.context.close();
});

test('FR-HRM-PAY-37 FR-XM-32 all companies on one screen, and a rate asked for in English and Urdu that waits for another person', async ({ browser }) => {
  await server.payrollSeed(true);
  const user = await person(browser, { permissions: [...PERMISSIONS, 'hrm.pay_period_rates.read', 'hrm.pay_period_rates.manage'], displayName: 'Hira Payroll Rates' });
  await user.context.close();
  for (const language of ['en', 'ur'] as const) {
    const context = await browser.newContext({ viewport: { width: 1280, height: 900 } });
    await display(context, { language });
    const page = await openPage(context);
    await page.goto('/sign-in');
    await page.locator('input[name="username"]').fill(user.username);
    await page.locator('input[name="password"]').fill(PASSWORD);
    await page.locator('button[type="submit"]').click();
    await expect(page.locator('.erp-shell main h1')).toBeVisible();
    for (const width of [360, 768, 1280] as const) {
      await page.setViewportSize({ width, height: 900 });
      await page.goto('/payroll/companies');
      await expect(page.locator('main table').first()).toBeVisible();
      await expect(page.locator('main [aria-busy="true"]')).toHaveCount(0);
      expect(await page.evaluate(() => document.documentElement.dir)).toBe(language === 'ur' ? 'rtl' : 'ltr');
      await fitsWidth(page);
      if (width !== 768) await shot(page, `pay-companies-${language}-light-${width}`);
    }
    await accessible(page, `pay companies ${language}`);
    // The row with the missing rate opens the window of its period.
    const row = page.locator('main tbody tr').filter({ hasText: 'USD' }).last();
    await row.getByRole('button').click();
    const dialog = page.getByRole('dialog');
    await expect(dialog.getByRole('heading', { name: 'USD' })).toBeVisible();
    await accessible(page, `pay period rates ${language}`);
    await shot(page, `pay-period-rates-${language}-light-1280`);
    if (language === 'en') {
      await dialog.getByRole('button', { name: 'Ask for a rate' }).click();
      const ask = page.getByRole('dialog', { name: 'Ask for a rate' });
      await expect(ask.getByRole('button', { name: 'Send for approval' })).toBeDisabled();
      await ask.getByRole('button', { name: /Where the rate comes from/ }).click();
      await page.getByRole('option', { name: /rate list/ }).click();
      await ask.getByRole('button', { name: /rate/i }).last().click();
      await page.getByRole('option', { name: /278\.45/ }).click();
      await accessible(page, 'ask for a rate');
      await shot(page, 'pay-rate-ask-en-light-1280');
      await ask.getByRole('button', { name: 'Send for approval' }).click();
      await expect(page.getByText('A rate for USD waits for approval.')).toBeVisible();
      await expect(page.getByRole('button', { name: /^(Approve|Ask for)/ })).toHaveCount(0);
    } else {
      await expect(dialog.getByRole('button')).toHaveCount(2); // the cross and "close" only: the rate waits for another person
    }
    noProblems(page);
    await context.close();
  }
});
