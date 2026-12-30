// The PIN at the shared check-in screen end to end (slice G21, CR-241; FR-HRM-ATT-01, FR-KRN-LOC-01, NFR-11, NFR-12): real API host, real access engine, real PostgreSQL, every step on its page.
// HR gives a colleague a kiosk number and a start code; the colleague chooses a PIN with it at the shared screen and checks in; without the PIN, with a wrong one and with a number that does not exist the
// screen says the same. A person chooses their own PIN on My attendance. In English and Urdu at 360 and 1280 pixels: no sideways scroll, right to left in Urdu, no serious axe finding.
import { readFileSync } from 'node:fs';
import { expect, test, type Page } from '@playwright/test';
import { accessible, display, fitsWidth, noProblems, openPage, PASSWORD, person, server, shot } from './support';

test.describe.configure({ mode: 'serial' });

const SWITCH = 'hrm.att.kiosk_pin_enabled';
const PIN = '730518';
const REFUSED = /^This number and PIN do not fit together\./;
const HR = ['hrm.attendance_devices.read', 'hrm.device_user_maps.read', 'hrm.device_user_maps.create', 'hrm.unmapped_punches.read', 'hrm.kiosk_pins.manage', 'hrm.employments.read', 'org.companies.read'];
const ANSWER = JSON.parse(readFileSync(new URL('../../../../tests/WebAnswers/kiosk-start-codes.json', import.meta.url), 'utf8')) as { codes: Record<string, unknown>[]; refused: unknown[] };
const number = () => String(Math.floor(100000 + Math.random() * 800000));

test.afterEach(async () => { await server.clearSetting(SWITCH); });

async function mapNumber(page: Page, kioskNumber: string, employeeNo: string): Promise<void> {
  await page.goto('/time/devices');
  await page.getByRole('tab', { name: 'Device users' }).click();
  await page.getByRole('button', { name: 'Map a device user' }).click();
  const dialog = page.getByRole('dialog', { name: 'Map a device user to an employee' });
  await dialog.getByRole('textbox', { name: /^Device user number/ }).fill(kioskNumber);
  await dialog.getByRole('textbox', { name: /^Employee number/ }).fill(employeeNo);
  await dialog.getByRole('button', { name: 'Save' }).click();
  await expect(dialog).toHaveCount(0);
}

test('FR-HRM-ATT-01 HR gives a start code, the person chooses a PIN with it at the shared screen and checks in', async ({ browser }) => {
  const { code } = await server.customer();
  const colleague = await person(browser, { displayName: 'Nadia Kiosk' });
  await colleague.context.close();
  const seed = await server.attendanceSeed(colleague.username);
  const hr = await person(browser, { permissions: HR, companies: [code], displayName: 'Hina Resources' });
  const station = await person(browser, { permissions: ['hrm.attendance.kiosk', 'org.companies.read'], companies: [code], displayName: 'Gate Screen' });
  const mine = number();
  await mapNumber(hr.page, mine, seed.punchedNo);

  // Off: today's screen, a number alone, and nothing about a PIN.
  const kiosk = station.page;
  await kiosk.goto('/time/kiosk');
  await expect(kiosk.getByRole('textbox', { name: /^Badge or PIN number/ })).toBeVisible();
  await expect(kiosk.getByRole('button', { name: 'I have a start code from HR' })).toHaveCount(0);

  // On: HR gives the code; it is shown once and gone when the window is closed.
  await server.setting(SWITCH, 'true');
  await hr.page.goto('/time/devices');
  await hr.page.getByRole('tab', { name: 'Kiosk PINs' }).click();
  await expect(hr.page.getByText('Everybody needs a PIN at the shared check-in screen.', { exact: false })).toBeVisible();
  const row = hr.page.getByRole('table', { name: 'People and their PIN' }).getByRole('row').filter({ hasText: mine });
  await expect(row).toContainText('None yet');
  await row.getByRole('checkbox').press(' ');
  await hr.page.getByRole('button', { name: 'Give start codes (1)' }).click();
  await hr.page.getByRole('dialog', { name: 'Give start codes' }).getByRole('button', { name: 'Make the codes' }).click();
  const codes = hr.page.getByRole('dialog', { name: 'Start codes' });
  const startCode = (await codes.getByRole('row').filter({ hasText: mine }).getByRole('cell').nth(2).textContent())!.trim();
  expect(startCode).toMatch(/^\d{8}$/);
  await accessible(hr.page, 'start codes');
  await expect(codes.getByRole('button', { name: 'Print' })).toBeVisible();
  expect((await server.pdfText(await hr.page.pdf({ format: 'A4' }))).pages.join(' ')).toContain(startCode);
  await codes.getByRole('button', { name: 'Close and forget the codes' }).click();
  await expect(codes).toHaveCount(0);
  await expect(row).toContainText('Start code until');
  expect(await hr.page.content()).not.toContain(startCode);

  // At the screen: the number alone is not enough any more; the code chooses a PIN and registers no time.
  await kiosk.reload();
  await expect(kiosk.getByRole('button', { name: 'Check in' })).toBeDisabled();
  await kiosk.getByRole('button', { name: 'I have a start code from HR' }).click();
  await kiosk.getByRole('textbox', { name: /^Your number/ }).fill(mine);
  await kiosk.getByRole('textbox', { name: /^Start code/ }).fill(startCode);
  await kiosk.getByLabel(/^New PIN/).fill('123456');
  await kiosk.getByLabel(/^Repeat the new PIN/).fill('123456');
  await kiosk.getByRole('button', { name: 'Save the PIN' }).click();
  await expect(kiosk.getByText('This PIN is too easy to guess', { exact: false })).toBeVisible();
  await kiosk.getByLabel(/^New PIN/).fill(PIN);
  await kiosk.getByLabel(/^Repeat the new PIN/).fill(PIN);
  await kiosk.getByRole('button', { name: 'Save the PIN' }).click();
  await expect(kiosk.getByText('Your PIN is saved. Check in or out with it now.')).toBeVisible();

  // A wrong PIN and a number nobody has get the same words; the right PIN checks the person in, and the screen forgets it.
  const attempt = async (n: string, pin: string) => {
    await kiosk.getByRole('textbox', { name: /^Your number/ }).fill(n);
    await kiosk.getByLabel(/^PIN/).fill(pin);
    await kiosk.getByRole('button', { name: 'Check in' }).click();
  };
  await attempt(mine, '940271');
  await expect(kiosk.getByText(REFUSED)).toBeVisible();
  await expect(kiosk.getByLabel(/^PIN/)).toHaveValue('');
  await kiosk.getByRole('button', { name: 'Next person' }).click();
  await attempt('990099', PIN);
  await expect(kiosk.getByText(REFUSED)).toBeVisible();
  await kiosk.getByRole('button', { name: 'Next person' }).click();
  await attempt(mine, PIN);
  await expect(kiosk.getByText(/^Thank you, .* recorded at /)).toBeVisible();
  await expect(kiosk.getByLabel(/^PIN/)).toHaveValue('');
  await expect(kiosk.getByRole('textbox', { name: /^Your number/ })).toHaveValue('');

  await hr.page.reload();
  await hr.page.getByRole('tab', { name: 'Kiosk PINs' }).click();
  await expect(row).toContainText('Since');

  // Off again at once: the number alone.
  await server.setting(SWITCH, 'false');
  await kiosk.reload();
  await kiosk.getByRole('textbox', { name: /^Badge or PIN number/ }).fill(mine);
  await kiosk.getByRole('button', { name: 'Check out' }).click();
  await expect(kiosk.getByText(/^Thank you, .* recorded at /)).toBeVisible();
  noProblems(hr.page);
  await hr.context.close();
  await station.context.close();
});

test('FR-HRM-ATT-01 a person chooses their own PIN on My attendance, and the three pages in English and Urdu at two widths', async ({ browser }) => {
  const { code } = await server.customer();
  const me = await person(browser, { baselineRole: 'employee', permissions: ['hrm.attendance.kiosk', ...HR], companies: [code], displayName: 'Omar Own' });
  const seed = await server.attendanceSeed(me.username);
  const mine = number();
  const theirs = number();
  await mapNumber(me.page, theirs, seed.punchedNo);
  const hr = await person(browser, { permissions: HR, companies: [code], displayName: 'Hina Numbers' });
  await mapNumber(hr.page, mine, seed.meNo);
  await hr.context.close();
  await server.setting(SWITCH, 'true');

  await me.page.goto('/time/punch');
  const card = me.page.getByRole('region', { name: 'PIN for the shared check-in screen' });
  await expect(card.getByText('You have no PIN yet.', { exact: false })).toBeVisible();
  await card.getByRole('button', { name: 'Choose a PIN' }).click();
  await card.getByLabel(/^New PIN/).fill(PIN);
  await card.getByLabel(/^Repeat the new PIN/).fill('730519');
  await card.getByRole('button', { name: 'Save the PIN' }).click();
  await expect(card.getByText('The two PINs are not the same.')).toBeVisible();
  await card.getByLabel(/^Repeat the new PIN/).fill(PIN);
  await card.getByRole('button', { name: 'Save the PIN' }).click();
  await expect(card.getByText('You chose your PIN on', { exact: false })).toBeVisible();
  expect(await me.page.evaluate(() => JSON.stringify([{ ...localStorage }, { ...sessionStorage }]))).not.toContain(PIN);
  noProblems(me.page);
  await me.context.close();

  for (const language of ['en', 'ur'] as const) {
    const context = await browser.newContext({ viewport: { width: 1280, height: 900 } });
    await display(context, { language });
    const page = await openPage(context);
    await page.goto('/sign-in');
    await page.locator('input[name="username"]').fill(me.username);
    await page.locator('input[name="password"]').fill(PASSWORD);
    await page.locator('button[type="submit"]').click();
    await expect(page.locator('.erp-shell main h1')).toBeVisible();
    for (const width of [360, 1280] as const) {
      await page.setViewportSize({ width, height: 900 });
      for (const screen of [{ path: '/time/punch', name: 'own' }, { path: '/time/kiosk', name: 'screen' }, { path: '/time/devices', name: 'hr' }]) {
        await page.goto(screen.path);
        await expect(page.locator('main h1')).toBeVisible();
        if (screen.name === 'own') await expect(page.locator('#own-pin')).toBeVisible();
        if (screen.name === 'screen') await expect(page.locator('main input[type="password"]')).toBeVisible();
        if (screen.name === 'hr') {
          await page.getByRole('tab').last().click();
          await expect(page.locator('main table tbody tr').filter({ hasText: theirs })).toBeVisible();
        }
        await expect(page.locator('main [aria-busy="true"]')).toHaveCount(0);
        expect(await page.evaluate(() => document.documentElement.dir)).toBe(language === 'ur' ? 'rtl' : 'ltr');
        await fitsWidth(page).catch((e: Error) => { throw new Error(`${screen.name} ${language} ${width}: ${e.message}`); });
        await accessible(page, `kiosk PIN ${screen.name} ${language} ${width}`);
        await shot(page, `kiosk-pin-${screen.name}-${language}-${width}`);
      }
    }
    noProblems(page);
    await context.close();
  }
});

test('FR-HRM-ATT-01 R-3831 fifty start codes are all on paper, each with its number, and nothing of the page behind them', async ({ browser }) => {
  const { code } = await server.customer();
  const colleague = await person(browser, { displayName: 'Nasir Paper' });
  await colleague.context.close();
  const seed = await server.attendanceSeed(colleague.username);
  const hr = await person(browser, { permissions: HR, companies: [code], displayName: 'Hina Printer' });
  const page = hr.page;
  const mine = number();
  await mapNumber(page, mine, seed.punchedNo);
  await server.setting(SWITCH, 'true');
  // The server's recorded answer (tests/WebAnswers) with fifty people in it: only the paper is looked at here.
  const made = Array.from({ length: 50 }, (_, i) => ({ employeeNo: `EMP-${1000 + i}`, number: String(700000 + i), code: String(31000000 + i * 7919) }));
  await page.route('**/kiosk-pins/start-codes', (route) => route.fulfill({ json: { ...ANSWER, codes: made.map((m, i) => ({ ...ANSWER.codes[0], ...m, employmentId: `00000000-0000-7000-8000-${String(i).padStart(12, '0')}` })) } }));
  for (const language of ['en', 'ur'] as const) {
    if (language === 'ur') await display(hr.context, { language });
    await page.goto('/time/devices');
    await page.getByRole('tab').last().click();
    const row = page.locator('main table tbody tr').filter({ hasText: mine });
    await row.getByRole('checkbox').press(' ');
    await page.locator('main button[data-variant="primary"]').last().click();
    await page.getByRole('dialog').locator('.erp-dialog-actions button').last().click();
    await expect(page.locator('.erp-pin-codes')).toBeVisible();
    const { pages } = await server.pdfText(await page.pdf({ format: 'A4', path: test.info().outputPath(`codes-${language}.pdf`) }));
    const paper = pages.join(' ');
    for (const m of made) for (const shown of Object.values(m)) expect(paper.split(shown).length - 1, `${shown} (${language})`).toBe(1);
    expect(paper).not.toContain('Hina Printer');
    expect(pages.length).toBeLessThan(4); // a table, not one card for each person as in a narrow window
    for (const sheet of pages) if (language === 'en') expect(sheet).toContain('Good until'); // its headings on every sheet
    await page.locator('.erp-dialog-actions button').last().click();
    await expect(page.getByRole('dialog')).toHaveCount(0);
  }
  noProblems(page);
  await hr.context.close();
});
