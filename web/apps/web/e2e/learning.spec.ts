// The learning screens of S1.50a end to end (FR-HRM-LND-01 to LND-03, GHR-09, FR-XM-32, NFR-11, NFR-12): real API host, real access engine, real PostgreSQL.
// A line manager of four reports (who is also HR for this scenario) makes a course, schedules a session and opens it; a colleague nominates one of the reports from the catalogue; the manager
// approves the enrolment in the approvals inbox (nobody approves their own request) and the roster shows the person as enrolled. Then every learning screen is opened in English and Urdu at
// 360 and 1280 pixels: no sideways scroll, right to left in Urdu, no serious axe finding. Dates come from the page clock, which follows the harness clock (Asia/Karachi company days).
import { expect, test, type Page } from '@playwright/test';
import { accessible, display, fitsWidth, noProblems, openPage, PASSWORD, person, server, shot } from './support';

test.describe.configure({ mode: 'serial' });

const READS = ['hrm.employments.read', 'hrm.employment_assignments.read', 'hrm.persons.read', 'org.companies.read', 'org.org_units.read', 'org.branches.read', 'wf.workflow_instances.read'];
const MANAGER = [
  'hrm.courses.read', 'hrm.courses.create', 'hrm.courses.update', 'hrm.course_sessions.read', 'hrm.course_sessions.manage', 'hrm.session_enrollments.read', 'hrm.session_enrollments.request',
  'hrm.learning_records.read', 'hrm.learning_records.record', 'wf.workflow_tasks.read', 'wf.workflow_tasks.decide', ...READS,
];
const COLLEAGUE = ['hrm.courses.read', 'hrm.course_sessions.read', 'hrm.session_enrollments.request', 'hrm.session_enrollments.read', 'hrm.learning_records.read', ...READS];

let manager: Awaited<ReturnType<typeof person>>;
let colleague: Awaited<ReturnType<typeof person>>;
let seed: Awaited<ReturnType<typeof server.leaveSeed>>;
let sessionId = '';

async function signIn(page: Page, username: string): Promise<void> {
  await page.goto('/sign-in');
  await page.locator('input[name="username"]').fill(username);
  await page.locator('input[name="password"]').fill(PASSWORD);
  await page.locator('button[type="submit"]').click();
  await expect(page.locator('.erp-shell main h1')).toBeVisible();
}

async function typeDate(page: Page, name: RegExp, iso: string): Promise<void> {
  const group = page.getByRole('group', { name }).first();
  const [y, m, d] = iso.split('-') as [string, string, string];
  for (const [segment, text] of [['month', m], ['day', d], ['year', y]] as const) {
    await group.getByRole('spinbutton', { name: new RegExp(`^${segment}`, 'i') }).first().click();
    await page.keyboard.type(text);
  }
}

/** A day some days after the page's own (harness) clock, as yyyy-MM-dd. */
const daysAhead = (page: Page, days: number): Promise<string> => page.evaluate((n) => new Date(Date.now() + n * 86_400_000).toISOString().slice(0, 10), days);

test('FR-HRM-LND-01 FR-HRM-LND-02 HR makes a course, schedules a session and opens it for enrolment', async ({ browser }) => {
  manager = await person(browser, { permissions: MANAGER, displayName: 'Hamza Manager' });
  seed = await server.leaveSeed(manager.username);
  const page = manager.page;

  await page.goto('/learning/courses/new');
  await expect(page.getByRole('heading', { name: 'New course' })).toBeVisible();
  await page.getByRole('textbox', { name: /^Code/ }).fill('SAFE-1');
  await page.getByRole('textbox', { name: /Name in English/ }).fill('Workplace safety');
  await page.getByRole('textbox', { name: /Duration/ }).fill('8');
  await page.getByRole('button', { name: 'Save' }).click();
  await expect(page.getByText(/Course SAFE-1 was added\./)).toBeVisible();

  await page.goto('/learning/sessions/new');
  await expect(page.getByRole('heading', { name: 'New session' })).toBeVisible();
  await page.getByRole('button', { name: /Course/ }).click();
  await page.getByRole('option', { name: /SAFE-1/ }).click();
  const start = await daysAhead(page, 14);
  await typeDate(page, /^Start date/, start);
  await typeDate(page, /^End date/, start);
  await page.getByRole('textbox', { name: /Seats \(capacity\)/ }).fill('10');
  await page.getByRole('textbox', { name: 'Venue' }).fill('Room 1');
  await page.getByRole('button', { name: 'Save' }).click();
  await expect(page.getByRole('heading', { name: 'Session roster' })).toBeVisible();
  sessionId = /\/learning\/sessions\/([^/?]+)/.exec(page.url())?.[1] ?? '';
  expect(sessionId).not.toBe('');
  await page.getByRole('button', { name: /^Open .* for enrolment$/ }).click();
  await expect(page.getByText('The session is open for enrolment.')).toBeVisible();
  await expect(page.getByText('Nobody enrolled yet')).toBeVisible();
  noProblems(page);
});

test('FR-HRM-LND-02 FR-XM-32 a colleague nominates a report from the catalogue; the manager approves it in the inbox and the roster shows the person', async ({ browser }) => {
  colleague = await person(browser, { permissions: COLLEAGUE, displayName: 'Sana Colleague' });
  const page = colleague.page;
  await page.goto(`/learning/catalogue?employmentId=${seed.reports[0]}`);
  await expect(page.getByText('You are choosing a course for someone else')).toBeVisible();
  const card = page.getByRole('listitem').filter({ has: page.getByRole('heading', { name: /Workplace safety/ }) });
  await expect(card.getByText('10 seats left')).toBeVisible();
  await card.getByRole('button', { name: /^Enrol in Workplace safety/ }).click();
  const dialog = page.getByRole('dialog');
  await expect(dialog.getByText(/The request goes to your approver/)).toBeVisible();
  await accessible(page, 'enrolment dialog');
  await dialog.getByRole('button', { name: 'Nominate' }).click();
  await expect(dialog.getByText('Request sent')).toBeVisible();
  noProblems(page);

  const context = await browser.newContext({ viewport: { width: 1280, height: 900 } });
  await display(context, { language: 'en' });
  const approver = await openPage(context);
  await signIn(approver, manager.username);
  await approver.goto('/approvals');
  await expect(approver.getByRole('heading', { name: 'Approvals', level: 1 })).toBeVisible();
  await approver.getByRole('grid', { name: 'Requests' }).getByRole('button', { name: /^Open Enrolment of .* in Workplace safety/ }).click();
  await approver.getByRole('button', { name: 'Approve' }).first().click();
  await approver.getByRole('dialog').getByRole('button', { name: 'Approve' }).click();
  await expect(approver.getByRole('dialog')).toBeHidden(); // the decision is saved before the roster is opened
  await approver.goto(`/learning/sessions/${sessionId}`);
  const roster = approver.getByRole('table', { name: 'Roster' });
  await expect(roster.getByText('Enrolled')).toBeVisible();
  await accessible(approver, 'roster');
  noProblems(approver);
  await context.close();
});

test('G34 FR-HRM-LND-02 FR-HRM-LND-03 (B163) the manager nominates somebody who never had a seat and enters their outside certificate', async () => {
  const page = manager.page;
  await page.goto('/learning/team');
  const choose = async (title: string): Promise<string> => {
    const dialog = page.getByRole('dialog', { name: title });
    await dialog.getByRole('button', { name: /Show options/ }).click();
    const option = page.getByRole('option').nth(2); // the first is the manager, the second has a seat already
    const name = (await option.innerText()).split('\n')[0] ?? '';
    await option.click();
    await accessible(page, `choosing a person: ${title}`);
    await dialog.getByRole('button', { name: 'Continue' }).click();
    return name;
  };
  await page.getByRole('button', { name: 'Nominate for a course', exact: true }).click();
  await choose('Nominate for a course');
  const session = page.getByRole('dialog');
  await session.getByRole('button', { name: /Session/ }).click();
  await page.getByRole('option', { name: /SAFE-1 Workplace safety/ }).click();
  await session.getByRole('button', { name: 'Continue' }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Nominate' }).click();
  await expect(page.getByRole('dialog').getByText('Request sent')).toBeVisible();
  await page.goto('/learning/team');

  await page.getByRole('button', { name: 'Add external learning' }).click();
  const person = await choose('Add external learning');
  const form = page.getByRole('dialog');
  await form.getByRole('textbox', { name: /Title/ }).fill('First aid');
  await typeDate(page, /Completed on/, await daysAhead(page, -5));
  await form.getByRole('button', { name: /Outcome/ }).click();
  await page.getByRole('option', { name: 'Passed', exact: true }).click();
  await shot(page, 'learning-outside-certificate-en-1280');
  await form.getByRole('button', { name: 'Add record' }).click();
  await expect(page.getByRole('dialog')).toBeHidden();
  const records = page.getByRole('table', { name: 'Recent learning records' });
  await expect(records.getByRole('row').filter({ hasText: person }).getByText('First aid')).toBeVisible();
  noProblems(page);
});

test('FR-HRM-LND-01 FR-HRM-LND-03 the learning screens in English and Urdu at two widths', async ({ browser }) => {
  const screens = [
    { path: '/learning/catalogue', name: 'catalogue', ready: 'main ul[aria-label]' },
    { path: '/learning/my', name: 'my', ready: 'main h2' },
    { path: '/learning/sessions', name: 'sessions', ready: 'main table' },
    { path: `/learning/sessions/${sessionId}`, name: 'roster', ready: 'main table' },
    { path: '/learning/team', name: 'team', ready: 'main h2' },
    { path: '/learning/courses', name: 'courses', ready: 'main table' },
  ];
  for (const language of ['en', 'ur'] as const) {
    const context = await browser.newContext({ viewport: { width: 1280, height: 900 } });
    await display(context, { language });
    const page = await openPage(context);
    await signIn(page, manager.username);
    for (const width of [360, 1280] as const) {
      await page.setViewportSize({ width, height: 900 });
      for (const screen of screens) {
        await page.goto(screen.path);
        await expect(page.locator(screen.ready).first()).toBeVisible();
        await expect(page.locator('main [aria-busy="true"]')).toHaveCount(0);
        expect(await page.evaluate(() => document.documentElement.dir)).toBe(language === 'ur' ? 'rtl' : 'ltr');
        await fitsWidth(page).catch((e: Error) => { throw new Error(`${screen.name} ${language} ${width}: ${e.message}`); });
        if (width === 1280) {
          await accessible(page, `${screen.name} ${language}`);
          await shot(page, `learning-${screen.name}-${language}-${width}`);
        }
      }
    }
    noProblems(page);
    await context.close();
  }
});
