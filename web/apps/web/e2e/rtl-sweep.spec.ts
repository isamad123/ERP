// Right-to-left and pseudo-locale sweep of every menu screen (slice S1.19b items 5 and 8; FR-UX-I18-08, FR-UX-I18-13, FR-KRN-LOC-01,
// NFR-12, NFR-13): real API host, real access engine and real PostgreSQL. A person holding every permission the menu declares visits each
// screen in the pseudo-locale (no text outside the catalogues) and in Urdu at 360, 768 and 1280 pixels (right-to-left, no horizontal
// overflow, no clipped button, no raw message key, directional icons mirrored and the others not, focus order follows reading order).
import { readdirSync, readFileSync, statSync } from 'node:fs';
import { join } from 'node:path';
import { expect, test, type Browser, type Page } from '@playwright/test';
import { display, field, landHome, openPage, PASSWORD, server, shot } from './support';

test.afterAll(async () => { await server.clearSetting('hrm.att.timesheets_enabled'); });
test.describe.configure({ mode: 'serial', timeout: 900_000 }); // the sweep visits every menu entry six times and took 9 to 10 minutes of the 10 once the helpdesk screens joined the menu (S1.72c); the shard has 30

/** Every permission the screen declarations (the server's menu manifests, S1.78b) and home tiles (the web module files) name. */
function declaredPermissions(): string[] {
  const root = join(process.cwd(), 'src', 'modules');
  const found = new Set<string>();
  const walk = (dir: string): void => {
    for (const name of readdirSync(dir)) {
      const path = join(dir, name);
      if (statSync(path).isDirectory()) walk(path);
      else if (/^[a-z-]+\.ts$/.test(name) && dir === root) {
        for (const m of readFileSync(path, 'utf8').matchAll(/permission: '([a-z_.]+)'/g)) found.add(m[1]!);
      }
    }
  };
  walk(root);
  const repo = join(process.cwd(), '..', '..', '..');
  for (const manifest of ['src/Platform/Erp.Kernel.Infrastructure', 'src/Modules/Hrm/Erp.Hrm.Infrastructure']) {
    const { screens } = JSON.parse(readFileSync(join(repo, manifest, 'Access', 'menu.json'), 'utf8')) as { screens: { permission?: string }[] };
    for (const screen of screens) if (screen.permission) found.add(screen.permission);
  }
  return [...found];
}


/**
 * English texts the server supplies in the person's language (server catalogues, option lists, roles, approval routes, templates, labels):
 * the pseudo-locale only transforms the web catalogues, and the completeness gate (S1.19a) covers these in Urdu.
 */
function servedTexts(): string[] {
  const out = new Set<string>();
  const repo = join(process.cwd(), '..', '..', '..');
  const collect = (value: unknown, key: string, any: boolean): void => {
    if (typeof value === 'string') { if (any || ['en', 'name', 'label', 'title', 'description', 'text', 'display'].includes(key)) out.add(value.trim()); }
    else if (Array.isArray(value)) value.forEach((v) => collect(v, key, any));
    else if (value && typeof value === 'object') Object.entries(value).forEach(([k, v]) => collect(v, k, any));
  };
  const walk = (dir: string): void => {
    for (const name of readdirSync(dir)) {
      if (['node_modules', 'bin', 'obj', '.git', 'dist'].includes(name)) continue;
      const path = join(dir, name);
      if (statSync(path).isDirectory()) { walk(path); continue; }
      if (!name.endsWith('.json')) continue;
      const served = /[\\/]Localization[\\/][^\\/]*\.en\.json$/.test(path);
      const config = /[\\/]Access[\\/][^\\/]*\.json$/.test(path) || /[\\/]Settings[\\/]/.test(path) || /[\\/]generated[\\/]metadata[\\/]/.test(path) || /[\\/]packs[\\/]/.test(path);
      if (!served && !config && !path.includes(`${join(repo, 'src')}`)) continue;
      try { collect(JSON.parse(readFileSync(path, 'utf8')), '', served); } catch { /* not a catalogue */ }
    }
  };
  for (const folder of ['src', 'packs', 'web/generated']) { try { walk(join(repo, folder)); } catch { /* absent */ } }
  return [...out].filter((t) => t.length > 1);
}

async function signIn(page: Page, username: string): Promise<void> {
  await page.goto('/sign-in');
  await page.locator('input[name="username"]').fill(username);
  await page.locator('input[name="password"]').fill(PASSWORD);
  await page.locator('button[type="submit"]').click();
  await expect(page).not.toHaveURL(/\/sign-in(\?|$)/);
  if (page.url().includes('/sign-in/reminder')) await page.locator('main button').last().click();
  await expect(page.locator('.erp-shell main h1')).toBeVisible();
}

async function settle(page: Page): Promise<void> {
  await expect(page.locator('main h1').first()).toBeVisible();
  await expect(page.locator('main [aria-busy="true"]')).toHaveCount(0);
}

const PLAIN = `(served) => {
  const allowed = new Set(served);
  // Data is not text of the product: names, codes and values come from the customer.
  const data = '.erp-topbar-company, .erp-topbar-company-name, .erp-topbar-user-name, .erp-code, td, [data-customer-data], .erp-date-input, [role="listbox"], [role="option"], [role="grid"], [role="gridcell"], .react-aria-VisuallyHidden, .erp-visually-hidden';
  // Technical identifiers (keys, codes, column names) and formatted dates are not translated text.
  // React Aria's own strings follow the locale (Urdu in Urdu, English in the pseudo-locale), weekday and month names come from the formatter,
  // and the test customer's names are data.
  const library = /^(Breadcrumbs|(day|month|year|hour|minute|second|AM\\/PM|era), ?|Selected Date.*|Mon|Tue|Wed|Thu|Fri|Sat|Sun|Customer [0-9A-F]{7}|Browser test .*|ERP|Expense claim|Guarded document|Payroll change)$/;
  const identifier = /^[A-Za-z0-9_.:\\/-]+(, ?[A-Za-z0-9_.:\\/-]+)*$/;
  const technical = (text) => allowed.has(text) || library.test(text) || text.includes('@') || (identifier.test(text) && /[_.:\\/,]|[a-z][A-Z]/.test(text)) || /^[a-z][a-z0-9_.-]*$/.test(text) || /\\b(19|20)\\d\\d\\b/.test(text);
  const found = [];
  const walker = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
  for (let node = walker.nextNode(); node; node = walker.nextNode()) {
    const text = (node.textContent || '').trim();
    const parent = node.parentElement;
    if (!parent || parent.closest(data) || parent.closest('script,style,noscript')) continue;
    if (/\\p{L}/u.test(text) && !technical(text) && !text.includes('⟦') && !text.includes('⟧')) found.push(text);
  }
  const labels = [...document.querySelectorAll('[aria-label],[placeholder],[title]')]
    .filter((el) => !el.closest('td'))
    .flatMap((el) => ['aria-label', 'placeholder', 'title'].map((a) => el.getAttribute(a) || ''))
    .filter((t) => /\\p{L}/u.test(t) && !technical(t.trim()) && !t.includes('⟦'));
  return [...found, ...labels];
}`;

const FINDINGS = `() => {
  const problems = [];
  const root = document.documentElement;
  if (root.dir !== 'rtl') problems.push('page is not right to left');
  const overflow = root.scrollWidth - window.innerWidth;
  if (overflow > 0) problems.push('horizontal overflow of ' + overflow + ' px');
  // A button or label whose text is cut off: a single-line box that hides overflow and is narrower than its text.
  for (const el of document.querySelectorAll('button, [role="tab"], label, .erp-badge, th, a.erp-button')) {
    const style = getComputedStyle(el);
    if (el.clientWidth === 0 || style.display === 'none') continue;
    const cuts = style.overflowX === 'hidden' || style.textOverflow === 'ellipsis';
    if (cuts && el.scrollWidth > el.clientWidth + 1 && !el.hasAttribute('title')) {
      problems.push('clipped ' + el.tagName.toLowerCase() + ': ' + (el.textContent || '').trim().slice(0, 40));
    }
  }
  // A message key that reached the screen untranslated (dotted lower-case identifier standing alone).
  const walker = document.createTreeWalker(document.querySelector('main') || document.body, NodeFilter.SHOW_TEXT);
  for (let node = walker.nextNode(); node; node = walker.nextNode()) {
    const text = (node.textContent || '').trim();
    if (/^[a-z][a-z0-9]*(\\.[a-zA-Z0-9_]+){2,}$/.test(text) && !/^pack\\.country\\./.test(text) && !node.parentElement.closest('td, .erp-code')) problems.push('raw key: ' + text);
  }
  // Directional icons mirror, the others do not (lucide names the icon in a class).
  const directional = /lucide-(chevron-(left|right)|chevrons-(left|right)|arrow-(left|right)|arrow-big-(left|right)|move-(left|right)|undo|redo|corner-down-(left|right)|corner-up-(left|right)|step-(back|forward)|skip-(back|forward)|panel-(left|right)(-close|-open)?|log-(in|out)|indent|outdent|reply|forward|send|list-(start|end))(?=\\s|$)/;
  for (const svg of document.querySelectorAll('svg')) {
    if (svg.getClientRects().length === 0) continue; // not shown (the side menu at phone width)
    const names = svg.getAttribute('class') || '';
    const mirrored = !!svg.closest('.erp-mirror') && getComputedStyle(svg.closest('.erp-mirror')).transform !== 'none';
    const match = directional.exec(names);
    if (match && !mirrored) problems.push('directional icon not mirrored: ' + match[0]);
    if (!match && mirrored && /lucide-/.test(names)) problems.push('non-directional icon mirrored: ' + names);
  }
  return problems;
}`;

/** Focus moves with the reading order: along one line the next stop lies to the left of the last. */
async function focusFollowsReading(page: Page): Promise<string[]> {
  await page.evaluate(() => (document.activeElement as HTMLElement | null)?.blur());
  await page.locator('main h1').first().evaluate((h) => { (h as HTMLElement).tabIndex = -1; (h as HTMLElement).focus(); });
  const stops: { x: number; y: number; name: string }[] = [];
  for (let i = 0; i < 10; i += 1) {
    await page.keyboard.press('Tab');
    const box = await page.evaluate(() => {
      const el = document.activeElement as HTMLElement | null;
      if (!el || el === document.body) return null;
      const r = el.getBoundingClientRect();
      return { x: r.left + r.width / 2, y: r.top + r.height / 2, name: (el.getAttribute('aria-label') ?? el.textContent ?? '').trim().slice(0, 30), inMain: !!el.closest('main') && !el.closest('.erp-date-input') };
    });
    if (box?.inMain) stops.push(box);
  }
  const problems: string[] = [];
  for (let i = 1; i < stops.length; i += 1) {
    const a = stops[i - 1]!;
    const b = stops[i]!;
    if (Math.abs(a.y - b.y) < 8 && b.x > a.x + 2) problems.push(`focus goes right after "${a.name}" to "${b.name}"`);
  }
  return problems;
}

/**
 * The person and the menu the sweep visits: made once and shared by the four sweep tests below, so each pass has a time limit of its own
 * (the menu grows with every screen slice; one test of all four passes reached its limit, 2026-12-21). Each test makes it when run alone.
 */
let sweep: { username: string; hrefs: string[]; served: string[] } | null = null;
async function sweepSetup(browser: Browser): Promise<{ username: string; hrefs: string[]; served: string[] }> {
  if (sweep) return sweep;
  await server.setting('hrm.att.timesheets_enabled', 'true'); // a menu entry that follows a setting is swept too (S1.90)
  const user = await server.newUser({ displayName: 'Sweep Person' });
  await server.role(user.username, declaredPermissions());

  // The menu: every entry's address, read once in English.
  const english = await browser.newContext({ viewport: { width: 1280, height: 900 } });
  await display(english, { language: 'en' });
  const first = await openPage(english);
  const { link } = await server.mail('identity.invitation', user.username);
  await first.goto(link!);
  await field(first, 'New password').fill(PASSWORD);
  await field(first, 'Repeat the new password').fill(PASSWORD);
  await first.getByRole('button', { name: 'Activate account' }).click();
  await landHome(first);
  const hrefs = [...new Set(await first.getByRole('navigation', { name: 'Main menu' }).getByRole('link').evaluateAll((links) => links.map((a) => (a as HTMLAnchorElement).getAttribute('href') ?? '')))].filter((h) => h.startsWith('/'));
  await english.close();
  expect(hrefs.length, 'menu entries found').toBeGreaterThan(20);
  sweep = { username: user.username, hrefs, served: servedTexts() };
  return sweep;
}

test('FR-UX-I18-08 FR-UX-I18-13 every menu screen in the pseudo-locale', async ({ browser }) => {
  const { username, hrefs, served } = await sweepSetup(browser);
  const all: string[] = [];
  // Pseudo-locale: nothing outside the catalogues.
  const pseudo = await browser.newContext({ viewport: { width: 1280, height: 900 } });
  await display(pseudo, { language: 'en', pseudo: true });
  const pseudoPage = await openPage(pseudo);
  await signIn(pseudoPage, username);
  for (const href of hrefs.filter((h) => !['/settings/labels'].includes(h))) { // the label editor lists the shipped texts it overrides
    await pseudoPage.goto(href);
    await settle(pseudoPage);
    const plain = (await pseudoPage.evaluate(`(${PLAIN})(${JSON.stringify(served)})`)) as string[];
    for (const text of plain) all.push(`pseudo ${href}: plain text "${text.slice(0, 60)}"`);
  }
  await pseudo.close();
  expect(all, `${all.length} findings`).toEqual([]);
});

// Urdu at the three widths, one test each.
for (const width of [360, 768, 1280] as const) {
  test(`FR-UX-I18-08 FR-UX-I18-13 every menu screen in Urdu at ${width} pixels`, async ({ browser }) => {
    const { username, hrefs } = await sweepSetup(browser);
    const all: string[] = [];
    const urdu = await browser.newContext({ viewport: { width, height: 900 } });
    await display(urdu, { language: 'ur' });
    const page = await openPage(urdu);
    await signIn(page, username);
    for (const href of hrefs) {
      await page.goto(href);
      await settle(page);
      for (const p of (await page.evaluate(`(${FINDINGS})()`)) as string[]) all.push(`ur ${width} ${href}: ${p}`);
      if (width === 1280) {
        for (const p of await focusFollowsReading(page)) all.push(`ur ${href}: ${p}`);
        await shot(page, `rtl-sweep-ur${href.replace(/[/?=]/g, '_')}`);
      }
    }
    await urdu.close();
    expect(all, `${all.length} findings`).toEqual([]);
  });
}

test('FR-UX-I18-04 an Urdu sentence keeps an employee code, an e-mail address and an amount in the right order', async ({ browser }) => {
  const context = await browser.newContext({ viewport: { width: 1280, height: 900 } });
  await display(context, { language: 'ur' });
  const page = await openPage(context);
  await page.goto('/catalogue');
  const sentence = page.getByTestId('bidi-isolated');
  await expect(sentence).toBeVisible();
  expect(await page.evaluate(() => document.documentElement.dir)).toBe('rtl');
  const measure = async (testId: string) => page.getByTestId(testId).evaluate((p) => {
    const box = (token: string) => {
      const node = p.querySelector(`[data-token="${token}"]`)!.firstChild as Text;
      const text = node.textContent ?? '';
      const at = (i: number) => { const r = document.createRange(); r.setStart(node, i); r.setEnd(node, i + 1); return r.getBoundingClientRect(); };
      // A token that kept its order reads left to right: its first visible character lies left of its last.
      const firstLetter = text.search(/[A-Za-z0-9]/);
      const lastLetter = text.length - 1 - [...text].reverse().join('').search(/[A-Za-z0-9]/);
      return { x: at(firstLetter).left, ltr: at(firstLetter).left < at(lastLetter).left };
    };
    return { code: box('code'), email: box('email'), amount: box('amount') };
  });
  const isolated = await measure('bidi-isolated');
  // Logical order is code, e-mail, amount; in a right-to-left sentence the first is the rightmost.
  expect(isolated.code.x).toBeGreaterThan(isolated.email.x);
  expect(isolated.email.x).toBeGreaterThan(isolated.amount.x);
  expect(isolated.code.ltr, 'code reads left to right').toBe(true);
  expect(isolated.email.ltr, 'e-mail reads left to right').toBe(true);
  expect(isolated.amount.ltr, 'amount digits read left to right').toBe(true);
  await shot(page, 'bidi-ur');
  await context.close();
});
