// The administration on tablets and phones, and the screens of slice S1.74d2 in a real browser (FR-ADM-UXA-06, FR-ADM-NAV-01, -06, -07, FR-ADM-LOC-03,
// -06, FR-ADM-SET-05, -09, FR-ADM-INT-03, FR-ADM-UXA-07) and S1.74d3 (FR-ADM-SEC-04, FR-ADM-OPS-10, FR-ADM-DAT-09): real API host, real access engine and real PostgreSQL. Every administration screen of the menu
// is opened by touch on a tablet, upright and on its side: no sideways scroll and every button large enough for a finger (FR-UX-A11Y-12: 44 pixels).
// On a phone an administrator approves a change that waits for a second person, and reads the health of the system.
import { expect, test, type Browser, type BrowserContext, type Page } from '@playwright/test';
import { accessible, display, fitsWidth, menu, noProblems, openPage, PASSWORD, person, server, shot, type Person } from './support';

test.describe.configure({ timeout: 600_000 });

const ADMIN = ['iam.users.read', 'iam.roles.read', 'iam.roles.manage', 'iam.user_groups.read', 'iam.data_scopes.read', 'iam.api_clients.read', 'iam.sod.read', 'iam.support_grants.read', 'iam.user_roles.read', 'iam.user_group_roles.read',
  'cfg.setting_values.read', 'cfg.setting_values.update', 'cfg.feature_flag_overrides.read', 'cfg.labels.read', 'cfg.option_lists.read', 'cfg.option_list_items.read', 'cfg.custom_field_defs.read', 'cfg.custom_field_defs.create',
  'cfg.custom_field_defs.update', 'cfg.numbering_schemes.read', 'cfg.installed_packs.read', 'cfg.licence.read', 'cfg.translations.read', 'cfg.text_overrides.read', 'cfg.setup_tasks.read', 'ref.currencies.read', 'ref.exchange_rate_types.read',
  'ref.exchange_rates.read', 'itg.connectors.read', 'itg.imports.manage', 'itg.exports.run', 'org.org_units.read', 'wf.workflow_definitions.read', 'wf.workflow_versions.read', 'wf.workflow_versions.create', 'wf.workflow_versions.update', 'ntf.templates.read',
  'ntf.subscriptions.read', 'ntf.outbound_messages.read', 'doc.templates.read', 'doc.template_versions.read', 'job.definitions.read', 'job.runs.read', 'aud.changes.view', 'iam.keys.read', 'iam.keys.rotate', 'itg.report_schedules.manage', 'itg.portable_exports.manage', 'itg.file_exchanges.manage', 'ref.holidays.create'];

const TABLETS = [{ name: 'upright', width: 768, height: 1024 }, { name: 'on its side', width: 1024, height: 768 }] as const;

/** The same person on another device: a sign-in of its own, by touch. */
async function onDevice(browser: Browser, username: string, width: number, height: number, language: 'en' | 'ur' = 'en'): Promise<{ page: Page; context: BrowserContext }> {
  const context = await browser.newContext({ viewport: { width, height }, hasTouch: true, isMobile: true });
  await display(context, { language });
  const page = await openPage(context);
  await page.goto('/sign-in');
  await page.locator('input[name="username"]').fill(username);
  await page.locator('input[name="password"]').fill(PASSWORD);
  await page.locator('button[type="submit"]').tap();
  await expect(page).not.toHaveURL(/\/sign-in(\?|$)/);
  if (page.url().includes('/sign-in/reminder')) await page.locator('main button').last().tap();
  await expect(page.locator('.erp-shell main h1')).toBeVisible();
  return { page, context };
}

async function settled(page: Page): Promise<void> {
  await expect(page.locator('main h1').first()).toBeVisible();
  await expect(page.locator('main [aria-busy="true"]')).toHaveCount(0);
  await page.waitForLoadState('networkidle'); // a page left in the middle of renewing its session would be signed out
}

/** Buttons, tabs and fields a finger could miss: lower than 44 pixels. Links inside a sentence are text (WCAG 2.5.8 leaves them out). */
const SMALL = `() => [...document.querySelectorAll('button, [role="tab"], select, input:not([type="checkbox"]):not([type="radio"]):not([type="hidden"]):not([type="file"]), textarea, a.erp-button')]
  .filter((e) => { const r = e.getBoundingClientRect(); const s = getComputedStyle(e); return r.width > 1 && r.height > 1 && s.visibility !== 'hidden' && !e.closest('[aria-hidden="true"], .erp-visually-hidden, .erp-date-input'); })
  .filter((e) => e.getBoundingClientRect().height < 43.5)
  .map((e) => Math.round(e.getBoundingClientRect().height) + 'px ' + e.tagName.toLowerCase() + '.' + String(e.className).slice(0, 40) + ' ' + (e.getAttribute('aria-label') || e.textContent || '').trim().slice(0, 30))`;

/** A person of its own for each test, so each passes alone and none meets a session of another. */
const administrator = (browser: Browser): Promise<Person> => person(browser, { permissions: ADMIN, displayName: 'Ayesha Admin' });

test('FR-ADM-UXA-06 FR-UX-A11Y-12 every administration screen works by touch on a tablet, upright and on its side', async ({ browser }) => {
  const { username, page: desk } = await administrator(browser);
  await desk.reload();
  await settled(desk);
  const hrefs = [...new Set(await menu(desk).getByRole('link').evaluateAll((links) => links.map((a) => a.getAttribute('href') ?? '')))].filter((h) => /^\/(admin|settings|setup|approvals)/.test(h));
  expect(hrefs.length, 'administration screens in the menu').toBeGreaterThan(25);
  const problems: string[] = [];
  for (const tablet of TABLETS) {
    const { page, context } = await onDevice(browser, username, tablet.width, tablet.height);
    for (const href of hrefs) {
      await page.goto(href);
      await settled(page);
      const wide = await page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth);
      if (wide > 0) problems.push(`${tablet.name} ${href}: ${wide}px too wide`);
      const small = (await page.evaluate(`(${SMALL})()`)) as string[];
      for (const s of [...new Set(small)].slice(0, 4)) problems.push(`${tablet.name} ${href}: ${s}`);
    }
    noProblems(page);
    await context.close();
  }
  expect(problems).toEqual([]);
});

test('FR-ADM-UXA-06 on a phone an administrator approves a waiting change and reads the health of the system', async ({ browser }) => {
  const { username } = await administrator(browser);
  await server.role(username, ['iam.maker_checker.approve']);
  const held = await server.heldSetting(42, 'Longer drafts for the audit');
  const { page, context } = await onDevice(browser, username, 360, 740);
  await page.goto('/approvals/changes');
  const card = page.getByRole('listitem', { name: /Change the setting .Days to keep drafts./ }).first();
  await expect(card).toBeVisible();
  await fitsWidth(page);
  await shot(page, 'phone-approval-en');
  await card.getByRole('button', { name: 'Approve' }).tap();
  await fitsWidth(page);
  await page.getByRole('dialog').getByRole('button', { name: 'Approve' }).tap();
  await expect.poll(() => server.settingValue(held.key)).toBe('42');

  for (const [href, text] of [['/admin/jobs/health', 'Database size'], ['/admin/jobs/runs', null], ['/admin/jobs/messages', null], ['/settings/licence', 'Licence state'], ['/admin/audit', null], ['/admin/connectors', null]] as const) {
    await page.goto(href);
    await settled(page);
    // Monitoring says what each number is: the cards of a table name their columns.
    if (href === '/admin/jobs/health') await expect.poll(() => page.locator('table.erp-table-stack td[data-column]').count()).toBeGreaterThan(3);
    if (text) await expect(page.getByText(text).first()).toBeVisible();
    await fitsWidth(page);
    expect((await page.evaluate(`(${SMALL})()`)) as string[], href).toEqual([]);
    await accessible(page, `phone ${href}`);
    await shot(page, `phone-${href.split('/').pop()}-en`);
  }
  noProblems(page);
  await context.close();
});

test('FR-ADM-NAV-01 FR-ADM-UXA-07 FR-ADM-LOC-03 FR-ADM-LOC-06 FR-ADM-INT-03 FR-ADM-SET-05 FR-ADM-SEC-04 FR-ADM-OPS-10 FR-ADM-DAT-09 the new administration screens work in English and Urdu', async ({ browser }) => {
  const { page } = await administrator(browser);
  await page.goto('/admin/connectors');
  await settled(page);
  for (const [href, name] of [['/admin/connectors', 'connectors'], ['/settings/currencies', 'currencies'], ['/admin/help', 'help'], ['/settings', 'settings'], ['/settings/languages', 'languages'], ['/admin/keys', 'keys'],
    ['/admin/scheduled-reports', 'scheduled-reports'], ['/admin/portable-export', 'portable-export'], ['/admin/file-exchanges', 'file-exchanges']] as const) {
    await page.goto(href);
    await settled(page);
    await fitsWidth(page);
    await accessible(page, name);
    await shot(page, `admin-${name}-en-light-1280`);
  }

  // S1.74d4 (FR-ADM-INT-05): a file exchange is set up, paused and resumed against the real server.
  await page.getByRole('button', { name: 'New exchange' }).click();
  const form = page.getByRole('dialog', { name: 'New exchange' });
  await form.getByRole('textbox', { name: /^Name/ }).fill('Staff from the old system');
  await form.getByRole('button', { name: /Import template/ }).click();
  await page.getByRole('option').first().click();
  await form.getByRole('textbox', { name: /^Files to take/ }).fill('*.csv');
  await form.getByRole('textbox', { name: /^Folder/ }).fill('hr/in');
  await form.getByRole('textbox', { name: /^Time/ }).fill('06:30');
  await accessible(page, 'file exchange form');
  await shot(page, 'admin-file-exchange-form-en-light-1280');
  await form.getByRole('button', { name: 'Save' }).click();
  const card = page.getByRole('article', { name: 'Staff from the old system' });
  await expect(card.getByText(/Every day at 06:30/)).toBeVisible();
  await card.getByRole('button', { name: 'Pause' }).click();
  await expect(card.getByText('Paused', { exact: true })).toBeVisible();
  await card.getByRole('button', { name: 'Resume' }).click();
  await expect(card.getByText('Active', { exact: true })).toBeVisible();
  await shot(page, 'admin-file-exchange-en-light-1280');

  // R-2208: an outgoing one, from the lists and columns the server offers this person.
  await page.getByRole('button', { name: 'New exchange' }).click();
  await form.getByRole('textbox', { name: /^Name/ }).fill('Units for another system');
  await form.getByRole('radio', { name: 'Goes out: a list' }).check({ force: true });
  await form.getByRole('button', { name: /^List|List$/ }).click();
  await page.getByRole('option', { name: /^Org units/ }).click();
  await form.getByText('Code', { exact: true }).click();
  await form.getByRole('textbox', { name: /^Start of the file name/ }).fill('units');
  await form.getByRole('textbox', { name: /^Time/ }).fill('07:30');
  await accessible(page, 'outgoing file exchange form');
  await shot(page, 'admin-file-exchange-out-form-en-light-1280');
  await form.getByRole('button', { name: 'Save' }).click();
  await expect(page.getByRole('article', { name: 'Units for another system' }).getByText(/Every day at 07:30/)).toBeVisible();
  await shot(page, 'admin-file-exchange-out-en-light-1280');

  // Search from anywhere, and the page it leads to.
  await page.keyboard.press('Control+k');
  const box = page.getByRole('dialog');
  await expect(box).toBeVisible();
  await page.keyboard.type('option');
  await expect(box.getByText(/Option lists/).first()).toBeVisible();
  // The lists arrive one by one: the check waits for the settings, which come last.
  await expect(box.getByRole('region', { name: 'Settings' }).getByRole('link').first()).toBeVisible();
  expect((await box.getByRole('link').evaluateAll((links) => links.map((a) => a.getBoundingClientRect().height))).filter((h) => h < 43.5), 'results lower than a finger needs').toEqual([]);
  await accessible(page, 'search');
  await shot(page, 'admin-search-en-light-1280');
  await page.keyboard.press('Escape');

  // Any screen in Urdu, for this tab only: the banner stays, the person's own language comes back.
  await page.goto('/settings/languages');
  await page.getByRole('tab', { name: 'Preview' }).click();
  await page.getByRole('button', { name: 'Start the preview' }).click();
  await expect(page.locator('html')).toHaveAttribute('dir', 'rtl');
  const banner = page.getByRole('region', { name: 'Preview' });
  await expect(banner).toBeVisible();
  await page.locator('nav a[href="/admin/connectors"]').first().click();
  await expect(page).toHaveURL(/connectors/);
  await settled(page);
  await expect(page.locator('html')).toHaveAttribute('lang', 'ur');
  await fitsWidth(page);
  await accessible(page, 'connectors in preview');
  await shot(page, 'admin-preview-ur-1280');
  await banner.getByRole('button', { name: 'End the preview' }).click();
  await expect(page.locator('html')).toHaveAttribute('dir', 'ltr');
  noProblems(page);
});

test('FR-ADM-DAT-09 FR-KRN-TEN-09 under a locked licence the copy of all data is reached, asked, approved by a second person, made and downloaded', async ({ browser }) => {
  const asker = await person(browser, { permissions: ['itg.portable_exports.manage', 'cfg.licence.read'], displayName: 'Ayesha Admin' });
  const second = await person(browser, { permissions: ['itg.portable_exports.manage'], displayName: 'Bilal Aziz' });
  const { claims } = await server.licence({ daysAfterEnd: 60 });
  try {
    for (const { page } of [asker, second]) {
      await page.goto('/');
      await expect(page.getByRole('heading', { name: 'The licence is locked', level: 1 })).toBeVisible();
      await page.getByRole('link', { name: 'Copy of all company data' }).click();
      await expect(page.getByRole('heading', { name: 'Copy of all company data', level: 1 })).toBeVisible();
    }
    await expect(asker.page.getByText(/HR and payroll roles for all companies/)).toBeVisible();
    await asker.page.getByRole('button', { name: 'Ask for a copy' }).click();
    await asker.page.getByRole('alertdialog').getByRole('textbox').fill('We leave');
    await asker.page.getByRole('button', { name: 'Send for approval' }).click();
    await expect(asker.page.getByText('Your request is waiting for a second person.')).toBeVisible();

    await second.page.reload();
    await expect(second.page.getByText('Ayesha Admin asks for a copy of all company data.')).toBeVisible();
    await second.page.getByRole('button', { name: 'Approve' }).click();
    await second.page.getByRole('alertdialog').getByRole('textbox').fill('Agreed');
    await second.page.getByRole('alertdialog').getByRole('button', { name: 'Approve' }).click();
    await expect(second.page.getByText('Only the person who asked can start it.')).toBeVisible();

    await asker.page.reload();
    await asker.page.getByRole('button', { name: 'Make the copy' }).click();
    await expect(asker.page.getByRole('button', { name: 'Make the copy' })).toHaveCount(0);
    await server.runJobs();
    // This person has no HR role: the page says so before it offers the files.
    await expect(asker.page.getByText('This copy is not complete. The person who asked may not read:')).toBeVisible({ timeout: 30_000 });
    await expect(asker.page.getByText('Pay and payroll (nothing of it is here)')).toBeVisible();
    await asker.page.getByText('What is not in this copy, and why').click();
    await expect(asker.page.getByText('Passwords, sessions and keys').first()).toBeVisible(); // named for the data and for the files (G19)
    await fitsWidth(asker.page);
    await accessible(asker.page, 'copy under a locked licence');
    await shot(asker.page, 'admin-portable-export-done-en-light-1280');
    const saved = asker.page.waitForEvent('download');
    await asker.page.getByRole('button', { name: /^Download / }).first().click();
    expect((await saved).suggestedFilename()).toMatch(/\.zip$/);
    noProblems(asker.page);
    noProblems(second.page);
  } finally {
    await server.restoreClaims(claims);
    await server.licence({ daysAfterEnd: null });
  }
  await asker.context.close();
  await second.context.close();
});
