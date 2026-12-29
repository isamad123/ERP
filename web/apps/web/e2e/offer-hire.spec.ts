// From an accepted offer to an employee with a salary (G15, R-3466, R-3528 to R-3530; FR-HRM-REC-11, -15, FR-HRM-PAY-04, FR-XM-32, GHR-06): real API host, real access engine, real PostgreSQL. Three people, each
// with one ready-made role and nothing else: one person with the rights of two hid that nobody could do this.
import { expect, test, type Browser, type Locator } from '@playwright/test';
import { accessible, field, noProblems, person, server } from './support';

const who = (browser: Browser, baselineRole: string, displayName: string) => person(browser, { permissions: [], baselineRole, displayName });
/** Chooses from a list that may still be loading when it is first opened. */
async function pick(scope: Locator, name: RegExp, option: RegExp | string) {
  const wanted = scope.page().getByRole('option', { name: option }).first();
  await expect(async () => {
    if (!(await wanted.isVisible())) { await scope.page().keyboard.press('Escape'); await scope.getByRole('button', { name }).first().click(); }
    await expect(wanted).toBeVisible({ timeout: 1500 });
  }).toPass({ timeout: 15_000 });
  await wanted.click();
}

test('FR-HRM-REC-11 the HR administrator hires from the offer and the payroll manager approves the pay', async ({ browser }) => {
  test.setTimeout(180_000);
  const seed = await server.offerSeed();
  const hr = await who(browser, 'hr_admin', 'Hina Hr');
  const payroll = await who(browser, 'payroll_manager', 'Mina Manager');

  let page = hr.page;
  await page.goto(`/recruitment?offer=${seed.offer}`);
  await page.getByRole('dialog').getByRole('link', { name: 'Hire this candidate' }).click();
  await expect(page).toHaveURL(new RegExp(`/people/employees/new\\?offer=${seed.offer}`));
  const main = page.getByRole('main');
  await expect(field(page, 'First name')).toHaveValue(seed.name);
  await accessible(page, 'hire from an offer');
  await pick(main, /Gender/, 'Female');
  const born = main.getByRole('group', { name: /Date of birth/ });
  for (const [type, text] of [['day', '12'], ['month', '03'], ['year', '1994']] as const) {
    await born.locator(`[data-type="${type}"]`).focus();
    await page.keyboard.type(text);
  }
  const next = () => page.getByRole('button', { name: 'Next' }).click();
  await next();
  await next();
  await expect(field(page, 'Mobile number')).toHaveValue('+923001234567');
  await page.getByText('Education: BSc Accounting').click();
  await next();
  await expect(main.getByText(seed.title)).toBeVisible();
  await pick(main, /Employee type/, 'Permanent');
  await pick(main, /Branch/, /.+/);
  await next();
  await accessible(page, 'salary structure by name');
  await pick(main, /Salary structure/, new RegExp(seed.structure));
  await next();
  await next();
  await expect(main.getByText(seed.structure)).toBeVisible();
  await page.getByRole('button', { name: 'Hire', exact: true }).click();
  await expect(page.getByText("The pay of the offer waits for a payroll manager's approval.")).toBeVisible();
  await expect(page).toHaveURL(/\/people\/employees\/[0-9a-f-]{36}/);
  await expect(page.getByRole('tab', { name: 'Salary' })).toHaveCount(0); // HR sees no salary with it
  noProblems(page);

  page = payroll.page;
  await page.goto('/approvals/changes');
  const waiting = page.getByRole('listitem').filter({ hasText: seed.name }).first();
  await expect(waiting).toContainText('150000');
  await waiting.getByRole('button', { name: /^Approve/ }).click();
  const dialog = page.getByRole('dialog');
  await dialog.getByRole('textbox').fill('As offered');
  await dialog.getByRole('button', { name: /^Approve/ }).click();
  await expect(dialog).toBeHidden();
  noProblems(page);

  await hr.page.goto(`/recruitment?offer=${seed.offer}`);
  await expect(hr.page.getByRole('dialog').getByText('The pay was assigned.')).toBeVisible();
  await hr.context.close();
  await payroll.context.close();
});
