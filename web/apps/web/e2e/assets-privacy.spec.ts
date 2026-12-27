// Company assets and privacy requests end to end (slice S1.89 part b; FR-HRM-AST-01, -02, -06, FR-ADM-SEC-06, FR-HRM-PRV-04, FR-HRM-EMP-19, FR-XM-32): real API host, real access engine, real PostgreSQL, shipped roles only.
// HR registers a laptop, gives it out, the employee confirms and asks to give it back, HR takes it back. HR looks up a leaver, asks for an erasure, a colleague sees the plan and approves, HR carries it out and the contact
// details are gone; somebody still employed cannot be erased. An employee asks for a copy of their data and only they get the file. Every page is scanned, in Urdu and on a phone's width too.
import { readFileSync } from 'node:fs';
import { expect, test, type Page } from '@playwright/test';
import { accessible, display, field, fitsWidth, noProblems, person, server, shot, type Person } from './support';

test.describe.configure({ mode: 'serial' });

let hr: Person;
let second: Person;
let employee: Person;
let seed: Awaited<ReturnType<typeof server.privacySeed>>;
const mark = Math.random().toString(36).slice(2, 7);

const dialog = (page: Page) => page.getByRole('dialog');
async function select(page: Page, label: RegExp, option: string) {
  await dialog(page).getByRole('button', { name: label }).click();
  await page.getByRole('option', { name: option, exact: true }).click();
}
/** The heading of a request is its number; nothing of it stands in the title. */
async function numberOf(page: Page): Promise<string> {
  await expect(page).toHaveURL(/\/people\/privacy\/[0-9a-f-]{36}$/);
  await expect(page.getByRole('heading', { name: 'Who did what' })).toBeVisible();
  const no = (await page.locator('main h1').innerText()).trim();
  expect(await page.title()).not.toContain(no);
  return no;
}
async function approve(page: Page, no: string) {
  await page.goto('/approvals');
  await page.locator('main').getByRole('button', { name: new RegExp(`^Open .*${no}`) }).click();
  await expect(page.getByRole('region', { name: 'What this request does' }).getByRole('table')).toBeVisible();
}
async function decide(page: Page) {
  await page.getByRole('group', { name: 'Your decision' }).getByRole('button', { name: 'Approve' }).click();
  await dialog(page).getByRole('button', { name: 'Approve' }).click();
  await expect(dialog(page)).toHaveCount(0);
}

test.beforeAll(async ({ browser }) => {
  hr = await person(browser, { permissions: [], baselineRole: 'hr_admin', displayName: 'Hina Hr' });
  second = await person(browser, { permissions: [], baselineRole: 'hr_admin', displayName: 'Hamid Second' });
  employee = await person(browser, { permissions: [], baselineRole: 'employee', displayName: 'Nida Seed' });
  seed = await server.privacySeed(employee.username);
});
test.afterAll(async () => {
  await server.clearSetting('hrm.privacy.retention.contact');
  for (const p of [hr, second, employee]) await p.context.close();
});

test('FR-HRM-AST-01 AST-06 an asset from the register to an employee, confirmed, asked back and taken back with its condition', async () => {
  const page = hr.page;
  await page.goto('/assets');
  await page.getByRole('tab', { name: 'Types' }).click();
  await page.getByRole('button', { name: 'Add a type' }).click();
  await field(page, 'Name in English').fill(`Laptop ${mark}`);
  await field(page, 'Name in Urdu').fill(`لیپ ٹاپ ${mark}`);
  await field(page, 'Code').fill(`laptop-${mark}`);
  await accessible(page, 'add an asset type');
  await dialog(page).getByRole('button', { name: 'Save' }).click();
  await expect(page.getByRole('rowheader', { name: `Laptop ${mark}` })).toBeVisible();

  await page.getByRole('tab', { name: 'Register' }).click();
  await page.getByRole('button', { name: 'Register an asset' }).click();
  await select(page, /Type/, `Laptop ${mark}`);
  await field(page, 'Asset tag').fill(`LT-${mark}`);
  await field(page, 'What it is').fill('Grey laptop, 14 inch');
  await field(page, 'Serial number').fill(`SN-${mark}`);
  await field(page, 'Recovery value').fill('85000');
  await accessible(page, 'register an asset');
  await dialog(page).getByRole('button', { name: 'Save' }).click();
  await expect(page.getByRole('heading', { level: 1, name: `LT-${mark}` })).toBeVisible();
  const address = new URL(page.url()).pathname;

  await page.getByRole('button', { name: 'Give to an employee' }).click();
  await dialog(page).getByRole('combobox', { name: 'Employee' }).fill(seed.leaver);
  await expect(page.getByText('No matches')).toBeVisible(); // somebody who has left is not offered
  await dialog(page).getByRole('combobox', { name: 'Employee' }).fill(seed.name);
  await page.getByRole('option', { name: new RegExp(seed.name) }).click();
  await dialog(page).getByRole('button', { name: 'Give to an employee' }).click();
  await expect(page.getByText('Receipt not confirmed')).toBeVisible();
  await expect(page.getByRole('button', { name: 'Retire' })).toHaveCount(0); // an asset that is out cannot be retired
  await accessible(page, 'one asset');

  // The employee, from the notice's address, with the keyboard.
  const own = employee.page;
  await own.goto('/me/assets');
  const confirm = own.getByRole('button', { name: `I have received this: Laptop ${mark} LT-${mark}` });
  await confirm.focus();
  await own.keyboard.press('Enter');
  await expect(own.getByText(/You confirmed receipt on/)).toBeVisible();
  await own.getByRole('button', { name: /^I want to give this back/ }).click();
  await field(own, 'A note (optional)').fill('I have two of them');
  await own.getByRole('button', { name: 'Tell HR' }).click();
  await expect(own.getByText(/HR will arrange it/)).toBeVisible();
  await expect(own.locator('main')).not.toContainText(`SN-${mark}`);
  await accessible(own, 'my company things');
  await shot(own, 'my-assets-en-1280');
  await own.goto(address);
  await expect(own.locator('main')).not.toContainText(`LT-${mark}`); // the register is not theirs to read

  // HR finds it among what waits, and takes it back.
  await page.goto('/assets');
  await page.getByRole('button', { name: /Waits for/ }).click();
  await page.getByRole('option', { name: 'Wants to give it back' }).click();
  await expect(page.getByRole('row').filter({ hasText: `LT-${mark}` })).toContainText(seed.name);
  await shot(page, 'assets-en-1280');
  await accessible(page, 'asset register');
  await page.getByRole('link', { name: `LT-${mark}` }).click();
  await expect(page.getByText('I have two of them')).toBeVisible();
  await page.getByRole('button', { name: 'Take back' }).click();
  await select(page, /Condition when it came back/, 'Fair');
  await field(page, 'Note').fill('Scratched lid');
  await dialog(page).getByRole('button', { name: 'Take back' }).click();
  await expect(page.getByText('In stock', { exact: true })).toBeVisible();
  await expect(page.getByText('Scratched lid')).toBeVisible();
  await expect(page.getByRole('button', { name: 'Give to an employee' })).toBeVisible();

  await page.setViewportSize({ width: 360, height: 740 });
  await display(hr.context, { language: 'ur' });
  await page.reload();
  await expect(page.locator('html')).toHaveAttribute('dir', 'rtl');
  await expect(page.getByText('Scratched lid')).toBeVisible();
  await fitsWidth(page);
  await accessible(page, 'one asset ur 360');
  await shot(page, 'asset-ur-360');
  await page.goto('/assets');
  await expect(page.getByRole('link', { name: `LT-${mark}` })).toBeVisible();
  await fitsWidth(page);
  await accessible(page, 'asset register ur 360');
  await display(hr.context, { language: 'en' });
  await page.setViewportSize({ width: 1280, height: 800 });
  for (const p of [hr, employee]) noProblems(p.page);
});

test('FR-ADM-SEC-06 FR-HRM-PRV-04 FR-XM-32 an erasure: looked up, confirmed, approved by a second person who sees the plan, carried out and recorded', async () => {
  const page = hr.page;
  const search = page.getByRole('combobox', { name: 'Person' });
  // Somebody who still works here: everything is listed with the reason it stays, and no erasure is offered.
  await page.goto('/people/privacy/new');
  await search.fill(seed.name);
  await page.getByRole('option', { name: new RegExp(seed.name) }).click();
  await expect(page.getByRole('row', { name: /Contact details/ })).toContainText('still employed');
  await expect(page.getByText(/Nothing about this person may be erased now/)).toBeVisible();
  await expect(page.getByRole('button', { name: 'Ask for an erasure' })).toHaveCount(0);

  // Somebody who left, before any period is set: nothing may go either.
  await page.goto('/people/privacy/new');
  await search.fill(seed.leaver);
  await page.getByRole('option', { name: new RegExp(seed.leaver) }).click();
  await expect(page.getByRole('row', { name: /Contact details/ })).toContainText('No retention period is set');
  await server.setting('hrm.privacy.retention.contact', '6'); // TEST ONLY period
  await page.goto('/people/privacy/new');
  await search.fill(seed.leaver);
  await page.getByRole('option', { name: new RegExp(seed.leaver) }).click();
  await expect(page.getByRole('row', { name: /Contact details/ })).toContainText('Is erased');
  expect(new URL(page.url()).search).toBe('');
  await expect(page.getByText(/the person has no user/)).toBeVisible(); // so no copy is offered
  await page.getByRole('button', { name: 'Ask for an erasure' }).click();
  const send = page.getByRole('button', { name: 'Send the erasure for approval' });
  await field(page, 'Reason').fill('Asked by letter of 3 May');
  await page.getByText('Contact details and addresses', { exact: true }).last().click();
  await expect(send).toBeDisabled();
  await page.getByText(/^I have read what goes/).click();
  await accessible(page, 'new erasure');
  await shot(page, 'privacy-new-en-1280');
  await send.click();
  const no = await numberOf(page);
  await expect(page.getByText(/You sent this/)).toBeVisible();
  await expect(page.getByRole('button', { name: 'Erase now' })).toHaveCount(0);

  // The asker finds no task of it; the second person sees what goes and what stays before deciding.
  await page.goto('/approvals');
  await expect(page.locator('main [aria-busy="true"]')).toHaveCount(0);
  await expect(page.getByRole('button', { name: new RegExp(`^Open .*${no}`) })).toHaveCount(0);
  await approve(second.page, no);
  await expect(second.page.getByText('An erasure cannot be undone.')).toBeVisible();
  await expect(second.page.getByText(/This is about:/)).toContainText(seed.leaver);
  await expect(second.page.getByRole('row', { name: /Contact details/ })).toContainText('Is erased');
  await accessible(second.page, 'approval of an erasure');
  await shot(second.page, 'privacy-approval-en-1280');
  await decide(second.page);
  expect(await server.contacts(seed.leaverId)).toBe(1); // approving alone changes nothing yet

  await page.goto('/people/privacy');
  await expect(page.getByRole('row').filter({ hasText: no })).toContainText('Approved, not done yet');
  await accessible(page, 'privacy requests');
  await shot(page, 'privacy-en-1280');
  await page.getByRole('link', { name: no }).click();
  await expect(page.getByRole('table', { name: 'What may go today' })).toBeVisible();
  await page.getByRole('button', { name: 'Erase now' }).click();
  const last = page.getByRole('alertdialog');
  await expect(last.getByRole('button', { name: 'Erase now' })).toBeDisabled();
  await expect(last).toContainText(seed.leaver); // whose data goes (R-2812)
  await last.getByRole('textbox').fill(no);
  await accessible(page, 'erase now');
  // The server carries it out and its answer is lost on the way: the page never says that nothing was done, it shows the record as it is now (R-2810).
  await page.evaluate(() => {
    const real = window.fetch;
    window.fetch = async (url, init) => {
      const answer = await real(url, init);
      if (String(url).endsWith('/complete')) throw new TypeError(`lost ${answer.status}`);
      return answer;
    };
  });
  await last.getByRole('button', { name: 'Erase now' }).click();
  await expect(page.getByRole('table', { name: 'What was done' })).toContainText('Contact details');
  await expect(page.getByRole('button', { name: 'Erase now' })).toHaveCount(0);
  expect(await server.contacts(seed.leaverId)).toBe(0);
  const trail = page.getByRole('region', { name: 'Who did what' }).getByRole('listitem');
  await expect(trail).toHaveCount(3);
  await expect(trail.nth(0)).toContainText('Hina Hr');
  await expect(trail.nth(1)).toContainText('Hamid Second');
  await accessible(page, 'case record');
  await shot(page, 'privacy-case-en-1280');
  expect(await page.evaluate(() => JSON.stringify([{ ...localStorage }, { ...sessionStorage }]))).not.toMatch(new RegExp(`${no}|${seed.leaver}|LEFT-`));

  await page.setViewportSize({ width: 360, height: 740 });
  await display(hr.context, { language: 'ur' });
  await page.reload();
  await expect(page.locator('main h1')).toHaveText(no);
  await expect(page.locator('main [aria-busy="true"]')).toHaveCount(0);
  await fitsWidth(page);
  await accessible(page, 'case record ur 360');
  await shot(page, 'privacy-case-ur-360');
  await page.goto('/people/privacy');
  await page.getByRole('tab').nth(1).click();
  await expect(page.getByRole('table')).toBeVisible();
  await fitsWidth(page);
  await accessible(page, 'retention periods ur 360');
  await display(hr.context, { language: 'en' });
  await page.setViewportSize({ width: 1280, height: 800 });
  for (const p of [hr, second]) noProblems(p.page);
});

test('FR-HRM-EMP-19 FR-ADM-SEC-06 a copy of one’s own data: asked for, approved, made by HR and opened by the person only', async () => {
  const own = employee.page;
  await own.goto('/me/data');
  await own.getByRole('button', { name: 'Ask for my copy' }).click();
  await field(own, 'Reason').fill('For my records');
  await accessible(own, 'ask for my copy');
  await own.getByRole('button', { name: 'Send for approval' }).click();
  await expect(own.getByText(/HR is working on it/)).toBeVisible();
  await expect(own.getByRole('button', { name: 'Ask for my copy' })).toHaveCount(0);
  const no = (await own.locator('main li strong').first().innerText()).trim();

  await approve(second.page, no);
  await decide(second.page);
  const page = hr.page;
  await page.goto('/people/privacy');
  await page.getByRole('link', { name: no }).click();
  await page.getByRole('button', { name: 'Make the copy now' }).click();
  await dialog(page).getByRole('button', { name: 'Make the copy now' }).click();
  await expect(page.getByText(/HR can open the summary only/)).toBeVisible({ timeout: 60_000 });
  await accessible(page, 'case record of a copy');

  await own.reload();
  const waiting = own.waitForEvent('download');
  await own.getByRole('button', { name: `My data (file) ${no}` }).click();
  const file = await waiting;
  const data = JSON.parse(readFileSync(await file.path(), 'utf8')) as { format: string; requestNo: string };
  expect(data).toMatchObject({ format: 'erp.privacy_export.v1', requestNo: no });
  await accessible(own, 'my data');
  await own.setViewportSize({ width: 360, height: 740 });
  await display(employee.context, { language: 'ur' });
  await own.reload();
  await expect(own.locator('main li')).toHaveCount(1);
  await fitsWidth(own);
  await accessible(own, 'my data ur 360');
  await shot(own, 'my-data-ur-360');
  for (const p of [hr, second, employee]) noProblems(p.page);
});

test('FR-ADM-SEC-06 a person without the right gets no page and no menu entry', async () => {
  const own = employee.page;
  await own.goto('/people/privacy');
  await expect(own.locator('main')).not.toContainText('PRV');
  await expect(own.getByRole('button', { name: 'New privacy request' })).toHaveCount(0);
  await expect(own.locator('nav a[href="/people/privacy"], nav a[href="/assets"]')).toHaveCount(0);
});
