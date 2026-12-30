// Helpers of the browser tests (slices S1.12a, S1.12b): the control server (test clock, e-mailed links and codes, settings;
// S1.12b: roles, companies, licence, notifications), the
// shared clock of server and browsers, accessibility checks (axe: no serious or critical violation), screenshots, and
// a guard that fails a test on any content-security-policy violation or script error.
import AxeBuilder from '@axe-core/playwright';
import { expect, type Browser, type BrowserContext, type Locator, type Page } from '@playwright/test';

const control = process.env.E2E_CONTROL_URL ?? 'http://127.0.0.1:0';

async function call<T>(method: string, path: string, body?: unknown): Promise<T> {
  const response = await fetch(control + path, { method, headers: body === undefined ? {} : { 'Content-Type': 'application/json' }, body: body === undefined ? null : JSON.stringify(body) });
  if (!response.ok) throw new Error(`control ${method} ${path}: ${response.status} ${await response.text()}`);
  return (response.status === 204 ? undefined : await response.json()) as T;
}

export interface NotificationSeed {
  eventCode: string;
  title: string;
  body: string;
  link?: string | null;
  group: string;
}

export const server = {
  now: async () => (await call<{ now: number }>('GET', '/clock')).now,
  /** S1.17b: the customer of the scenarios as the console's customer list shows it. */
  customer: () => call<{ code: string; name: string }>('GET', '/customer'),
  /** An invited person holding the business user role for all companies (S1.12b). */
  newUser: (options: { displayName?: string; language?: 'en' | 'ur' } = {}) =>
    call<{ userId: string; username: string; email: string }>('POST', '/users', options),
  /** A role with exactly these permissions for the person, for all companies or the named company codes (S1.12b). */
  role: (username: string, permissions: string[], companies?: string[], removeBaseline = false, baselineRole?: string) =>
    call<undefined>('POST', '/roles', { username, permissions, companies: companies ?? null, removeBaseline, baselineRole: baselineRole ?? null }),
  company: (code: string, en: string, ur: string) => call<{ id: string }>('POST', '/companies', { code, en, ur }),
  /** S1.14a: reference rows the country pack will install (S1.23): the US dollar and a bank `TESTBANK`. */
  reference: () => call<undefined>('POST', '/reference', {}),
  /** Changes the licence in force; answers the claims before, for `restoreClaims` (S1.12b). */
  licence: (change: { daysAfterEnd?: number | null; features?: string[]; addons?: string[]; companiesLimit?: number; usersLimit?: number }) =>
    call<{ claims: string }>('POST', '/licence', { setEnd: 'daysAfterEnd' in change, daysAfterEnd: change.daysAfterEnd ?? null, features: change.features ?? null, addons: change.addons ?? null, companiesLimit: change.companiesLimit ?? null, usersLimit: change.usersLimit ?? null }),
  /** S1.74d3: runs the jobs that wait, as the worker would. */
  runJobs: () => call<undefined>('POST', '/jobs/run', {}),
  restoreClaims: (claims: string) => call<undefined>('POST', '/licence/claims', { claims }),
  notify: (username: string, items: NotificationSeed[]) => call<undefined>('POST', '/notifications', { username, items }),
  mail: (event: string, username: string) => call<Record<string, string>>('GET', `/mail/${event}?username=${encodeURIComponent(username)}`),
  totp: async (secret: string) => (await call<{ code: string }>('GET', `/totp?secret=${encodeURIComponent(secret)}`)).code,
  setting: (key: string, json: string) => call<undefined>('POST', '/settings', { key, json }),
  /** G21 (R-3831): the words on each sheet of a printed page. */
  pdfText: (pdf: Buffer) => call<{ pages: string[] }>('POST', '/pdf/text', { pdf: pdf.toString('base64') }),
  /** S1.12c: `count` branches coded `<prefix>-001`... in a company (default: the customer's first); every 7th inactive. */
  branches: (prefix: string, count: number, company?: string) => call<undefined>('POST', '/branches', { prefix, count, company: company ?? null }),
  /** S1.14b: a reporting hierarchy with a five-level structure (`<prefix>-ROOT`, `-DIVA`, `-DIVB`, `-DEPT`, `-TEAM`) and a unit in no place (`-LOOSE`). */
  orgStructure: (prefix: string, extra = 0) => call<{ hierarchy: string }>('POST', '/org-structure', { prefix, extra }),
  /** S1.12c: the customer's label override of a key in a language (null removes it). */
  label: (key: string, language: 'en' | 'ur', text: string | null) => call<undefined>('POST', '/labels', { key, language, text }),
  /** S1.12d: a route of the test document type: one step decided by the named person, bulk approval allowed or not. */
  route: (approver: string, bulk = true, documentType = 'test.expense') => call<undefined>('POST', '/workflow/route', { documentType, approver, bulk }),
  /** S1.12d: a request of the test module started by the named person; answers its open tasks. */
  request: (requester: string, amount: string, documentType = 'test.expense') =>
    call<{ instanceId: string; taskIds: string[] }>('POST', '/workflow/start', { documentType, requester, amount }),
  /** S1.12d: the named person delegates their approvals to another for a few days. */
  delegate: (from: string, to: string) => call<undefined>('POST', '/delegations', { from, to }),
  /** S1.12d: a customer setting changed by another administrator and held for a second person's approval. */
  heldSetting: (value: number, reason: string) => call<{ key: string; requestId: string }>('POST', '/changes/setting', { value, reason }),
  /** S1.15b: a field rule for every role of the named person: access `hidden`, `masked`, `read_only` or `editable` for a field (a custom field is `custom.<key>`); the field matrix of S1.13b does the same by screen. */
  fieldAccess: (username: string, resource: string, field: string, access: 'hidden' | 'masked' | 'read_only' | 'editable') => call<undefined>('POST', '/field-policy', { username, resource, field, access }),
  /** Removes the customer-level value of a setting (restores the inherited or standard value); for `finally` blocks. */
  clearSetting: (key: string) => call<undefined>('DELETE', `/settings?key=${encodeURIComponent(key)}`),
  settingValue: async (key: string) => (await call<{ value: string | null }>('GET', `/settings/value?key=${encodeURIComponent(key)}`)).value,
  /** S1.30b: attendance of the named person (own employment, an open exception, a waiting correction and duty request) and three colleagues with a shift today. */
  attendanceSeed: (username: string) => call<{ company: string; unit: string; me: string; meNo: string; punchedNo: string; exception: string; correction: string; duty: string; shiftCode: string; today: string }>('POST', '/attendance/seed', { username }),
  /** S1.33a: the named person as line manager of four reports with leave types, policies, grants, two approved and one waiting request next week (a holiday on Thursday). */
  leaveSeed: (username: string) => call<{ company: string; unit: string; me: string; reports: string[]; annual: string; sick: string; waiting: string; monday: string }>('POST', '/leave/seed', { username }),
  /** S1.38c: a pay group, an open pay period and a regular run of it already calculated, with no employees (the stages are on show, not the arithmetic). */
  /** S1.64a: a location of the customer's company for an attendance site; answers its code. */
  sitesSeed: () => call<{ company: string; location: string }>('POST', '/sites/seed', {}),
  /** S1.64c: an active site with a circular boundary, an employee and today's phone punch judged outside it with its evidence (map cell, no position) and open exception. */
  locationSeed: () => call<{ company: string; employeeNo: string; site: string }>('POST', '/location/seed', {}),
  /** S1.72e: every named person becomes an employee of the customer's company; the opener (who may set up case types) makes a disciplinary kind and a complaint the public report page offers. */
  casesSeed: (opener: string, usernames: string[]) => call<{ numbers: Record<string, string>; discipline: string; complaint: string }>('POST', '/cases/seed', { opener, usernames }),
  /** S1.89b: the named person as a current employee, and a leaver (400 days ago) with a contact row; `contacts` counts the rows a person still has. */
  candidateSeed: () => call<{ id: string; name: string; email: string }>('POST', '/candidate/seed', {}),
  candidate: (id: string) => call<{ firstName: string; email: string; erased: boolean; applications: string | null }>('GET', `/candidate?id=${id}`),
  privacySeed: (username: string) => call<{ name: string; number: string; leaver: string; leaverId: string }>('POST', '/privacy/seed', { username }),
  contacts: async (person: string) => (await call<{ count: number }>('GET', `/privacy/contacts?person=${person}`)).count,
  /** S1.95: an open internal job in the company of the named employee (after `privacySeed`), a work e-mail address for them and the privacy notice in force (clear `hrm.rec.privacy_notice_version` afterwards). */
  /** G15: an accepted and countersigned offer with pay, and a structure that takes it; `staff` works here already. */
  offerSeed: () => call<{ offer: string; name: string; structure: string; title: string; job: string; second: string; component: string; staff: string; staffNo: string }>('POST', '/offer/seed', {}),
  internalJob: (username: string) => call<{ title: string; id: string }>('POST', '/internal-jobs/seed', { username }),
  /** S1.100: for the named employee (after `privacySeed`) a sealed bank account and an active loan; and a candidate with consents, one withdrawn. */
  lastFunctionsSeed: (username: string) => call<{ loan: string; loanNo: string; candidate: string; bank: string; iban: string; number: string }>('POST', '/last-functions/seed', { username }),
  payrollSeed: (foreign = false, kind?: 'early_salary') => call<{ company: string; group: string; period: string; run: string }>('POST', `/payroll/seed?foreign=${foreign}${kind ? `&kind=${kind}` : ''}`, {}),
  /** S1.86: a monthly pay group with this month's open period and one employee in it, without a salary; `worker` runs what the screens queued (the host runs no worker). */
  /** G30: the employee under the line manager, in probation with a review form named by the policy, and leaving with an exit form on the offboarding checklist. */
  reviewFormSeed: (manager: string, employee: string) => call<{ number: string; form: string; exitForm: string }>('POST', '/review-form/seed', { manager, employee }),
  /** G24: the person has left and may still sign in for that many days, to their own settlement, payslips and certificates. */
  leaverLimit: (username: string, days: number) => call<{ last: string }>('POST', '/leaver/limit', { username, days }),
  salarySeed: () => call<{ employment: string; name: string; group: string; start: string; today: string }>('POST', '/salary/seed', {}),
  /** G23: a locked run whose bank file was sent: one payment made, one refused by the bank, one without an answer. */
  paymentsSeed: () => call<{ run: string; batch: string; batchNo: string; numbers: string[]; today: string }>('POST', '/payments/seed', {}),
  worker: () => call<undefined>('POST', '/worker/pass', {}),
  /** S1.17a: a platform user of the role with a one-time activation link on the console host (`/activate?token=...`). */
  platformInvite: (role: string, displayName?: string) => call<{ email: string; link: string }>('POST', '/platform/invite', { role, displayName: displayName ?? null }),
  facts: (username: string) => call<{ liveSessions: number; reusedSessions: number; trustedDevices: number }>('GET', `/facts?username=${encodeURIComponent(username)}`),
};

export const PASSWORD = 'Brave-Lantern-42';
export const NEW_PASSWORD = 'Quiet-River-58';

const clocked = new WeakSet<BrowserContext>();

/** A page whose clock follows the server's test clock; CSP violations and script errors fail the test. */
export async function openPage(context: BrowserContext): Promise<Page> {
  // The clock belongs to the browser context (all its tabs): installed once, at the server's time.
  if (!clocked.has(context)) {
    await context.clock.install({ time: await server.now() });
    clocked.add(context);
  }
  const page = await context.newPage();
  const problems: string[] = [];
  page.on('console', (m) => { if (m.type() === 'error' && /Content.Security.Policy|Refused to/i.test(m.text())) problems.push(m.text()); });
  page.on('pageerror', (e) => problems.push(e.message));
  (page as Page & { problems: string[] }).problems = problems;
  return page;
}

export function noProblems(page: Page): void {
  expect((page as Page & { problems?: string[] }).problems ?? []).toEqual([]);
}

/**
 * Moves the server's clock and every given page's clock forward together, in steps of at most 30 seconds, so the two
 * never drift apart by more than a step (a refresh a page makes during a step reaches the server at that step's time).
 */
export async function advance(pages: Page[], ms: number): Promise<void> {
  for (let left = ms; left > 0; left -= 30_000) {
    const step = Math.min(30_000, left);
    await call('POST', '/clock/advance', { milliseconds: step });
    for (const context of new Set(pages.map((p) => p.context()))) await context.clock.runFor(step); // once per context
    for (const page of pages) await page.waitForLoadState('networkidle').catch(() => undefined);
  }
}

/** The next authenticator code: moves both clocks past the step just used, then asks the server. */
export async function nextCode(pages: Page[], secret: string): Promise<string> {
  await advance(pages, 31_000);
  return server.totp(secret);
}

/** No accessibility violation of serious or critical level (Q20: axe-core, development only). */
export async function accessible(page: Page, label: string): Promise<void> {
  // R-318: wait until no finite animation or transition is running. Controls fade their background (`--motion-fast`) when they
  // become enabled or the pointer rests on them; axe reads the colour it finds at that moment, so a scan in the middle of the
  // fade measured a blend of two colours and reported a contrast finding that vanished on the next run. The condition is
  // read from the page (Web Animations API), not slept for; timed animations (toasts, the busy spinner) are not waited for.
  await expect.poll(() => page.evaluate(() => document.getAnimations().filter((a) => {
    // Only transitions (a control's colour fade): a toast's timed fade-out is an animation that runs for seconds and changes nothing a scan measures.
    return a instanceof CSSTransition && a.playState === 'running';
  }).length), { message: `${label}: animations did not settle`, timeout: 10_000 }).toBe(0);
  // React Aria's live announcer keeps its last screen-reader notes for a few seconds; a note that named a button of the
  // previous screen points at an id that no longer exists. It is invisible and transient, so it is left out of the check.
  const result = await new AxeBuilder({ page }).withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'wcag22aa']).exclude('[data-live-announcer]').analyze();
  const bad = result.violations.filter((v) => v.impact === 'serious' || v.impact === 'critical');
  expect(bad.map((v) => `${label}: ${v.id} (${v.impact}) ${v.nodes.map((n) => `${n.target.join(' ')} ${n.html.slice(0, 300)}`).join(', ')}`)).toEqual([]);
}

export async function shot(page: Page, name: string): Promise<void> {
  // No caret hiding or animation stopping: both inject an inline style, which the content security policy blocks.
  await page.screenshot({ path: `test-results/screenshots/${name}.png`, fullPage: true, animations: 'allow', caret: 'initial' });
}

/** The page fits the width: no sideways scrolling (spec 13 NFR-11). */
export async function fitsWidth(page: Page): Promise<void> {
  const overflow = await page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth);
  if (overflow > 0) {
    // Name the elements whose removal makes the page fit, so a failure says which one pushes the page out.
    const wide = await page.evaluate(() => {
      const found: string[] = [];
      for (const e of document.querySelectorAll('body *')) {
        const element = e as HTMLElement;
        const before = element.style.display;
        element.style.display = 'none';
        const fits = document.documentElement.scrollWidth <= window.innerWidth;
        element.style.display = before;
        if (fits) found.push(`${e.tagName.toLowerCase()}.${String(e.className).slice(0, 50)}<${(e.parentElement?.tagName ?? '').toLowerCase()}.${String(e.parentElement?.className ?? '').slice(0, 50)}`);
        if (found.length >= 6) break;
      }
      return found;
    });
    expect(`${overflow}px too wide: ${wide.join(' | ')}`).toBe('fits');
  }
  expect(overflow).toBeLessThanOrEqual(0);
}

/** Display choices for the next page load: language, theme, density (kept in the browser, like a person's choice). */
export async function display(context: BrowserContext, choice: { language?: 'en' | 'ur'; theme?: string; pseudo?: boolean }): Promise<void> {
  await context.addInitScript((c) => {
    window.localStorage.setItem('erp.display', JSON.stringify({ language: c.language ?? 'en', theme: c.theme ?? 'system', density: 'standard' }));
    if (c.pseudo) window.localStorage.setItem('erp.test.pseudo', '1');
    else window.localStorage.removeItem('erp.test.pseudo');
  }, choice);
}

/** A form field by its visible label; a required field's label ends with the "*" marker (hidden from screen readers). */
export function field(page: Page, label: string): Locator {
  return page.getByLabel(new RegExp(`^${label.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')}\\s*\\*?$`));
}

// Shared by the shell (S1.12b) and screen (S1.12c) scenarios: a fresh person on the home page, the menu, sign-out.
export interface Person { username: string; page: Page; context: BrowserContext }

export async function freshContext(browser: Browser, language: 'en' | 'ur' = 'en', theme = 'system', width = 1280): Promise<BrowserContext> {
  const context = await browser.newContext({ viewport: { width, height: 900 } });
  await display(context, { language, theme });
  return context;
}

/** Passes the "protect your account" reminder when a customer setting asks for a second step later. */
export async function landHome(page: Page, heading = 'Waiting for you'): Promise<void> {
  const home = page.getByRole('heading', { name: heading, level: 1 });
  const reminder = page.getByRole('heading', { name: 'Protect your account' });
  await expect(home.or(reminder)).toBeVisible();
  if (await reminder.isVisible()) await page.getByRole('button', { name: 'Remind me later' }).click();
  await expect(home).toBeVisible();
}

/** A new person, activated from the e-mailed link (a fresh sign-in), on the home page. */
export async function person(browser: Browser, options: { permissions?: string[]; companies?: string[]; removeBaseline?: boolean; baselineRole?: string; displayName?: string; language?: 'en' | 'ur'; homeHeading?: string; context?: BrowserContext } = {}): Promise<Person> {
  const user = await server.newUser({ displayName: options.displayName, language: options.language });
  if (options.permissions) await server.role(user.username, options.permissions, options.companies, options.removeBaseline, options.baselineRole);
  const context = options.context ?? await freshContext(browser);
  const page = await openPage(context);
  const { link } = await server.mail('identity.invitation', user.username);
  await page.goto(link!);
  await field(page, 'New password').fill(PASSWORD);
  await field(page, 'Repeat the new password').fill(PASSWORD);
  await page.getByRole('button', { name: 'Activate account' }).click();
  await landHome(page, options.homeHeading);
  return { username: user.username, page, context };
}

export function menu(page: Page) {
  return page.getByRole('navigation', { name: 'Main menu' });
}

export async function menuEntries(page: Page): Promise<string[]> {
  return (await menu(page).getByRole('link').allInnerTexts()).map((t) => t.trim());
}

export async function mainText(page: Page): Promise<string> {
  return (await page.locator('main').innerText()).replace(/\s+/g, ' ').trim();
}

export async function signOut(page: Page): Promise<void> {
  await page.getByRole('button', { name: /^Account menu of / }).click();
  await page.getByRole('button', { name: 'Sign out' }).click();
  await expect(page.getByText('You are signed out.')).toBeVisible();
}
