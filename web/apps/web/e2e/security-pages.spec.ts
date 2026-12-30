// The security pages for administrators end to end (slice S1.98; FR-ADM-SEC-01, -03, -05, FR-ADM-ROL-05, FR-KRN-AUD-02, -03, -05, FR-HRM-REC-12): real API host, real access engine, real PostgreSQL, shipped roles only.
// An administrator reads the overview, sets up an alert, asks what a colleague may do and marks a field; a second administrator agrees to end the mark. The auditor sees who looked at people's names and checks the change
// history. HR erases a candidate. Every page is scanned, in Urdu and on a phone's width too; nothing about a person stays in the browser.
import { expect, test, type Page } from '@playwright/test';
import { accessible, display, field, fitsWidth, menu, noProblems, person, server, shot, type Person } from './support';

test.describe.configure({ mode: 'serial' });

let admin: Person;
let second: Person;
let auditor: Person;
let hr: Person;
const mark = Math.random().toString(36).slice(2, 7);
const dialog = (page: Page) => page.getByRole('dialog').or(page.getByRole('alertdialog'));
const heading = (page: Page, name: string) => page.getByRole('heading', { level: 1, name });
async function pick(page: Page, label: string | RegExp, text: string, option: RegExp) {
  await page.getByRole('combobox', { name: label }).fill(text);
  await page.getByRole('option', { name: option }).first().click();
}

test.beforeAll(async ({ browser }) => {
  admin = await person(browser, { permissions: [], baselineRole: 'tenant_admin', displayName: `Adeel Admin ${mark}` });
  second = await person(browser, { permissions: [], baselineRole: 'tenant_admin', displayName: `Samina Second ${mark}` });
  auditor = await person(browser, { permissions: [], baselineRole: 'auditor', displayName: `Asma Auditor ${mark}` });
  hr = await person(browser, { permissions: [], baselineRole: 'hr_admin', displayName: `Hina Hr ${mark}` });
});
test.afterAll(async () => { for (const p of [admin, second, auditor, hr]) await p.context.close(); });

test('FR-ADM-SEC-01 FR-ADM-SEC-03 the overview, and an alert added, switched off and ended', async () => {
  const page = admin.page;
  await menu(page).getByRole('link', { name: 'Security overview' }).click();
  await expect(heading(page, 'Security overview')).toBeVisible();
  await expect(page.getByRole('heading', { name: 'Second step in use' })).toBeVisible();
  await expect(page.getByRole('heading', { name: 'Latest security events' })).toBeVisible();
  await accessible(page, 'security overview');
  await shot(page, 's198-security-overview');

  await menu(page).getByRole('link', { name: 'Security alerts' }).click();
  await expect(heading(page, 'Security alerts')).toBeVisible();
  await page.getByRole('button', { name: 'Add an alert' }).click();
  await field(page, 'Code').fill(`exports-${mark}`);
  await field(page, 'Name').fill(`Big exports ${mark}`);
  await dialog(page).getByRole('button', { name: /What it watches/ }).click();
  await page.getByRole('option', { name: 'A large or sensitive export' }).click();
  await field(page, 'From how many rows').fill('5000');
  await dialog(page).getByRole('button', { name: 'Save' }).click();
  await expect(dialog(page).getByText('Name at least one active person or role to tell (at most 50 of each, each once).')).toBeVisible();
  await pick(page, 'Add a person', `Adeel Admin ${mark}`, new RegExp(`Adeel Admin ${mark}`));
  await accessible(page, 'add an alert');
  await shot(page, 's198-security-alert');
  await dialog(page).getByRole('button', { name: 'Save' }).click();
  const row = page.getByRole('row', { name: new RegExp(`Big exports ${mark}`) });
  await expect(row.getByText('An export of 5,000 rows or more, and every export with sensitive data')).toBeVisible();
  await expect(row.getByText(`Adeel Admin ${mark}`)).toBeVisible();
  await row.getByRole('button', { name: /^Switch off/ }).click();
  await dialog(page).getByRole('button', { name: 'Switch off' }).click();
  await expect(row.getByText('Off', { exact: true })).toBeVisible();
  await row.getByRole('button', { name: /^End/ }).click();
  await dialog(page).getByRole('button', { name: 'End' }).click();
  await expect(row.getByText('Ended')).toBeVisible();
  await accessible(page, 'security alerts');
  noProblems(page);
});

test('FR-ADM-ROL-05 what a colleague may do and why, from the menu and from their record', async () => {
  const page = admin.page;
  await menu(page).getByRole('link', { name: 'Who can do what' }).click();
  await expect(heading(page, 'Who can do what')).toBeVisible();
  await pick(page, 'Person', `Asma Auditor ${mark}`, new RegExp(`Asma Auditor ${mark}`));
  await pick(page, 'What they want to do', 'aud.access_log.view', /aud\.access_log\.view/);
  await page.getByRole('button', { name: 'Ask' }).click();
  await expect(page.getByText(new RegExp(`Asma Auditor ${mark} may do this:`))).toBeVisible();
  await expect(page.getByRole('row', { name: /Auditor.*given to them.*Yes/ })).toBeVisible();
  await accessible(page, 'access check yes');
  await shot(page, 's198-access-check');

  await pick(page, 'What they want to do', 'iam.users.create', /iam\.users\.create/);
  await pick(page, /One record of/, `Hina Hr ${mark}`, new RegExp(`Hina Hr ${mark}`));
  await page.getByRole('button', { name: 'Ask' }).click();
  await expect(page.getByText(/No role both gives the right and reaches the record/)).toBeVisible();
  expect(page.url()).not.toContain('Hina');
  expect(await page.title()).not.toContain('Hina');

  await page.goto('/admin/users');
  await page.getByRole('button', { name: `Open Asma Auditor ${mark}` }).click();
  await page.getByRole('tab', { name: 'Who can do what' }).click();
  await pick(page, 'What they want to do', 'aud.verify', /aud\.verify/);
  await page.getByRole('button', { name: 'Ask' }).click();
  await expect(page.getByText(new RegExp(`Asma Auditor ${mark} may do this:`))).toBeVisible();
  await accessible(page, 'access check of a user');
  noProblems(page);
});

test('FR-ADM-SEC-05 a field is marked at once, and only a second person ends the mark', async () => {
  const page = admin.page;
  await menu(page).getByRole('link', { name: 'Sensitive fields' }).click();
  await expect(heading(page, 'Sensitive fields')).toBeVisible();
  await page.getByRole('button', { name: 'Mark a field' }).click();
  await pick(page, 'List', 'org.locations', /org\.locations$/);
  await dialog(page).getByRole('button', { name: /^.*Field/ }).click();
  await page.getByRole('option').filter({ hasNotText: '(' }).first().click();
  await dialog(page).getByRole('button', { name: /Mark it as/ }).click();
  await page.getByRole('option', { name: /^Personal/ }).click();
  await field(page, 'Why').fill(`Works council ${mark}`);
  await accessible(page, 'mark a field');
  await shot(page, 's198-mark-a-field');
  await dialog(page).getByRole('button', { name: 'Mark as sensitive' }).click();
  const row = page.getByRole('row', { name: new RegExp(`Works council ${mark}`) });
  await expect(row.getByText('In force')).toBeVisible();
  await row.getByRole('button', { name: /^End/ }).click();
  await dialog(page).getByRole('textbox').fill('No longer needed');
  await dialog(page).getByRole('button', { name: 'Send for approval' }).click();
  await expect(row.getByText('End waits for a second person')).toBeVisible();
  await accessible(page, 'sensitive fields');

  const other = second.page;
  await other.goto('/approvals/changes');
  const card = other.getByRole('listitem').filter({ hasText: 'org.locations.' });
  await expect(card.getByText('No longer needed')).toBeVisible();
  await card.getByRole('button', { name: 'Approve' }).click();
  await dialog(other).getByRole('button', { name: 'Approve' }).click();
  await expect(dialog(other)).toHaveCount(0);
  await page.reload();
  await expect(page.getByRole('row', { name: new RegExp(`Works council ${mark}`) }).getByText('Ended')).toBeVisible();
  noProblems(page);
  noProblems(other);
});

test('FR-HRM-REC-12 HR erases a candidate: what goes, the tick, the typed address, and it is gone', async () => {
  const candidate = await server.candidateSeed();
  const page = hr.page;
  await page.goto('/recruitment');
  await page.getByRole('tab', { name: 'Candidates' }).click();
  await page.getByRole('button', { name: `Erase the data of ${candidate.name}` }).click();
  await expect(dialog(page).getByRole('region', { name: 'What goes' })).toBeVisible();
  const erase = dialog(page).getByRole('button', { name: 'Erase for good' });
  await expect(erase).toBeDisabled();
  await dialog(page).getByRole('checkbox').check({ force: true });
  await field(page, "Type the candidate's e-mail address").fill('somebody@else.test');
  await expect(erase).toBeDisabled();
  await accessible(page, 'erase a candidate');
  await shot(page, 's198-erase-candidate');
  await field(page, "Type the candidate's e-mail address").fill(candidate.email);
  await erase.click();
  await expect(page.getByText('The data is erased.')).toBeVisible();
  await expect(page.getByText(candidate.email)).toHaveCount(0);
  const left = await server.candidate(candidate.id);
  expect(left.erased).toBe(true);
  expect(left.applications).toBe('withdrawn');
  expect(`${left.firstName} ${left.email}`).not.toContain(candidate.email);
  noProblems(page);
});

test('FR-KRN-AUD-02 FR-KRN-AUD-03 the auditor sees who looked and that the change history is complete', async () => {
  const page = auditor.page;
  await menu(page).getByRole('link', { name: 'Audit log' }).click();
  await page.getByRole('tab', { name: 'Who looked' }).click();
  await pick(page, 'Who looked', `Hina Hr ${mark}`, new RegExp(`Hina Hr ${mark}`));
  await page.getByRole('search', { name: 'Audit filters' }).getByRole('button', { name: 'Search' }).click();
  await expect(page.getByRole('row', { name: new RegExp(`Hina Hr ${mark}.*Read`) }).first()).toBeVisible();
  await accessible(page, 'who looked');
  await shot(page, 's198-who-looked');

  await page.getByRole('tab', { name: 'Is it complete?' }).click();
  await expect(page.getByText('No month is archived yet')).toBeVisible();
  const today = new Date(await server.now());
  const parts: Record<string, string> = { day: String(today.getUTCDate()).padStart(2, '0'), month: String(today.getUTCMonth() + 1).padStart(2, '0'), year: String(today.getUTCFullYear()) };
  for (const name of [/^First day/, /^Last day/]) {
    for (const [kind, value] of Object.entries(parts)) {
      await page.getByRole('group', { name }).locator(`[data-type="${kind}"]`).click();
      await page.keyboard.type(value);
    }
  }
  await page.getByRole('button', { name: 'Check', exact: true }).click();
  await expect(page.getByText(/entries from .* were checked\. None was changed or removed\./)).toBeVisible();
  await accessible(page, 'complete history');
  await shot(page, 's198-complete');
  noProblems(page);
});

test('the pages read in Urdu, fit a phone, refuse who may not open them, and keep nothing in the browser', async () => {
  const page = admin.page;
  expect(await page.evaluate(() => [Object.keys(localStorage).filter((k) => k !== 'erp.display'), sessionStorage.length])).toEqual([[], 0]);
  await display(admin.context, { language: 'ur' });
  await page.setViewportSize({ width: 360, height: 800 });
  // Each page is scanned once its own content stands there: the tiles, the table or the question.
  for (const [path, title, shown] of [['/admin/security', 'سکیورٹی کا جائزہ', '.erp-tiles'], ['/admin/security-alerts', 'سکیورٹی کے انتباہات', 'table'], ['/admin/access-check', 'کون کیا کر سکتا ہے', 'form [role="combobox"]'], ['/admin/sensitive-fields', 'حساس خانے', 'table']] as const) {
    await page.goto(path);
    await expect(heading(page, title)).toBeVisible();
    await expect(page.locator(`main ${shown}`).first()).toBeVisible();
    await fitsWidth(page);
    await accessible(page, `${path} in Urdu`);
    await shot(page, `s198-ur-360${path.replaceAll('/', '-')}`);
  }
  await display(auditor.context, { language: 'ur' });
  await auditor.page.setViewportSize({ width: 360, height: 800 });
  for (const [tab, shown] of [['exceptions', 'form.erp-filters'], ['looks', 'table'], ['complete', '#sec-archives ~ .erp-panel']] as const) {
    await auditor.page.goto(`/admin/audit?tab=${tab}`);
    await expect(auditor.page.locator(`main ${shown}`).first()).toBeVisible();
    await fitsWidth(auditor.page);
    await accessible(auditor.page, `audit ${tab} in Urdu`);
    await shot(auditor.page, `s198-ur-360-audit-${tab}`);
  }
  for (const path of ['/admin/security', '/admin/security-alerts', '/admin/access-check', '/admin/sensitive-fields']) {
    await hr.page.goto(path);
    await expect(heading(hr.page, 'You cannot open this page')).toBeVisible();
  }
  noProblems(page);
});
