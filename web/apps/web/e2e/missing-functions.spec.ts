// The functions that had no page (slice S1.99; FR-ADM-OPS-10, FR-ADM-USR-03, FR-KRN-SYN-01, FR-HRM-DOC-04, FR-HRM-AST-01, -04, FR-HRM-ATT-10, FR-KRN-DOC-01): real API host, real access engine, real PostgreSQL, shipped roles. An
// administrator makes and changes a scheduled report and cancels an approval request with a reason; a person removes a phone; HR adds a letter type and an entitlement, sees what an employee holds and works days out again; an
// employee brings an earlier version of a file back. Every page is scanned, and in Urdu on a phone's width too.
import { expect, test, type Page } from '@playwright/test';
import { accessible, display, field, fitsWidth, noProblems, PASSWORD, person, server, shot, type Person } from './support';

test.describe.configure({ mode: 'serial' });
const mark = Math.random().toString(36).slice(2, 7);
const dialog = (page: Page) => page.getByRole('dialog');

/** The page once more in Urdu, right to left, on a phone's width; then back. */
async function urduOnAPhone(p: Person, name: string, heading: string) {
  await display(p.context, { language: 'ur' });
  await p.page.setViewportSize({ width: 360, height: 800 });
  await p.page.reload();
  await expect(p.page.getByRole('heading', { level: 1, name: heading })).toBeVisible();
  await expect(p.page.locator('html')).toHaveAttribute('dir', 'rtl');
  await fitsWidth(p.page);
  await accessible(p.page, `${name} in Urdu`);
  await shot(p.page, `missing-functions-${name}-ur-360`);
  await display(p.context, { language: 'en' });
  await p.page.setViewportSize({ width: 1280, height: 900 });
  await p.page.reload();
}

test.describe('administration', () => {
  let admin: Person;
  test.beforeAll(async ({ browser }) => { admin = await person(browser, { permissions: [], baselineRole: 'tenant_admin', displayName: `Tara Admin ${mark}` }); });
  test.afterAll(async () => { await admin.context.close(); });

  test('FR-ADM-OPS-10 a scheduled report is made with the keyboard and changed on the page', async () => {
    const page = admin.page;
    await page.goto('/admin/scheduled-reports');
    await page.getByRole('button', { name: 'New schedule' }).focus();
    await page.keyboard.press('Enter');
    await field(page, 'Name').fill(`Branches ${mark}`);
    await dialog(page).getByRole('button', { name: /Report or list/ }).click();
    await page.getByRole('option', { name: /^Branch/ }).first().click();
    await dialog(page).getByRole('button', { name: 'Choose all' }).click();
    await dialog(page).getByRole('combobox', { name: /Add a person/ }).fill(`Tara Admin ${mark}`);
    await page.getByRole('option', { name: new RegExp(`Tara Admin ${mark}`) }).first().click();
    await field(page, 'Time').fill('25:00');
    await field(page, 'Time').press('Enter');
    await expect(dialog(page).getByText(/Give the time as hours and minutes/)).toBeVisible();
    await field(page, 'Time').fill('07:30');
    await accessible(page, 'new schedule');
    await shot(page, 'missing-functions-schedule-form');
    await field(page, 'Time').press('Enter');
    const card = page.getByRole('article', { name: `Branches ${mark}` });
    await expect(card).toContainText('at 07:30');
    await expect(dialog(page)).toHaveCount(0);
    await card.getByRole('button', { name: /^Change/ }).click();
    await expect(dialog(page).getByRole('checkbox').first()).toBeVisible();
    await field(page, 'Time').fill('08:15');
    await dialog(page).getByRole('button', { name: 'Save' }).click();
    await expect(card).toContainText('at 08:15');
    await accessible(page, 'scheduled reports');
    noProblems(page);
  });

  test('FR-ADM-OPS-10 every standard report a person may export can be chosen, and each of its columns has a name', async ({ browser }) => {
    const hr = await person(browser, { permissions: ['itg.report_schedules.manage', 'itg.exports.run'], baselineRole: 'hr_admin', displayName: `Hina Reports ${mark}` });
    const page = hr.page;
    await page.goto('/admin/scheduled-reports');
    await page.getByRole('button', { name: 'New schedule' }).click();
    const picker = dialog(page).getByRole('button', { name: /Report or list/ });
    await picker.click();
    const reports = (await page.getByRole('option').allTextContents()).filter((name) => name.startsWith('Report: '));
    expect(reports.length).toBeGreaterThan(10);
    await page.keyboard.press('Escape');
    for (const name of reports) {
      await picker.click();
      await page.getByRole('option', { name, exact: true }).click();
      const all = dialog(page).getByRole('group', { name: 'Columns' }).getByRole('checkbox');
      await expect(all.first(), name).toBeVisible();
      for (const column of await dialog(page).getByRole('group', { name: 'Columns' }).locator('label').allTextContents()) expect(column, name).not.toMatch(/^[a-z]+([A-Z]\w*)*$/);
    }
    noProblems(page);
    await hr.context.close();
  });

  test('FR-ADM-USR-03 an administrator sees for whom a request waits and cancels it with a reason', async ({ browser }) => {
    const asker = await person(browser, { permissions: [], displayName: `Rida Asker ${mark}` });
    const approver = await person(browser, { permissions: [], displayName: `Anwar Approver ${mark}` });
    await server.route(approver.username);
    await server.request(asker.username, '731');
    const page = admin.page;
    await page.goto('/admin/approval-requests');
    const row = page.getByRole('row').filter({ hasText: `Rida Asker ${mark}` });
    await expect(row).toContainText(`Anwar Approver ${mark}`);
    await row.getByRole('button', { name: /^What happened/ }).click();
    await expect(dialog(page).getByRole('list')).toContainText(`Rida Asker ${mark}`);
    await accessible(page, 'what happened to a request');
    await page.keyboard.press('Escape');
    await expect(dialog(page)).toHaveCount(0);
    await accessible(page, 'approval requests');
    await shot(page, 'missing-functions-approval-requests');
    await urduOnAPhone(admin, 'approval-requests', 'منظوری کی تمام درخواستیں');
    await row.getByRole('button', { name: /^Cancel/ }).click();
    const ask = page.getByRole('alertdialog');
    await expect(ask.getByRole('button', { name: /^Cancel/ })).toBeDisabled();
    await ask.getByRole('textbox', { name: /^Reason/ }).fill('Sent twice by mistake');
    await accessible(page, 'cancel a request');
    await ask.getByRole('button', { name: /^Cancel/ }).click();
    await expect(ask).toHaveCount(0);
    await expect(row).toHaveCount(0);
    await page.getByRole('button', { name: /^.*State/ }).first().click();
    await page.getByRole('option', { name: 'Cancelled or withdrawn' }).click();
    await expect(row).toContainText('Cancelled or withdrawn');
    noProblems(page);
    await asker.context.close();
    await approver.context.close();
  });
});

test('FR-KRN-SYN-01 a person removes their own phone', async ({ browser }) => {
  const { claims } = await server.licence({ addons: ['mobile.apps'] });
  const owner = await person(browser, { permissions: [], displayName: `Pari Phone ${mark}` });
  try {
    const page = owner.page;
    // The phone signs in as the app does; only the installation and its name matter here.
    const status = await page.evaluate(async ([login, password, id]) => (await fetch('/api/iam/auth/sign-in', {
      method: 'POST', credentials: 'omit', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ login, password, device: { installId: id, platform: 'android', appVersion: '1.1.0', osVersion: '15', model: 'Pixel Test' } }),
    })).status, [owner.username, PASSWORD, crypto.randomUUID()] as const);
    expect(status).toBe(200);
    await page.goto('/me/phones');
    await expect(page.getByRole('list', { name: 'My phones' })).toContainText('Pixel Test');
    await accessible(page, 'my phones');
    await urduOnAPhone(owner, 'my-phones', 'میرے فون');
    await page.getByRole('button', { name: 'Remove Pixel Test' }).click();
    const ask = page.getByRole('alertdialog');
    await expect(ask).toContainText('the data stays on the phone');
    await accessible(page, 'remove a phone');
    await shot(page, 'missing-functions-remove-phone');
    await ask.getByRole('button', { name: 'Remove' }).click();
    await expect(page.getByRole('list', { name: 'My phones' })).toContainText('The app has not confirmed yet');
    await expect(page.getByRole('button', { name: 'Remove Pixel Test' })).toHaveCount(0);
    noProblems(page);
  } finally {
    await server.restoreClaims(claims);
    await owner.context.close();
  }
});

test.describe('HR', () => {
  let hr: Person;
  let member: Person;
  let opener: Person;
  let number = '';
  test.beforeAll(async ({ browser }) => {
    hr = await person(browser, { permissions: [], baselineRole: 'hr_admin', displayName: `Hina Hr ${mark}` });
    member = await person(browser, { permissions: [], baselineRole: 'employee', displayName: `Emad Member ${mark}` });
    opener = await person(browser, { permissions: ['hrm.cases.create', 'hrm.case_types.manage', 'hrm.employments.read', 'hrm.persons.read', 'org.companies.read'], displayName: 'Omar Opener' });
    number = (await server.casesSeed(opener.username, [hr.username, member.username])).numbers[member.username]!;
  });
  test.afterAll(async () => { for (const p of [hr, member, opener]) await p.context.close(); });

  test('FR-HRM-DOC-04 a letter type is added', async () => {
    const page = hr.page;
    await page.goto('/people/letters');
    await page.getByRole('tab', { name: 'Letter types' }).click();
    await page.getByRole('button', { name: 'Add a letter type' }).click();
    await field(page, 'Name in English').fill(`Safety letter ${mark}`);
    await field(page, 'Name in Urdu').fill('حفاظتی خط');
    await field(page, 'Code').fill(`safety_${mark}`);
    await expect(dialog(page).getByText(`letter_safety_${mark}`)).toBeVisible();
    await accessible(page, 'new letter type');
    await dialog(page).getByRole('button', { name: 'Add a letter type' }).click();
    await expect(page.getByRole('cell', { name: `Safety letter ${mark}`, exact: true })).toBeVisible();
    noProblems(page);
  });

  test('FR-HRM-AST-04 AST-01 an entitlement is set and ended, and the employee page shows what they hold', async () => {
    const page = hr.page;
    await page.goto('/assets');
    await page.getByRole('tab', { name: 'Entitlements' }).click();
    await page.getByRole('button', { name: 'Add an item that is used up' }).click();
    await field(page, 'Name in English').fill(`Helmet ${mark}`);
    await field(page, 'Code').fill(`helmet_${mark}`);
    await dialog(page).getByRole('button', { name: 'Save' }).click();
    await expect(dialog(page)).toHaveCount(0);
    await page.getByRole('button', { name: 'Add an entitlement' }).click();
    await dialog(page).getByRole('button', { name: /Kind of employee/ }).click();
    await page.getByRole('option').first().click();
    await field(page, 'How many').fill('2');
    await field(page, 'Every how many months').fill('12');
    await accessible(page, 'new entitlement');
    await field(page, 'Every how many months').press('Enter');
    const row = page.getByRole('row').filter({ hasText: `Helmet ${mark}` });
    await expect(row).toContainText('Every 12 months');
    await accessible(page, 'entitlements');
    await shot(page, 'missing-functions-entitlements');
    await row.getByRole('button', { name: /^End/ }).click();
    await dialog(page).getByRole('button', { name: 'End' }).click();
    await expect(row).toHaveCount(0);

    await page.goto('/people/employees');
    await page.getByRole('searchbox').or(page.getByRole('textbox', { name: /Search/ })).first().fill(number);
    await page.getByRole('link', { name: /Emad/ }).first().click();
    await page.getByRole('tab', { name: 'Assets' }).click();
    await expect(page.getByText('This employee has and had no company things')).toBeVisible();
    await accessible(page, 'what an employee holds');
    noProblems(page);
  });

  test('FR-HRM-ATT-10 the days of one person are worked out again', async () => {
    const page = hr.page;
    await page.goto('/time/attendance');
    await page.getByRole('combobox').first().fill(number);
    await page.getByRole('option').filter({ hasText: number }).first().click();
    await page.getByRole('button', { name: 'Work out again' }).click();
    await accessible(page, 'work out again');
    await dialog(page).getByRole('button', { name: 'Work out', exact: true }).click();
    await expect(dialog(page).getByRole('status')).toContainText(/came out|new result/); await expect(dialog(page)).toContainText(/left as|new result/);
    await accessible(page, 'worked out again');
    await shot(page, 'missing-functions-work-out-again');
    await dialog(page).getByRole('button', { name: 'Close', exact: true }).last().click();
    await expect(dialog(page)).toHaveCount(0);
    noProblems(page);
  });

  test('FR-KRN-DOC-01 an employee brings an earlier version of a rejected paper back and hands it in', async () => {
    const page = member.page;
    const pdf = (text: string) => ({ name: `${text}.pdf`, mimeType: 'application/pdf', buffer: Buffer.from(`%PDF-1.4\n% ${text}\n1 0 obj<</Type/Catalog>>endobj\ntrailer<</Root 1 0 R>>\n%%EOF\n`) });
    const reject = async () => {
      await hr.page.goto('/people/documents');
      await hr.page.getByRole('row').filter({ hasText: number }).getByRole('button', { name: 'Reject' }).first().click();
      await hr.page.getByRole('textbox', { name: /Reason shown to the employee/ }).fill('Please send it again');
      await hr.page.getByRole('button', { name: 'Reject the paper' }).click();
      await expect(hr.page.getByRole('dialog')).toHaveCount(0);
    };
    await page.goto('/me/documents');
    await page.getByRole('button', { name: 'Add a paper' }).click();
    await dialog(page).getByRole('button', { name: /Kind of paper/ }).click();
    await page.getByRole('option', { name: 'Degree or certificate' }).click();
    await dialog(page).getByRole('button', { name: 'Add a paper' }).click();
    await page.getByTestId('vault-file').setInputFiles(pdf('first'));
    await dialog(page).getByRole('button', { name: 'Hand in', exact: true }).click();
    await expect(dialog(page)).toHaveCount(0);
    await reject();
    await page.reload();
    await page.getByRole('button', { name: 'Hand in a new file' }).click();
    await page.getByTestId('vault-file').setInputFiles(pdf('second'));
    await dialog(page).getByRole('button', { name: 'Hand in', exact: true }).click();
    await expect(dialog(page)).toHaveCount(0);
    await reject();
    await page.reload();
    await page.getByRole('button', { name: 'Versions of the file' }).click();
    await expect(dialog(page).getByRole('listitem')).toHaveCount(2);
    await dialog(page).getByRole('button', { name: 'Bring back version 1, first.pdf' }).click();
    await accessible(page, 'versions of a file');
    await shot(page, 'missing-functions-versions');
    await dialog(page).getByRole('button', { name: 'Make it the newest' }).click();
    await expect(dialog(page).getByRole('listitem')).toHaveCount(3);
    await dialog(page).getByRole('button', { name: 'Close', exact: true }).last().click();
    await page.getByRole('button', { name: 'Hand in a new file' }).click();
    await expect(dialog(page).getByText(/On file and not handed in yet: first\.pdf/)).toBeVisible();
    await dialog(page).getByRole('button', { name: 'Hand in', exact: true }).click();
    await expect(dialog(page)).toHaveCount(0);
    await expect(page.getByRole('button', { name: 'Hand in a new file' })).toHaveCount(0);
    await urduOnAPhone(member, 'my-documents', 'میری دستاویزات');
    noProblems(page);
  });
});
