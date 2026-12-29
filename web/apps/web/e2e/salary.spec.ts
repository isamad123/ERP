// The salary pages end to end (slice S1.86; FR-HRM-PAY-02 to PAY-07, GHR-06, FR-XM-32, NFR-11, NFR-12): real API host, real access engine, real PostgreSQL and one pass of the real payroll job. Two people
// with the shipped role "payroll manager" and nobody else: the first makes components and a structure, gives an employee a salary and enters a one-time input; the second approves what has to be approved;
// the calculated run then holds exactly that. Amounts are made up. Afterwards the pages are looked at in English and Urdu at three widths.
import { expect, test, type Page } from '@playwright/test';
import { accessible, display, field, fitsWidth, noProblems, openPage, PASSWORD, person, server, shot } from './support';

test.describe.configure({ mode: 'serial' });

const mark = Math.random().toString(36).slice(2, 7).toUpperCase();
const [BASIC, HOUSE, BONUS, STAFF] = ['BAS', 'HRA', 'BON', 'STF'].map((x) => x + mark) as [string, string, string, string];
let seed: Awaited<ReturnType<typeof server.salarySeed>>;
let maker = '';

const manager = (browser: Parameters<typeof person>[0], displayName: string) => person(browser, { permissions: ['org.companies.read'], baselineRole: 'payroll_manager', displayName });

async function pick(page: Page, scope: ReturnType<Page['getByRole']>, name: RegExp, option: RegExp | string) {
  await scope.getByRole('button', { name }).click();
  await page.getByRole('option', { name: option }).click();
}

async function typeDate(scope: ReturnType<Page['getByRole']>, name: RegExp, iso: string) {
  const [year, month, day] = iso.split('-') as [string, string, string];
  const group = scope.getByRole('group', { name });
  for (const [type, text] of [['day', day], ['month', month], ['year', year]] as const) {
    await group.locator(`[data-type="${type}"]`).focus();
    await group.page().keyboard.type(text);
  }
}

async function component(page: Page, code: string, order: string, version: (dialog: ReturnType<Page['getByRole']>) => Promise<void>, oneTime = false) {
  await page.goto('/payroll/components/new');
  await field(page, 'Code').fill(code);
  await page.getByRole('textbox', { name: /English/ }).fill(`Test ${code}`);
  await page.getByRole('button', { name: /Kind$/ }).click();
  await page.getByRole('option', { name: 'Earning' }).click();
  await field(page, 'Payslip order').fill(order);
  if (oneTime) await page.getByRole('switch', { name: /One time/i }).click({ force: true });
  await page.getByRole('button', { name: 'Create', exact: true }).click();
  await expect(page.getByRole('heading', { name: 'How it is calculated' })).toBeVisible();
  await expect(page.getByText('Payroll cannot use this component yet')).toBeVisible();
  await page.getByRole('button', { name: 'New version' }).click();
  const dialog = page.getByRole('dialog');
  await typeDate(dialog, /Applies from/, '2020-01-01');
  await version(dialog);
  await dialog.getByRole('button', { name: 'Save the version' }).click();
  await expect(dialog).toBeHidden();
  await expect(page.getByRole('table', { name: 'How it is calculated' })).toContainText('In force');
}

async function approve(page: Page, subject: string, shows: string[]) {
  await page.goto('/approvals/changes');
  const card = page.getByRole('listitem').filter({ hasText: subject }).first();
  for (const text of shows) await expect(card).toContainText(text);
  await accessible(page, `approval of ${subject}`);
  await shot(page, `salary-approval-${shows.length > 0 && shows[0]!.includes(':') ? 'pay' : 'structure'}-en-light-1280`);
  await card.getByRole('button', { name: /^Approve/ }).click();
  const dialog = page.getByRole('dialog');
  await dialog.getByRole('textbox').fill('Checked');
  await dialog.getByRole('button', { name: /^Approve/ }).click();
  await expect(dialog).toBeHidden();
}

test('FR-HRM-PAY-02 to PAY-07 FR-XM-32 from a component to a calculated run: set up, given, approved by another person, a one-time input, and the exact total', async ({ browser }) => {
  test.setTimeout(300_000);
  seed = await server.salarySeed();
  const first = await manager(browser, 'Mina Maker');
  const second = await manager(browser, 'Chand Checker');
  maker = first.username;
  const page = first.page;

  // 1. Components: a fixed amount, a formula the server checks, and one entered for each period.
  await component(page, BASIC, '10', async () => undefined);
  await component(page, HOUSE, '20', async (dialog) => {
    await pick(page, dialog, /Calculation/, 'Formula');
    const formula = dialog.getByRole('textbox', { name: /^Formula/ });
    await formula.fill(`${BASIC}X * 0.45`);
    await dialog.getByRole('button', { name: 'Check the formula' }).click();
    await expect(dialog.getByText(/names a component that does not exist/)).toBeVisible();
    await formula.fill(`${BASIC} * 0.45`);
    await dialog.getByRole('button', { name: 'Check the formula' }).click();
    await expect(dialog.getByText('The formula can be used.')).toBeVisible();
  });
  await component(page, BONUS, '30', async (dialog) => { await pick(page, dialog, /Calculation/, 'Entered for each period'); }, true);

  // 2. The structure: its components wait for the second person.
  await page.goto('/payroll/structures/new');
  await field(page, 'Code').fill(STAFF);
  await page.getByRole('textbox', { name: /English/ }).fill('Test staff');
  await page.getByRole('button', { name: 'Create', exact: true }).click();
  await page.getByRole('button', { name: 'Change the components' }).click();
  const list = page.getByRole('dialog');
  await typeDate(list, /Applies from/, seed.start);
  for (const code of [BASIC, HOUSE, BONUS]) await pick(page, list, /Add a component/, code);
  await list.getByRole('group', { name: BASIC }).getByText('Must have a value in every salary').click();
  await accessible(page, 'structure components dialog');
  await list.getByRole('button', { name: 'Save' }).click();
  await expect(page.getByText(/waits for another person to approve it/)).toBeVisible();
  await expect(page.getByRole('table')).toHaveCount(0);
  await expect(page.getByRole('button', { name: 'Change the components' })).toHaveCount(0); // a second change would drop the one that waits (review M4)
  await approve(second.page, STAFF, [BASIC, HOUSE]);
  await page.reload();
  await expect(page.getByRole('table')).toContainText(HOUSE);
  await expect(page.getByText(/waits for another person/)).toHaveCount(0);
  await expect(page.getByRole('button', { name: 'Change the components' })).toBeVisible();
  await typeDate(page.getByRole('main'), /Show the list as of/, '2019-03-31'); // the year is typed digit by digit: no half-typed day is asked for (review M5; noProblems below)
  await expect(page.getByRole('table')).toHaveCount(0);
  await typeDate(page.getByRole('main'), /Show the list as of/, seed.start);
  await expect(page.getByRole('table')).toContainText(HOUSE);

  // 3. The step after a hire has an address of its own, which a reload keeps (review M1); it may be left for later. Then the salary, on the employee's page; the maker cannot approve it.
  await page.goto(`/people/employees/new/salary/${seed.employment}`);
  await expect(page.getByRole('heading', { name: 'Give the new employee a salary' })).toBeVisible();
  await expect(page.getByRole('button', { name: 'Give a salary' })).toBeVisible();
  await accessible(page, 'salary step after a hire');
  await page.getByRole('button', { name: 'Later' }).click();
  await expect(page).toHaveURL(new RegExp(`/people/employees/${seed.employment}\\?hired$`));
  await page.goto(`/people/employees/${seed.employment}`);
  await page.getByRole('tab', { name: 'Salary', exact: true }).click();
  await page.getByRole('button', { name: 'Give a salary' }).click();
  const give = page.getByRole('dialog');
  await pick(page, give, /Salary structure/, new RegExp(STAFF));
  await typeDate(give, /Applies from/, seed.start);
  await give.getByRole('textbox', { name: `${BASIC}: amount` }).fill('1,00,000.50');
  await accessible(page, 'salary dialog');
  await shot(page, 'salary-give-en-light-1280');
  await give.getByRole('button', { name: 'Save' }).click();
  await expect(page.getByText(/Until then nothing changes/)).toBeVisible();
  await expect(page.getByText('No salary has been given yet')).toBeVisible();
  await page.goto('/approvals/changes');
  await expect(page.getByText('Your changes waiting for someone else')).toBeVisible();
  await expect(page.getByRole('button', { name: /^Approve/ })).toHaveCount(0);
  await approve(second.page, seed.name, [`${BASIC}: 100000.5`, STAFF]);
  await page.goto(`/people/employees/${seed.employment}`);
  await page.getByRole('tab', { name: 'Salary', exact: true }).click();
  await expect(page.getByRole('table').first()).toContainText('100,000.50');
  expect(page.url()).not.toContain('100000');
  expect(await page.evaluate(() => JSON.stringify({ ...localStorage, ...sessionStorage }) + document.title)).not.toMatch(/100,?000/);

  // 4. A one-time input for this month.
  await page.goto('/payroll/inputs');
  await pick(page, page.getByRole('main'), /Pay group/, seed.group);
  await page.getByRole('button', { name: 'Add an input' }).click();
  const input = page.getByRole('dialog');
  await input.getByRole('combobox', { name: /Employee/ }).fill(seed.name);
  await page.getByRole('option', { name: new RegExp(seed.name) }).click();
  await pick(page, input, /Component/, BONUS);
  await field(page, 'Amount').fill('2500.25');
  await input.getByRole('button', { name: 'Save' }).click();
  await expect(page.getByText(/1 request for this period waits for approval by a payroll manager\. Yours: 1\./)).toBeVisible();
  await approve(second.page, seed.name, [`${BONUS}: 2500.25`]);
  await page.goto('/payroll/inputs');
  await pick(page, page.getByRole('main'), /Pay group/, seed.group);
  await expect(page.getByRole('table')).toContainText('2,500.25');
  await expect(page.getByRole('table')).toContainText(seed.name);

  // 5. The run holds the salary, the component worked out from it and the input: 100,000.50 + 45,000.22 (45% of it is 45,000.225; the pay group rounds a half to the even cent) + 2,500.25.
  await page.goto('/payroll/runs');
  await page.getByRole('button', { name: /^New|Create|Start/ }).first().click();
  const start = page.getByRole('dialog');
  await pick(page, start, /Pay group/, seed.group);
  await start.getByRole('button', { name: /Pay period/ }).click();
  await page.getByRole('option').first().click();
  await start.getByRole('button', { name: 'Start run' }).click();
  await page.getByRole('button', { name: 'Calculate', exact: true }).click();
  await expect(page.getByText('The calculation was started.')).toBeVisible();
  await server.worker();
  await page.reload();
  await expect(page.getByRole('navigation', { name: 'Stages of the run' })).toContainText('Calculated (now)');
  await expect(page.getByRole('main')).toContainText('147,500.97');
  await shot(page, 'salary-calculated-run-en-light-1280');
  await page.goto('/payroll/inputs');
  await pick(page, page.getByRole('main'), /Pay group/, seed.group);
  await expect(page.getByRole('table')).toContainText('Used by a run');
  await expect(page.getByRole('button', { name: /Cancel/ })).toHaveCount(0);
  noProblems(page);
  noProblems(second.page);
  await first.context.close();
  await second.context.close();
});

test('NFR-11 NFR-12 GHR-06 the salary pages in English and Urdu at three widths; a person without the salary class sees no amount', async ({ browser }) => {
  test.setTimeout(300_000);
  const screens = [
    { path: '/payroll/components', name: 'components' }, { path: '/payroll/structures', name: 'structures' }, { path: '/payroll/inputs', name: 'inputs' }, { path: `/people/employees/${seed.employment}`, name: 'tab' },
  ];
  for (const language of ['en', 'ur'] as const) {
    const context = await browser.newContext({ colorScheme: language === 'ur' ? 'dark' : 'light', viewport: { width: 1280, height: 900 } });
    await display(context, { language });
    const page = await openPage(context);
    await page.goto('/sign-in');
    await page.locator('input[name="username"]').fill(maker);
    await page.locator('input[name="password"]').fill(PASSWORD);
    await page.locator('button[type="submit"]').click();
    await expect(page.locator('.erp-shell main h1')).toBeVisible();
    for (const width of [360, 768, 1280] as const) {
      await page.setViewportSize({ width, height: 900 });
      for (const screen of screens) {
        await page.goto(screen.path);
        await expect(page.locator('main h1')).toBeVisible();
        if (screen.name === 'tab') await page.getByRole('tab', { name: language === 'ur' ? 'تنخواہ' : 'Salary', exact: true }).click();
        if (screen.name === 'inputs') await pick(page, page.getByRole('main'), language === 'ur' ? /پے گروپ/ : /Pay group/, seed.group); // other scenarios of the shard have pay groups too
        await expect(page.locator('main table, main ul').first()).toBeVisible(); // a phone's width shows cards
        await expect(page.locator('main [aria-busy="true"]')).toHaveCount(0);
        expect(await page.evaluate(() => document.documentElement.dir)).toBe(language === 'ur' ? 'rtl' : 'ltr');
        await fitsWidth(page).catch((e: Error) => { throw new Error(`${screen.name} ${language} ${width}: ${e.message}`); });
        if (width === 1280) await accessible(page, `salary ${screen.name} ${language}`);
        if (width !== 768) await shot(page, `salary-${screen.name}-${language}-${width}`);
      }
    }
    noProblems(page);
    await context.close();
  }

  const reader = await person(browser, { permissions: ['hrm.employments.read', 'hrm.persons.read', 'hrm.pay.compensation.read', 'hrm.compensation_assignments.read', 'hrm.compensation_lines.read', 'hrm.salary_structures.read'], displayName: 'Nadia Noclass' });
  await reader.page.goto(`/people/employees/${seed.employment}`);
  await reader.page.getByRole('tab', { name: 'Salary', exact: true }).click();
  await expect(reader.page.getByText('Not shown to you').first()).toBeVisible();
  await expect(reader.page.getByRole('button', { name: /Change the salary|Give a salary/ })).toHaveCount(0);
  expect(await reader.page.getByRole('main').innerText()).not.toMatch(/100,?000/);
  noProblems(reader.page);
  await reader.context.close();
});
