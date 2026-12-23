// Announcements, polls, surveys and the staff directory end to end (slice S1.72f; FR-HRM-ERL-06, -07, NTF-13): real API host, real access engine, real PostgreSQL. HR writes and publishes through the
// screens, an employee acknowledges, votes and answers, and results appear only as the server allows (never under the minimum group). Every page in Urdu is right to left,
// fits a phone and has no serious or critical axe finding.
import { expect, test, type Page } from '@playwright/test';
import { accessible, display, field, fitsWidth, noProblems, openPage, PASSWORD, person, server, shot, type Person } from './support';

test.describe.configure({ mode: 'serial' });

const HR = ['hrm.cases.create', 'hrm.case_types.manage', 'hrm.employments.read', 'hrm.persons.read', 'org.companies.read',
  'hrm.announcements.manage', 'hrm.announcements.read', 'hrm.polls.manage', 'hrm.polls.vote', 'hrm.surveys.manage', 'hrm.surveys.respond', 'hrm.surveys.results'];
const STAFF = ['hrm.announcements.read', 'hrm.polls.vote', 'hrm.surveys.respond', 'hrm.directory.read', 'hrm.employments.read'];
const ANNOUNCEMENT = 'Fire drill on Friday';
const QUESTION = 'Which day suits the team lunch?';
const SURVEY = 'How is work this month';
const COMMENT = 'The canteen is warm.';

let hr: Person;
let staff: Person;

const ready = (page: Page) => expect(page.locator('main [aria-busy="true"]')).toHaveCount(0);

/** Types a day into the date field of the dialog, segment by segment (the field's segments follow the language's order). */
async function typeDate(page: Page, label: string, iso: string): Promise<void> {
  const [year, month, day] = iso.split('-') as [string, string, string];
  const group = page.getByRole('dialog').getByRole('group', { name: new RegExp(`^${label}`) });
  for (const [segment, text] of [['month', month], ['day', day], ['year', year]] as const) {
    await group.getByRole('spinbutton', { name: new RegExp(`^${segment}`, 'i') }).first().click();
    await page.keyboard.type(text);
  }
}

const karachiDay = async (offset: number) => new Intl.DateTimeFormat('en-CA', { timeZone: 'Asia/Karachi' }).format(new Date((await server.now()) + offset * 86_400_000));

test.beforeAll(async ({ browser }) => {
  hr = await person(browser, { permissions: HR, displayName: 'Ayesha People' });
  staff = await person(browser, { permissions: STAFF, baselineRole: 'employee', displayName: 'Sami Staff' });
  await server.casesSeed(hr.username, [hr, staff].map((p) => p.username));
  await server.setting('hrm.erl.survey_min_group', '3');
});

test.afterAll(async () => {
  await server.clearSetting('hrm.erl.survey_min_group');
  for (const p of [hr, staff]) await p.context.close();
});

test('FR-HRM-ERL-06 an announcement is published to everybody and the employee confirms it', async () => {
  const page = hr.page;
  await page.goto('/announcements');
  await expect(page.getByRole('heading', { name: 'Announcements', level: 1 })).toBeVisible();
  await page.getByRole('tab', { name: 'Manage' }).click();
  await page.getByRole('button', { name: 'New announcement' }).click();
  await field(page, 'Title').fill(ANNOUNCEMENT);
  await field(page, 'Text').fill('Assemble at the gate.\n\nBring your badge.');
  await page.getByRole('dialog').getByText('Ask readers to confirm they have read it').click();
  await accessible(page, 'announcement form');
  await page.getByRole('dialog').getByRole('button', { name: 'Save' }).click();
  const row = page.getByRole('row', { name: new RegExp(ANNOUNCEMENT) });
  await row.getByRole('button', { name: 'Publish' }).click();
  await page.getByRole('alertdialog').getByRole('button', { name: 'Publish' }).click();
  await expect(row.getByText('Published')).toBeVisible();

  await staff.page.goto('/announcements');
  const card = staff.page.getByRole('article', { name: ANNOUNCEMENT });
  await expect(card.getByText('Bring your badge.')).toBeVisible();
  await card.getByRole('button', { name: 'I have read this' }).click();
  await expect(card.getByText(/You confirmed reading this/)).toBeVisible();
  await accessible(staff.page, 'announcements mine');
  await expect(staff.page.getByRole('tab', { name: 'Manage' })).toHaveCount(0);

  await page.reload();
  await page.getByRole('tab', { name: 'Manage' }).click();
  await row.getByRole('button', { name: 'Who has confirmed' }).click();
  await expect(page.getByRole('dialog').getByText(/1 of \d+/)).toBeVisible();
  await accessible(page, 'announcement tracking');
  noProblems(page);
  noProblems(staff.page);
});

test('FR-HRM-ERL-06 a poll is voted and its anonymous result stays hidden under the minimum group', async () => {
  const page = hr.page;
  await page.goto('/polls');
  await page.getByRole('tab', { name: 'Manage' }).click();
  await page.getByRole('button', { name: 'New poll' }).click();
  await field(page, 'Question').fill(QUESTION);
  await field(page, 'Choice 1').fill('Thursday');
  await field(page, 'Choice 2').fill('Friday');
  await typeDate(page, 'Closes on', await karachiDay(7));
  await page.getByRole('dialog').getByRole('button', { name: 'Save' }).click();
  const row = page.getByRole('row', { name: new RegExp(QUESTION.replace('?', '\\?')) });
  await row.getByRole('button', { name: 'Open' }).click();
  await page.getByRole('alertdialog').getByRole('button', { name: 'Open' }).click();
  await expect(row.getByRole('button', { name: 'Close now' })).toBeVisible();
  await expect(row.getByRole('button', { name: 'Results' })).toHaveCount(0);

  await staff.page.goto('/polls');
  const card = staff.page.getByRole('article', { name: QUESTION });
  await card.getByText('Friday').click();
  await card.getByRole('button', { name: 'Vote' }).click();
  await expect(card.getByText('You have voted.')).toBeVisible();
  await accessible(staff.page, 'polls mine');

  await row.getByRole('button', { name: 'Close now' }).click();
  await page.getByRole('alertdialog').getByRole('button', { name: 'Close now' }).click();
  await row.getByRole('button', { name: 'Results' }).click();
  await expect(page.getByRole('dialog').getByText(/fewer people answered than the minimum group size/)).toBeVisible();
  noProblems(page);
  noProblems(staff.page);
});

test('FR-HRM-ERL-07 a survey is answered without a name and its result stays hidden under the minimum group', async () => {
  const page = hr.page;
  await page.goto('/surveys');
  await page.getByRole('tab', { name: 'Manage' }).click();
  await page.getByRole('button', { name: 'New survey' }).click();
  await field(page, 'Title').fill(SURVEY);
  await field(page, 'Text of question 1').fill('How was your month?');
  await page.getByRole('dialog').getByRole('button', { name: 'Add a question' }).click();
  await field(page, 'Text of question 2').fill('Anything to add?');
  await page.getByRole('dialog').getByRole('button', { name: /Type of question 2/ }).click();
  await page.getByRole('option', { name: 'Free text' }).click();
  await typeDate(page, 'Opens on', await karachiDay(0));
  await typeDate(page, 'Closes on', await karachiDay(5));
  await accessible(page, 'survey form');
  await page.getByRole('dialog').getByRole('button', { name: 'Save' }).click();
  const row = page.getByRole('row', { name: new RegExp(SURVEY) });
  await row.getByRole('button', { name: 'Open' }).click();
  await page.getByRole('alertdialog').getByRole('button', { name: 'Open' }).click();
  await expect(row.getByRole('button', { name: 'Close now' })).toBeVisible();

  await staff.page.goto('/surveys');
  await staff.page.getByRole('article', { name: SURVEY }).getByRole('button', { name: 'Answer' }).click();
  await expect(staff.page).toHaveURL(/\/surveys\/[0-9a-f-]{36}$/);
  await staff.page.getByRole('radiogroup', { name: /How was your month/ }).getByText('4').click();
  await staff.page.getByRole('textbox', { name: 'Anything to add?' }).fill(COMMENT);
  await accessible(staff.page, 'survey sheet');
  await shot(staff.page, 'survey-sheet-en-1280');
  await staff.page.getByRole('button', { name: 'Send answers' }).click();
  await expect(staff.page.getByText(/Thank you/)).toBeVisible();
  await expect(staff.page.locator('main')).not.toContainText(COMMENT);
  const stored = await staff.page.evaluate(() => JSON.stringify(window.localStorage) + JSON.stringify(window.sessionStorage));
  expect(stored).not.toContain('canteen');

  await row.getByRole('button', { name: 'Close now' }).click();
  await page.getByRole('alertdialog').getByRole('button', { name: 'Close now' }).click();
  await row.getByRole('button', { name: 'Results' }).click();
  await expect(page.getByRole('dialog').getByText(/fewer people answered than the minimum group size/)).toBeVisible();
  noProblems(page);
  noProblems(staff.page);
});

test('R-1651 the staff directory lists colleagues by name and is searched on the server', async () => {
  const page = staff.page;
  await page.goto('/directory');
  await expect(page.getByRole('heading', { name: 'Staff directory', level: 1 })).toBeVisible();
  await expect(page.getByRole('rowheader', { name: 'Ayesha People' })).toBeVisible();
  await field(page, 'Search by name or job title').fill('Ayes');
  await expect(page.getByRole('rowheader', { name: 'Sami Staff' })).toHaveCount(0);
  await expect(page.getByRole('rowheader', { name: 'Ayesha People' })).toBeVisible();
  await field(page, 'Search by name or job title').fill('nobody-at-all');
  await expect(page.getByText('Nobody matches your search.')).toBeVisible();
  await accessible(page, 'staff directory');
  noProblems(page);
});

test('FR-HRM-ERL-06 -07 the announcement, poll, survey and directory screens in Urdu are right to left and fit a phone', async ({ browser }) => {
  const context = await browser.newContext({ viewport: { width: 1280, height: 900 } });
  await display(context, { language: 'ur' });
  const page = await openPage(context);
  await page.goto('/sign-in');
  await page.locator('input[name="username"]').fill(staff.username);
  await page.locator('input[name="password"]').fill(PASSWORD);
  await page.locator('button[type="submit"]').click();
  await expect(page.locator('.erp-shell main h1')).toBeVisible();
  for (const width of [360, 1280] as const) {
    await page.setViewportSize({ width, height: 900 });
    for (const name of ['announcements', 'polls', 'surveys', 'directory']) {
      await page.goto(`/${name}`);
      await expect(page.locator('main h1')).toBeVisible();
      await ready(page);
      expect(await page.evaluate(() => document.documentElement.dir)).toBe('rtl');
      await fitsWidth(page).catch((e: Error) => { throw new Error(`${name} ur ${width}: ${e.message}`); });
      await accessible(page, `${name} ur ${width}`);
      await shot(page, `${name}-ur-${width}`);
    }
  }
  noProblems(page);
  await context.close();
});
