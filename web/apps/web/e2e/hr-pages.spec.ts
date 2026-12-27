// The HR pages of functions the server already had (slice S1.96; FR-HRM-ERL-05, -08, FR-HRM-ONB-10, FR-HRM-POS-07, FR-HRM-ATT-39): real API host, real access engine, real
// PostgreSQL, shipped roles only. HR sets up a help desk queue with an agent, a category, a standard reply and an article; gives a field duty and cancels it; writes a new
// version of a job; gives a new hire a buddy. Every page is scanned, one in Urdu and on a phone's width too.
import { expect, test, type Page } from '@playwright/test';
import { accessible, display, field, fitsWidth, noProblems, person, server, shot, type Person } from './support';

test.describe.configure({ mode: 'serial' });

let hr: Person;
let agent: Person;
let opener: Person;
let seed: Awaited<ReturnType<typeof server.casesSeed>>;
let site: Awaited<ReturnType<typeof server.locationSeed>>;
const mark = Math.random().toString(36).slice(2, 7);

const dialog = (page: Page) => page.getByRole('dialog');
async function select(page: Page, label: RegExp, option: string | RegExp) {
  await dialog(page).getByRole('button', { name: label }).click();
  await page.getByRole('option', { name: option }).first().click();
}
async function pickPerson(page: Page, label: RegExp, number: string) {
  await page.getByRole('combobox', { name: label }).fill(number);
  await page.getByRole('option').filter({ hasText: number }).first().click();
}

test.beforeAll(async ({ browser }) => {
  hr = await person(browser, { permissions: [], baselineRole: 'hr_admin', displayName: 'Hina Hr' });
  agent = await person(browser, { permissions: [], baselineRole: 'hr_admin', displayName: 'Ali Agent' });
  // Only for the seed, which makes the two people employees of the customer's company.
  opener = await person(browser, { permissions: ['hrm.cases.create', 'hrm.case_types.manage', 'hrm.employments.read', 'hrm.persons.read', 'org.companies.read'], displayName: 'Omar Opener' });
  seed = await server.casesSeed(opener.username, [hr.username, agent.username]);
  site = await server.locationSeed();
  await server.orgStructure(`hp${mark}`);
});
test.afterAll(async () => {
  for (const p of [hr, agent, opener]) await p.context.close();
});

test('FR-HRM-ERL-05 ERL-08 a queue with an agent, a category, a standard reply and an article', async () => {
  const page = hr.page;
  await page.goto('/helpdesk/queue');
  await page.getByRole('tab', { name: 'Set-up' }).click();
  await page.getByRole('button', { name: 'New queue' }).click();
  await field(page, 'Code').fill(`q-${mark}`);
  await field(page, 'Name in English').fill(`Desk ${mark}`);
  await dialog(page).getByRole('button', { name: 'Save' }).click();
  await expect(dialog(page)).toHaveCount(0);

  await pickPerson(page, /Add an agent/, seed.numbers[agent.username]!);
  await page.getByRole('button', { name: 'Add', exact: true }).click();
  await expect(page.getByRole('list', { name: 'Agents of this queue' })).toContainText(seed.numbers[agent.username]!);

  await page.getByRole('button', { name: 'New category' }).click();
  await field(page, 'Code').fill(`c-${mark}`);
  await field(page, 'Name in English').fill(`Letters ${mark}`);
  await select(page, /Queue/, `Desk ${mark}`);
  await field(page, 'Hours to a first answer').fill('8');
  await field(page, 'Hours to a resolution').fill('40');
  await dialog(page).getByRole('button', { name: 'Save' }).click();
  await expect(dialog(page)).toHaveCount(0);
  await page.getByRole('button', { name: `Change Letters ${mark}` }).click();
  await field(page, 'Hours to a resolution').fill('48');
  await dialog(page).getByRole('button', { name: 'Save' }).click();
  await expect(page.getByRole('cell', { name: '48', exact: true })).toBeVisible();

  await page.getByRole('button', { name: 'New standard reply' }).click();
  await field(page, 'Code').fill(`r-${mark}`);
  await field(page, 'Title in English').fill(`Received ${mark}`);
  await field(page, 'Text in English').fill('We have your request.');
  await dialog(page).getByRole('button', { name: 'Save' }).click();
  await expect(page.getByText(`Received ${mark}`)).toBeVisible();
  await accessible(page, 'help desk set-up');
  await shot(page, 'hr-pages-helpdesk-setup');

  await page.getByRole('tab', { name: 'Articles' }).click();
  await page.getByRole('button', { name: 'New article' }).click();
  await field(page, 'Code').fill(`a-${mark}`);
  await field(page, 'Title').fill(`Pay day ${mark}`);
  await field(page, 'Text').fill('Salaries are paid on the last working day.\n\n<b>not bold here</b> is typed text');
  await accessible(page, 'new article');
  await dialog(page).getByRole('button', { name: 'Save' }).click();
  await page.getByRole('button', { name: `Publish Pay day ${mark}` }).click();
  await expect(page.getByRole('row', { name: new RegExp(`Pay day ${mark}`) })).toContainText('Published');
  await page.getByRole('button', { name: `Read Pay day ${mark}` }).click();
  await expect(dialog(page).getByText('Salaries are paid')).toBeVisible();
  await page.keyboard.press('Escape');
  await expect(dialog(page)).toHaveCount(0);
});

test('FR-HRM-ATT-39 a field duty is assigned and cancelled, in Urdu and on a phone too', async () => {
  const page = hr.page;
  await page.goto('/time/field-duty');
  await page.getByRole('button', { name: 'Assign field duty' }).click();
  await pickPerson(page, /Employee/, seed.numbers[agent.username]!);
  const from = dialog(page).getByRole('group', { name: /^From/ }).getByRole('spinbutton');
  await from.nth(0).pressSequentially('01');
  await from.nth(1).pressSequentially('15');
  await from.nth(2).pressSequentially('2031');
  await dialog(page).getByText(new RegExp(site.site)).click();
  await expect(dialog(page).getByRole('checkbox', { name: new RegExp(site.site) })).toBeChecked();
  await accessible(page, 'assign field duty');
  await dialog(page).getByRole('button', { name: 'Assign', exact: true }).click();
  await expect(page.getByRole('rowheader', { name: new RegExp(seed.numbers[agent.username]!) })).toBeVisible();
  await accessible(page, 'field duty');
  await shot(page, 'hr-pages-field-duty');

  await display(hr.context, { language: 'ur' });
  await page.setViewportSize({ width: 360, height: 800 });
  await page.reload();
  await expect(page.getByRole('heading', { level: 1, name: 'فیلڈ ڈیوٹی' })).toBeVisible();
  await fitsWidth(page);
  await accessible(page, 'field duty in Urdu');
  await display(hr.context, { language: 'en' });
  await page.setViewportSize({ width: 1280, height: 900 });
  await page.reload();

  await page.getByRole('button', { name: /^Cancel duty of/ }).click();
  await field(page, 'Reason').fill('Back at the office');
  await dialog(page).getByRole('button', { name: 'Cancel duty' }).click();
  await expect(page.getByRole('cell', { name: 'Cancelled' })).toBeVisible();
  noProblems(page);
});

test('FR-HRM-POS-07 a new version of a job', async () => {
  const page = hr.page;
  await page.goto('/hr/positions/tools');
  await field(page, 'Code').fill(`J-${mark}`);
  await field(page, 'Job title').fill('Clerk');
  await page.getByRole('button', { name: 'Create' }).click();
  await page.getByRole('button', { name: `Versions and positions of J-${mark}` }).click();
  await dialog(page).getByRole('button', { name: 'New version' }).click();
  const starts = dialog(page).getByRole('group', { name: /^Starts on/ }).getByRole('spinbutton');
  await starts.nth(0).pressSequentially('01');
  await starts.nth(1).pressSequentially('01');
  await starts.nth(2).pressSequentially('2033');
  await dialog(page).getByRole('textbox', { name: /^Job title/ }).fill('Senior clerk');
  await accessible(page, 'new job version');
  await dialog(page).getByRole('button', { name: 'Save the new version' }).click();
  await expect(dialog(page).getByRole('heading', { name: /Senior clerk/ })).toBeVisible();
  await dialog(page).getByRole('tab', { name: 'Positions' }).click();
  await expect(dialog(page).getByText('No position holds this job.')).toBeVisible();
  await accessible(page, 'positions of a job');
});

test('FR-HRM-ONB-10 a new hire gets a buddy', async () => {
  const page = hr.page;
  await page.goto('/people/employees');
  await page.getByRole('searchbox').or(page.getByRole('textbox', { name: /Search/ })).first().fill(seed.numbers[agent.username]!);
  await page.getByRole('link', { name: new RegExp('Ali') }).first().click();
  await page.getByRole('tab', { name: 'Buddy' }).click();
  await pickPerson(page, /Buddy/, seed.numbers[hr.username]!);
  await page.getByRole('button', { name: 'Give as buddy' }).click();
  await expect(page.getByRole('button', { name: 'End this buddy' })).toBeVisible();
  await accessible(page, 'buddy tab');
  await page.getByRole('tab', { name: 'Leave at transfer' }).click();
  await expect(page.getByText('This person has not moved to another company.')).toBeVisible();
  noProblems(page);
});

test('FR-HRM-REC-01 REC-05 REC-07 a draft request and a scorecard template are changed, a pipeline is archived', async () => {
  const page = hr.page;
  await page.goto('/recruitment');
  await page.getByRole('button', { name: 'New hiring request' }).click();
  await dialog(page).getByRole('button', { name: /Unit/ }).click();
  await page.getByRole('option', { name: 'Unit DEPT' }).first().click();
  await field(page, 'Job title').fill(`Driver ${mark}`);
  await dialog(page).getByRole('button', { name: 'Save' }).click();
  await dialog(page).getByRole('button', { name: 'Change the request' }).click();
  await page.getByRole('dialog', { name: 'Change the request' }).getByRole('textbox', { name: /^Job title/ }).fill(`Senior driver ${mark}`);
  await accessible(page, 'change a hiring request');
  await page.getByRole('dialog', { name: 'Change the request' }).getByRole('button', { name: 'Save' }).click();
  await expect(page.getByRole('dialog').getByText(`Senior driver ${mark}`)).toBeVisible();
  await page.keyboard.press('Escape');
  await expect(dialog(page)).toHaveCount(0);

  await page.getByRole('tab', { name: 'Pipeline set-up' }).click();
  await page.getByRole('button', { name: 'New pipeline' }).click();
  await dialog(page).getByRole('textbox', { name: /^Code/ }).first().fill(`p-${mark}`);
  await dialog(page).getByRole('textbox', { name: /^Name \(English\)/ }).first().fill(`Path ${mark}`);
  await dialog(page).getByRole('textbox', { name: /^Name \(English\)/ }).nth(1).fill('Screening');
  await dialog(page).getByRole('button', { name: 'Save' }).click();
  await page.getByRole('button', { name: `Archive Path ${mark}` }).click();
  await accessible(page, 'archive a pipeline');
  await dialog(page).getByRole('button', { name: 'Archive' }).click();
  await expect(page.getByRole('button', { name: `Archive Path ${mark}` })).toHaveCount(0);

  await page.getByRole('tab', { name: 'Scorecard templates' }).click();
  await page.getByRole('button', { name: 'New template' }).click();
  await dialog(page).getByRole('textbox', { name: /^Code/ }).first().fill(`s-${mark}`);
  await dialog(page).getByRole('textbox', { name: /^Name \(English\)/ }).fill(`Card ${mark}`);
  await dialog(page).getByRole('textbox', { name: /^Code/ }).nth(1).fill('talk');
  await dialog(page).getByRole('textbox', { name: /^Name\s*\*?$/ }).fill('Talking');
  await dialog(page).getByRole('button', { name: 'Save' }).click();
  await page.getByRole('button', { name: `Edit Card ${mark}` }).click();
  await dialog(page).getByRole('textbox', { name: /^Name \(English\)/ }).fill(`Card two ${mark}`);
  await dialog(page).getByRole('button', { name: 'Save' }).click();
  await expect(page.getByRole('button', { name: `Edit Card two ${mark}` })).toBeVisible();
  noProblems(page);
});

test('FR-HRM-POS-02 an exception beyond the budget is recorded and waits for approval', async () => {
  const page = hr.page;
  await page.goto('/hr/strength-report');
  await page.getByRole('button', { name: 'Record an exception' }).click();
  await pickPerson(page, /Employee/, seed.numbers[agent.username]!);
  await select(page, /Unit/, 'Unit DEPT');
  const date = dialog(page).getByRole('group', { name: /^Placement starts/ }).getByRole('spinbutton');
  await date.nth(0).pressSequentially('01');
  await date.nth(1).pressSequentially('01');
  await date.nth(2).pressSequentially('2033');
  await dialog(page).getByRole('textbox', { name: /^Reason/ }).fill('Cover for a project');
  await accessible(page, 'record an exception');
  await dialog(page).getByRole('button', { name: 'Send for approval' }).click();
  await expect(page.getByRole('cell', { name: 'Cover for a project' })).toBeVisible();
  await expect(page.getByText('Waiting for approval')).toBeVisible();
  await accessible(page, 'exceptions beside the strength report');
});
