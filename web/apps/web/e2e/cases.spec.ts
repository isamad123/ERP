// Employee-relations cases and the public anonymous-report page end to end (slice S1.72e; FR-HRM-ERL-01 to -03, BR-14, FR-XM-32): real API host, real access engine, real
// PostgreSQL. A case goes from opening to its decision through the screens of three people; the party it is about and an HR colleague outside the team get the page of an address
// that does not exist. A person who is signed in on the same browser reports without a name: the report page sends no cookie, no token and no refresh, and keeps nothing on the
// device; the team answers, and the reporter reads the answer with the code. Every page in Urdu is right to left, fits a phone and has no serious or critical axe finding.
import { expect, test, type Page, type Request } from '@playwright/test';
import { accessible, advance, display, field, fitsWidth, menu, noProblems, openPage, PASSWORD, person, server, shot, type Person } from './support';

test.describe.configure({ mode: 'serial' });

const OPENER = ['hrm.cases.create', 'hrm.case_types.manage', 'hrm.employments.read', 'hrm.persons.read', 'org.companies.read'];
const SUMMARY = 'Shouted at a colleague in the store room on Monday.';
const NOTE = 'Spoke to the storekeeper, who confirms it.';
const REPORT = 'The gate register is filled in the evening for the whole day.';
const REPORT_SETTINGS = [
  ['hrm.erl.anonymous_reporting_enabled', 'true'],
  ['hrm.erl.anonymous_notice_en', '"TEST notice: your report goes to the case team."'],
  ['hrm.erl.anonymous_notice_ur', '"TEST نوٹس: آپ کی رپورٹ ٹیم کو جاتی ہے۔"'],
  ['hrm.erl.anonymous_address_rate_per_minute', '100'],
  ['hrm.erl.anonymous_rate_per_minute', '1000'],
] as const;

let opener: Person;
let decider: Person;
let party: Person;
let outsider: Person;
let seed: Awaited<ReturnType<typeof server.casesSeed>>;

/** Chooses a person or an employee in a search field of the dialog. */
async function choose(page: Page, label: string, search: string): Promise<void> {
  await page.getByRole('dialog').getByRole('combobox', { name: label }).fill(search);
  await page.getByRole('option').filter({ hasText: search }).first().click();
}

async function select(page: Page, label: string, option: string): Promise<void> {
  await page.getByRole('dialog').getByRole('button', { name: new RegExp(label) }).click();
  await page.getByRole('option', { name: option, exact: true }).click();
}

const ready = (page: Page) => expect(page.locator('main [aria-busy="true"]')).toHaveCount(0);

test.beforeAll(async ({ browser }) => {
  opener = await person(browser, { permissions: OPENER, displayName: 'Ayesha Intake' });
  decider = await person(browser, { displayName: 'Daud Decider' });
  party = await person(browser, { displayName: 'Pervez Party', permissions: ['hrm.cases.raise', 'hrm.employments.read'] });
  outsider = await person(browser, { permissions: ['hrm.employments.read', 'hrm.persons.read'], displayName: 'Hina Colleague' });
  seed = await server.casesSeed(opener.username, [opener, decider, party, outsider].map((p) => p.username));
});

test.afterAll(async () => { for (const p of [opener, decider, party, outsider]) await p.context.close(); });

test('FR-HRM-ERL-01 BR-14 a case from opening to its decision, and nobody outside the team learns that it exists', async ({ browser }) => {
  const page = opener.page;
  await page.goto('/cases');
  await expect(page.getByRole('heading', { name: 'Cases I work on', level: 1 })).toBeVisible();
  await page.getByRole('button', { name: 'Open a case' }).click();
  await select(page, 'Kind of case', seed.discipline);
  await choose(page, 'Respondent', seed.numbers[party.username]!);
  await field(page, 'What the case is about').fill(SUMMARY);
  await page.getByRole('dialog').getByText('I have no conflict of interest in this matter').click();
  await accessible(page, 'open a case');
  await page.getByRole('button', { name: 'Open the case' }).click();
  await expect(page).toHaveURL(/\/cases\/[0-9a-f-]{36}$/);
  const address = new URL(page.url()).pathname;
  await expect(page.locator('main').getByText(SUMMARY)).toBeVisible();
  await expect(page).toHaveTitle(/^Case\b/); // never the number or the kind
  const caseNo = (await page.locator('main h1').innerText()).trim();
  expect(await page.title()).not.toContain(caseNo);

  await page.getByRole('button', { name: 'Add a note' }).click();
  await field(page, 'Text').fill(NOTE);
  await page.getByRole('button', { name: 'Save' }).click();
  await expect(page.getByRole('list', { name: 'Notes' }).getByText(NOTE)).toBeVisible();

  // Review part e M2: a note in the shape of the system's own entry is refused, with the reason, and the page stays whole.
  await page.getByRole('button', { name: 'Add a note' }).click();
  await field(page, 'Text').fill('{"legalHold":"secret words of the case","reason":"x"}');
  await page.getByRole('button', { name: 'Save' }).click();
  await expect(page.getByRole('dialog').getByText(/an entry the system writes itself/)).toBeVisible();
  await page.getByRole('button', { name: 'Cancel' }).click();
  await page.reload();
  await expect(page.getByRole('list', { name: 'Notes' }).getByRole('listitem')).toHaveCount(1);

  await page.getByRole('button', { name: 'Change the stage' }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Move', exact: true }).click();
  await expect(page.getByText('The stage was changed.')).toBeVisible();
  await expect(page.locator('main [aria-current="step"]')).toHaveText('Investigation');

  await page.getByRole('tab', { name: 'Team and history' }).click();
  await page.getByRole('button', { name: 'Add a team member' }).click();
  await choose(page, 'Person', 'Daud Decider');
  await select(page, 'Role', 'Decider');
  await page.getByRole('dialog').getByRole('button', { name: 'Add', exact: true }).click();
  await expect(page.getByRole('dialog')).toHaveCount(0);

  // The party and a colleague with HR's reading rights see what an unknown address shows, and their lists are empty; the decider is asked for a declaration first.
  for (const other of [party, outsider]) {
    await other.page.goto(address);
    await expect(other.page.getByRole('heading', { name: 'Page not found' })).toBeVisible();
    await expect(other.page.locator('body')).not.toContainText(caseNo);
    await other.page.goto('/cases');
    await expect(other.page.getByRole('heading', { name: 'Cases I work on', level: 1 })).toBeVisible();
    await ready(other.page);
    await expect(other.page.locator('main')).not.toContainText(caseNo);
    noProblems(other.page);
  }
  await decider.page.goto(address);
  await expect(decider.page.getByRole('heading', { name: 'Page not found' })).toBeVisible();
  await decider.page.goto('/cases');
  await expect(decider.page.getByRole('heading', { name: 'Waiting for your declaration' })).toBeVisible();
  await accessible(decider.page, 'case invitation');
  await decider.page.getByRole('button', { name: 'I have no conflict of interest' }).click();
  await decider.page.getByRole('link', { name: caseNo }).click();
  await expect(decider.page.getByText(NOTE)).toBeVisible();

  // The owner proposes; only the named decider decides, in the approvals inbox.
  await page.reload();
  await page.getByRole('button', { name: 'Propose a decision' }).click();
  await select(page, 'Outcome', 'Written warning');
  await select(page, 'Decider', 'Daud Decider');
  await field(page, 'Reasons').fill('Two witnesses agree.');
  await page.getByRole('button', { name: 'Send to the decider' }).click();
  await expect(page.getByRole('dialog')).toHaveCount(0);
  await decider.page.reload();
  await decider.page.locator('main').getByRole('link', { name: /approvals/i }).click();
  await expect(decider.page).toHaveURL(/\/approvals/);
  await decider.page.locator('main').getByRole('button', { name: new RegExp(`^Open .*${caseNo}`) }).click();
  await decider.page.getByRole('group', { name: 'Your decision' }).getByRole('button', { name: 'Approve' }).click();
  await decider.page.getByRole('dialog').getByRole('button', { name: 'Approve' }).click();
  await expect(decider.page.getByRole('dialog', { name: /Approve/ })).toHaveCount(0);

  await page.reload();
  await expect(page.locator('main').getByText('Decided', { exact: true }).first()).toBeVisible();
  await accessible(page, 'case page en');
  await shot(page, 'case-page-en-1280');
  await page.getByRole('tab', { name: 'Safekeeping and export' }).click();
  await page.getByRole('button', { name: 'Check now' }).click();
  await expect(page.getByText('The notes are intact')).toBeVisible();
  await page.goto('/cases');
  await expect(page.getByRole('link', { name: caseNo })).toBeVisible();
  await shot(page, 'cases-en-1280');

  // Nothing of the case stays in the browser's storage.
  const kept = await page.evaluate(() => JSON.stringify([{ ...localStorage }, { ...sessionStorage }]));
  for (const secret of [caseNo, SUMMARY, NOTE]) expect(kept).not.toContain(secret);
  noProblems(page);
  noProblems(decider.page);

  const context = await browser.newContext({ viewport: { width: 1280, height: 900 } });
  await display(context, { language: 'ur' });
  const p = await openPage(context);
  await p.goto('/sign-in');
  await p.locator('input[name="username"]').fill(opener.username);
  await p.locator('input[name="password"]').fill(PASSWORD);
  await p.locator('button[type="submit"]').click();
  await expect(p.locator('.erp-shell main h1')).toBeVisible();
  for (const [name, path] of [['cases', '/cases'], ['case', address], ['case-types', '/people/case-types'], ['case-type-new', '/people/case-types/new'], ['my-cases', '/me/cases']] as const) {
    for (const width of [360, 1280] as const) {
      await p.setViewportSize({ width, height: 900 });
      await p.goto(path);
      await expect(p.locator('main h1')).toBeVisible();
      await ready(p);
      if (path === address) await expect(p.getByText(NOTE)).toBeVisible();
      expect(await p.evaluate(() => document.documentElement.dir)).toBe('rtl');
      await fitsWidth(p).catch((e: Error) => { throw new Error(`${name} ur ${width}: ${e.message}`); });
      await accessible(p, `${name} ur ${width}`);
      await shot(p, `${name}-ur-${width}`);
    }
  }
  noProblems(p);
  await context.close();
});

test('FR-HRM-ERL-01 a kind of case is set up in the editor and an employee raises a grievance of it', async () => {
  const page = opener.page;
  await page.goto('/me/cases');
  await menu(page).getByRole('link', { name: 'Kinds of case' }).click();
  await expect(page.getByRole('heading', { name: 'Kinds of case', level: 1 })).toBeVisible();
  await ready(page);
  await accessible(page, 'case types en');
  await page.getByRole('link', { name: seed.complaint }).click();
  await expect(page.getByRole('heading', { name: seed.complaint, level: 1 })).toBeVisible();
  await ready(page);
  await accessible(page, 'case type editor en');
  await shot(page, 'case-type-en-1280');
  await page.locator('main').getByText('Employees may raise it themselves').click();
  await page.getByRole('button', { name: 'Save as a new version' }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Save as a new version' }).click();
  await expect(page.getByRole('dialog')).toHaveCount(0);

  const own = party.page;
  await own.goto('/me/cases');
  await expect(own.getByRole('heading', { name: 'Grievances and cases', level: 1 })).toBeVisible();
  await own.getByRole('button', { name: 'Raise a grievance' }).click();
  await select(own, 'Kind of case', seed.complaint);
  await own.getByRole('dialog').getByText('Nobody in particular').click();
  await field(own, 'What happened?').fill('My overtime is entered late every month.');
  await accessible(own, 'raise a grievance');
  await own.getByRole('dialog').getByRole('button', { name: 'Send', exact: true }).click();
  await expect(own.getByRole('dialog')).toHaveCount(0);
  await expect(own.locator('main').getByText(seed.complaint)).toBeVisible();
  await accessible(own, 'my cases en');
  await shot(own, 'my-cases-en-1280');

  // The intake officer the kind names is asked for a declaration before the grievance opens to them.
  await page.goto('/cases');
  await page.getByRole('button', { name: 'I have no conflict of interest' }).click();
  await expect(page.getByRole('heading', { name: 'Waiting for your declaration' })).toHaveCount(0);
  noProblems(party.page);
  noProblems(page);
});

test('FR-HRM-ERL-03 a signed-in person reports without a name: no cookie, no session call, nothing kept, and the answer is read with the code', async ({ browser }) => {
  // The party's browser holds a live session of the application; the report page opened in it must not touch it.
  const page = await openPage(party.context);
  const calls: Request[] = [];
  page.on('request', (r) => calls.push(r));
  // The headers as they left the browser, cancelled calls included. Not `Request.allHeaders()`: it has no time limit and never answers for a call the page was left during.
  const network = await party.context.newCDPSession(page);
  const addresses = new Map<string, string>();
  const sent: { id: string; names: string[] }[] = [];
  network.on('Network.requestWillBeSent', (e) => addresses.set(e.requestId, e.request.url));
  network.on('Network.requestWillBeSentExtraInfo', (e) => sent.push({ id: e.requestId, names: Object.keys(e.headers).map((name) => name.toLowerCase()) }));
  await network.send('Network.enable');
  try {
    await page.goto('/report');
    await expect(page.getByRole('heading', { name: 'Report a concern', level: 1 })).toBeVisible();
    await expect(page.getByText('This page is not available.')).toBeVisible();
    for (const [key, value] of REPORT_SETTINGS) await server.setting(key, value);
    const answer = await page.reload();
    expect(answer!.headers()['x-robots-tag']).toContain('noindex');
    expect(answer!.headers()['cache-control']).toContain('no-store');
    await expect(page.getByText('TEST notice: your report goes to the case team.')).toBeVisible();
    await accessible(page, 'report page en');
    await expect(page.getByText('stay on this page until your code appears')).toBeVisible();
    await shot(page, 'report-en-1280');
    await page.getByText(seed.complaint).click();
    await field(page, 'What happened?').fill(REPORT);
    // Review part e M1: a look at the other tab takes nothing away.
    await page.getByRole('tab', { name: 'Follow up with my code' }).click();
    await page.getByRole('tab', { name: 'Make a report' }).click();
    await expect(field(page, 'What happened?')).toHaveValue(REPORT);
    await advance([page], 5_000); // a form sent within three seconds is refused as a machine's
    await page.getByRole('button', { name: 'Send the report' }).click();
    await expect(page.getByRole('heading', { name: 'Write this code down now' })).toBeVisible();
    const code = (await page.locator('output').innerText()).trim();
    expect(code.length).toBeGreaterThan(20);
    await expect(page.getByRole('tab')).toHaveCount(0); // the code is alone on the page until it is written down
    await page.getByRole('button', { name: 'اردو' }).click();
    await expect(page.locator('html')).toHaveAttribute('dir', 'rtl');
    await expect(page.locator('output')).toHaveText(code);
    await page.getByRole('button', { name: 'English' }).click();
    await expect(page.getByRole('heading', { name: 'Write this code down now' })).toBeVisible();
    await accessible(page, 'report code en');
    await shot(page, 'report-code-en-1280');
    await page.getByText('I have written the code down').click();
    await page.getByRole('button', { name: 'Clear this page' }).click();
    await expect(page.locator('body')).not.toContainText(code);

    // A full stop copied from a notice, or anything else after the address, opens the same page and never the application (review part e L2).
    for (const near of ['/report.', '/report/x', '/report%20']) {
      await page.goto(near);
      await expect(page.getByRole('heading', { name: 'Report a concern', level: 1 })).toBeVisible();
      await expect(page.getByText('TEST notice: your report goes to the case team.')).toBeVisible();
    }

    // What left the browser: this page's own files and the public calls, without the session; the code only ever in a body.
    const api = calls.filter((r) => new URL(r.url()).pathname.startsWith('/api/'));
    expect(api.length).toBeGreaterThan(1);
    for (const r of calls) expect(r.url()).not.toContain(code);
    const left = sent.map((s) => addresses.get(s.id));
    for (const r of api) expect(left, 'the record of what left the browser holds every call').toContain(r.url());
    for (const s of sent) {
      expect(s.names, addresses.get(s.id)).toContain('user-agent'); // the record is of real headers
      expect(s.names, addresses.get(s.id)).not.toContain('cookie');
      expect(s.names, addresses.get(s.id)).not.toContain('authorization');
    }
    for (const r of api) expect(new URL(r.url()).pathname).toMatch(/^\/api\/public\/relations(\/|$)/);

    // The team sees the report as anybody's, takes it up and writes back.
    const team = opener.page;
    await team.goto('/cases');
    const waiting = team.getByRole('region', { name: 'Waiting for your declaration' }).getByRole('listitem');
    await expect(waiting).toHaveCount(1);
    const reportNo = (await waiting.locator('strong').innerText()).trim();
    await team.getByRole('button', { name: 'I have no conflict of interest' }).click();
    await team.getByRole('link', { name: reportNo }).click();
    await expect(team.locator('main').getByText(REPORT)).toBeVisible();
    await expect(team.locator('main')).not.toContainText('Pervez');
    await accessible(team, 'anonymous case en');
    await team.getByRole('button', { name: 'Write to the reporter' }).click();
    await field(team, 'Message').fill('Which gate do you mean?');
    await team.getByRole('dialog').getByRole('button', { name: 'Send', exact: true }).click();
    await expect(team.getByRole('dialog')).toHaveCount(0);

    // Another device, in Urdu, on a phone: a browser that never held a session, and still holds nothing afterwards.
    const context = await browser.newContext({ viewport: { width: 360, height: 800 }, locale: 'ur-PK' });
    const phone = await openPage(context);
    await phone.goto('/report');
    await expect(phone.getByText('TEST نوٹس: آپ کی رپورٹ ٹیم کو جاتی ہے۔')).toBeVisible();
    expect(await phone.evaluate(() => document.documentElement.dir)).toBe('rtl');
    await fitsWidth(phone);
    await accessible(phone, 'report page ur');
    await shot(phone, 'report-ur-360');
    await phone.getByRole('tab').nth(1).click();
    await phone.locator('input[type="text"]').last().fill(code);
    await phone.locator('button[type="submit"]').click();
    await expect(phone.getByText('Which gate do you mean?')).toBeVisible();
    await expect(phone.getByText(REPORT)).toHaveCount(0); // the page never repeats the report itself to whoever holds the code
    await fitsWidth(phone);
    await accessible(phone, 'report follow-up ur');
    await shot(phone, 'report-follow-ur-360');
    expect(await phone.evaluate(async () => [localStorage.length, sessionStorage.length, document.cookie, (await indexedDB.databases()).length, (await caches.keys()).length])).toEqual([0, 0, '', 0, 0]);
    expect(await context.cookies()).toEqual([]);
    noProblems(phone);
    await context.close();
    noProblems(page);
    noProblems(team);
  } finally {
    for (const [key] of REPORT_SETTINGS) await server.clearSetting(key);
    await page.close();
  }
});
