// From an accepted offer to an employee with a salary (G15, R-3466, R-3528 to R-3530; FR-HRM-REC-11, -15, FR-HRM-PAY-04, FR-XM-32, GHR-06): real API host, real access engine, real PostgreSQL. Three people, each
// with one ready-made role and nothing else: one person with the rights of two hid that nobody could do this.
import { expect, test, type Browser, type Locator } from '@playwright/test';
import { accessible, field, noProblems, person, server } from './support';

const who = (browser: Browser, baselineRole: string, displayName: string) => person(browser, { permissions: [], baselineRole, displayName });
/** Chooses from a list that may still be loading when it is first opened. */
async function pick(scope: Locator, name: RegExp, option: RegExp | string) {
  const wanted = scope.page().getByRole('option', { name: option }).first();
  await expect(async () => {
    if (!(await wanted.isVisible())) { if (await scope.page().getByRole('listbox').isVisible()) await scope.page().keyboard.press('Escape'); await scope.getByRole('button', { name }).first().click(); }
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

test('FR-XM-28 FR-HRM-PAY-04 an own employee is moved, and the pay of the promotion goes with the promotion', async ({ browser }) => {
  test.setTimeout(240_000);
  const seed = await server.offerSeed();
  const hr = await who(browser, 'hr_admin', 'Hina Hr');
  const second = await who(browser, 'hr_admin', 'Second Hr');
  const payroll = await who(browser, 'payroll_manager', 'Mina Manager');
  const offer = () => hr.page.goto(`/recruitment?offer=${seed.offer}`).then(() => hr.page.getByRole('dialog'));

  /** HR records the promotion on the form of the offer. */
  const record = async () => {
    const { page } = hr;
    const main = page.getByRole('main');
    await expect(main.getByText(/works here already \(number OWN-/)).toBeVisible();
    await pick(main, /Kind of change/, 'Promotion');
    await pick(main, /Reason of the change/, 'Vacancy');
    await pick(main, /Branch/, /.+/);
    await expect(main.getByText(/end with the old job/)).toBeVisible();
    await accessible(page, 'move of an own employee');
    await page.getByRole('button', { name: 'Next' }).click();
    await pick(main, /Salary structure/, new RegExp(seed.structure));
    await page.getByRole('button', { name: 'Next' }).click();
    await page.getByRole('button', { name: 'Record the change' }).click();
    await expect(page).toHaveURL(/\/people\/employees\/[0-9a-f-]{36}/);
  };
  /** The second HR administrator decides the promotion in the approvals. */
  const decide = async (button: RegExp) => {
    const { page } = second;
    await page.goto('/approvals');
    await page.getByRole('button', { name: new RegExp(`^Open Employment change.*${seed.staffNo}`) }).click();
    await page.getByRole('group', { name: 'Your decision' }).getByRole('button', { name: button }).click();
    const dialog = page.getByRole('dialog');
    await dialog.getByRole('textbox').fill('TEST decision');
    await dialog.getByRole('button', { name: button }).click();
    await expect(dialog).toBeHidden();
  };

  // The application does not say that Omar works here; HR does.
  await (await offer()).getByRole('link', { name: 'Hire this candidate' }).click();
  await hr.page.getByRole('button', { name: 'They work here already' }).click();
  const box = hr.page.getByRole('combobox', { name: /Which employee is it/ });
  await box.fill(seed.staff);
  await hr.page.getByRole('option', { name: new RegExp(seed.staff) }).click();
  await hr.page.getByRole('button', { name: 'Move this employee' }).click();
  await record();
  await expect((await offer()).getByText(/waits for its own approval.*counts only together with it/)).toBeVisible();

  // Payroll sees what the pay goes with and cannot give it yet; refused, the promotion takes the pay with it.
  await payroll.page.goto('/approvals/changes');
  const waiting = payroll.page.getByRole('listitem').filter({ hasText: seed.staff });
  await expect(waiting.first()).toContainText('Still waits for its own approval');
  await decide(/^Reject/);
  await payroll.page.reload();
  await expect(payroll.page.getByRole('heading', { level: 1 })).toBeVisible();
  await expect(waiting).toHaveCount(0);
  const refused = await offer();
  await expect(refused.getByText(/was not approved, or was taken back.*There is no pay for it/)).toBeVisible();

  // Once more, and this time both agree.
  await refused.getByRole('link', { name: 'Record the change again' }).click();
  await record();
  await decide(/^Approve/);
  await payroll.page.reload();
  await waiting.first().getByRole('button', { name: /^Approve/ }).click();
  const dialog = payroll.page.getByRole('dialog');
  await dialog.getByRole('textbox').fill('As offered');
  await dialog.getByRole('button', { name: /^Approve/ }).click();
  await expect(dialog).toBeHidden();
  await expect((await offer()).getByText(/^Moved on .*The pay was assigned/)).toBeVisible();
  for (const x of [hr, second, payroll]) { noProblems(x.page); await x.context.close(); }
});

test('FR-HRM-REC-02 FR-HRM-REC-10 HR writes the text, the recruiter makes the advert and the offer from it without a code', async ({ browser }) => {
  test.setTimeout(180_000);
  const seed = await server.offerSeed();
  const name = `Shop staff ${seed.second}`;
  const hr = await who(browser, 'hr_admin', 'Hina Hr');
  let page = hr.page;
  await page.goto('/recruitment');
  await page.getByRole('tab', { name: 'Set-up' }).click();
  await page.getByRole('tab', { name: 'Texts' }).click();
  await page.getByRole('button', { name: 'New text' }).click();
  let dialog = page.getByRole('dialog');
  await dialog.getByRole('textbox', { name: /Short name/ }).fill(`shop_${seed.component.toLowerCase()}`);
  await dialog.getByRole('textbox', { name: /Name in English/ }).fill(name);
  await dialog.getByRole('textbox', { name: /Text in English/ }).fill('# The work\n\n- Serve people\n- Keep the till <script>x</script>');
  await dialog.getByRole('button', { name: 'See how it looks: Text in English' }).click();
  await expect(dialog.getByRole('heading', { name: 'The work' })).toBeVisible();
  await accessible(page, 'text template');
  await dialog.getByRole('button', { name: 'Save' }).click();
  await expect(dialog).toBeHidden();
  await expect(page.getByText(name)).toBeVisible();
  noProblems(page);
  await hr.context.close();

  const recruiter = await who(browser, 'recruiter', 'Rafi Recruiter');
  page = recruiter.page;
  await page.goto('/recruitment');
  await expect(page.getByRole('tab', { name: 'Hiring requests' })).toBeVisible();
  await page.getByRole('row').filter({ hasText: seed.job }).getByRole('button', { name: 'Open' }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Write a posting' }).click();
  dialog = page.getByRole('dialog', { name: 'Write a posting' });
  await pick(dialog, /Start from/, name);
  await dialog.getByRole('button', { name: 'Make the draft' }).click();
  dialog = page.getByRole('dialog', { name: 'Job posting' });
  await expect(dialog.getByRole('textbox', { name: /Description/ })).toHaveValue('# The work\n\n- Serve people\n- Keep the till <script>x</script>'); // what looks like code is text
  await dialog.getByRole('button', { name: 'Add a question' }).click();
  await pick(dialog, /Kind of answer/, 'Choice');
  await dialog.getByRole('textbox', { name: 'Question in English' }).fill('When can you start?');
  await dialog.getByRole('textbox', { name: 'Choice 1 in English' }).fill('At once');
  await dialog.getByRole('textbox', { name: 'Choice 2 in English' }).fill('Next year');
  await pick(dialog, /when the choice is/, 'Next year');
  await accessible(page, 'posting with questions');
  await dialog.getByRole('button', { name: 'Save questions' }).click();
  await dialog.getByRole('button', { name: 'Publish' }).click();
  await expect(dialog.getByText('Published · 0 applications')).toBeVisible();
  await dialog.getByRole('button', { name: 'Close panel' }).click(); // the button that was pressed is gone, so for a moment no key reaches the panel
  await expect(dialog).toBeHidden();

  await page.getByRole('tab', { name: 'Offers' }).click();
  await page.getByRole('button', { name: 'New offer' }).click();
  dialog = page.getByRole('dialog', { name: 'New offer' });
  await pick(dialog, /Application/, new RegExp(seed.second));
  await dialog.getByRole('textbox', { name: /Job title/ }).fill('Till keeper');
  for (const [group, day] of [[/Start date/, '20'], [/Open until/, '10']] as const) {
    const box = dialog.getByRole('group', { name: group });
    for (const [type, text] of [['day', day], ['month', '12'], ['year', '2033']] as const) {
      await box.locator(`[data-type="${type}"]`).focus();
      await page.keyboard.type(text);
    }
  }
  await dialog.getByRole('button', { name: /Pay item/ }).click();
  await expect(page.getByRole('option').first()).toBeVisible();
  await page.getByRole('option').first().click();
  await dialog.getByRole('textbox', { name: /^Amount/ }).fill('85,000.50');
  await accessible(page, 'offer by names');
  await dialog.getByRole('button', { name: 'Save' }).click();
  await expect(page.getByRole('dialog', { name: 'Job offer' }).getByText(/85000\.5/)).toBeVisible();
  noProblems(page);
  await recruiter.context.close();
});
