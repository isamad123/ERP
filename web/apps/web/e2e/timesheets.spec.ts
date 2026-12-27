// Project timesheets end to end (slice S1.90; FR-HRM-ATT-22, FR-XM-05, FR-XM-32): real API host, real access engine with the shipped roles, real workflow engine and PostgreSQL. Nothing is there until the
// company switches it on; HR makes a client, a project and a task; an employee writes last week with the keyboard alone and sends it; HR, who decides where there is no line manager, sees the hours in
// the approvals inbox and approves; the report counts them; the employee corrects the locked week; the grid holds at 360 pixels and right to left in Urdu.
import { expect, test, type Page } from '@playwright/test';
import { accessible, display, fitsWidth, mainText, menuEntries, noProblems, person, server, shot } from './support';

const SWITCH = 'hrm.att.timesheets_enabled';
test.afterAll(async () => { await server.clearSetting(SWITCH); });

async function make(page: Page, button: string, code: string, name: string, more?: (dialog: ReturnType<Page['getByRole']>) => Promise<void>) {
  await page.getByRole('button', { name: button, exact: true }).click();
  const dialog = page.getByRole('dialog', { name: button });
  await dialog.getByRole('textbox', { name: /^Code/ }).fill(code);
  await dialog.getByRole('textbox', { name: /^Name in English/ }).fill(name);
  if (more) await more(dialog);
  await dialog.getByRole('button', { name: 'Save' }).click();
  await expect(dialog).toHaveCount(0);
}

/** Scrolled at 360 pixels, the project's name stays readable above the cells, and the cell being written stands clear of it, wherever the keyboard goes (R-2795). */
async function onTop(page: Page) {
  const cells = page.locator('input[data-cell]');
  const topmost = (selector: string, n: number) => page.evaluate(([css, i]) => {
    const element = document.querySelectorAll(css as string)[i as number]!;
    const box = element.getBoundingClientRect();
    return [0.1, 0.5, 0.9].every((part) => element.contains(document.elementFromPoint(box.left + box.width * part, box.top + box.height / 2)));
  }, [selector, n] as const);
  // A message ("The week is saved") lies over the bottom of a small window for some seconds: gone first (R-2801). A pointer resting on it would keep it.
  await page.mouse.move(0, 0);
  await expect(page.locator('.erp-toast')).toHaveCount(0, { timeout: 20_000 });
  await cells.nth(6).scrollIntoViewIfNeeded();
  await cells.nth(6).focus();
  for (let n = 6; n >= 0; n--) {
    await expect(cells.nth(n)).toBeFocused();
    expect([n, await topmost('input[data-cell]', n), await topmost('.erp-ts-table tbody th', 0)]).toEqual([n, true, true]);
    if (n > 0) await page.keyboard.press(await page.evaluate(() => (document.documentElement.dir === 'rtl' ? 'ArrowRight' : 'ArrowLeft')));
  }
  await cells.nth(6).focus();
}

test('FR_HRM_ATT_22 FR_XM_05 FR_XM_32 a week of project hours from the first project to the report and its correction', async ({ browser }) => {
  test.setTimeout(240_000);
  await server.clearSetting(SWITCH); // whatever ran before
  const staff = await person(browser, { permissions: [], baselineRole: 'employee', displayName: 'Tania Time' });
  await server.attendanceSeed(staff.username);
  const hr = await person(browser, { permissions: ['org.companies.read'], baselineRole: 'hr_admin', displayName: 'Hina HR' });
  const run = Date.now().toString(36).slice(-5).toUpperCase();

  // Off: no menu entry and no page.
  expect(await menuEntries(staff.page)).not.toContain('Timesheets');
  await staff.page.goto('/timesheets');
  await expect(staff.page.getByRole('heading', { name: 'Page not found' })).toBeVisible();
  await server.setting(SWITCH, 'true');

  const page = hr.page;
  await page.goto('/timesheets?tab=projects');
  await make(page, 'New client', `ACME-${run}`, `Acme ${run}`);
  await make(page, 'New project', `WEB-${run}`, `Website ${run}`, async (dialog) => {
    await dialog.getByRole('combobox', { name: 'Client' }).fill(run);
    await page.getByRole('option', { name: new RegExp(`Acme ${run}`) }).click();
    await dialog.getByText('New rows start as billable').click();
  });
  await page.getByRole('button', { name: `Tasks (0): WEB-${run}` }).click();
  await make(page, 'New task', 'DESIGN', 'Design');
  await expect(page.getByRole('dialog').getByRole('row', { name: /DESIGN/ })).toBeVisible();
  await page.getByRole('button', { name: 'Done' }).click();
  await accessible(page, 'timesheet projects en');
  await shot(page, 'timesheets-projects-en-1280');

  // The employee: the arrow keys and F2 are enough.
  const mine = staff.page;
  await mine.goto('/');
  const entry = mine.getByRole('navigation', { name: 'Main menu' }).getByRole('link', { name: 'Timesheets' });
  await entry.click();
  // The same week under another address keeps what was typed (R-2799); another week asks.
  await mine.getByRole('combobox', { name: 'Project' }).fill(run);
  await mine.getByRole('option', { name: new RegExp(`Website ${run}`) }).click();
  await mine.getByRole('button', { name: 'Add row' }).click();
  await mine.locator('input[data-cell]:focus').fill('2');
  await mine.getByRole('button', { name: 'This week' }).click();
  await expect(mine).toHaveURL(/week=/);
  await expect(mine.getByRole('row', { name: /Website/ }).getByRole('textbox').first()).toHaveValue('2:00');
  await entry.click();
  await expect(mine).toHaveURL(/\/timesheets$/);
  await expect(mine.getByRole('row', { name: /Website/ }).getByRole('textbox').first()).toHaveValue('2:00');
  await mine.getByRole('button', { name: 'Previous week' }).click();
  await mine.getByRole('alertdialog').getByRole('button', { name: 'Leave without saving' }).click();
  const week = mine.locator('main h2').first();
  await expect(mine).toHaveURL(/week=/);
  await expect(week).toContainText(' to ');
  await mine.getByRole('combobox', { name: 'Project' }).fill(run);
  await mine.getByRole('option', { name: new RegExp(`Website ${run}`) }).click();
  await mine.getByRole('button', { name: 'Add row' }).click();
  const cells = mine.locator('input[data-cell]');
  await expect(cells).toHaveCount(7);
  await expect(cells.nth(0)).toBeFocused(); // the new row takes the keyboard (R-2796)
  await mine.keyboard.type('7,5');
  await mine.keyboard.press('F2');
  await mine.keyboard.type('Start page');
  await mine.keyboard.press('Escape');
  await mine.keyboard.press('ArrowRight');
  await expect(cells.nth(1)).toBeFocused();
  await mine.keyboard.type('0:20');
  await mine.keyboard.press('Enter');
  await expect(cells.nth(0)).toHaveValue('7:30');
  await accessible(mine, 'timesheet grid en');
  await shot(mine, 'timesheets-grid-en-1280');
  await mine.getByRole('button', { name: 'Send for approval' }).click();
  await expect(mine.getByText('Waiting for approval')).toBeVisible();
  await expect(mine.getByRole('button', { name: 'Take the week back' })).toBeFocused();
  await expect(cells).toHaveCount(0);

  // The approver sees the hours in the inbox and decides there.
  await page.goto('/approvals');
  await page.getByRole('grid', { name: 'Requests' }).getByRole('button', { name: /Timesheet of/ }).click();
  const card = page.getByRole('region', { name: 'Timesheet', exact: true });
  await expect(card.getByText('7:50').first()).toBeVisible();
  await expect(card.getByText('Start page')).toBeVisible();
  await accessible(page, 'timesheet approval en');
  await shot(page, 'timesheets-approval-en-1280');
  await page.getByRole('button', { name: 'Approve', exact: true }).click();
  const confirm = page.getByRole('dialog').or(page.getByRole('alertdialog'));
  await confirm.getByRole('button', { name: 'Approve' }).click();
  await expect(confirm).toHaveCount(0);

  // The report holds the approved hours, all of them billable.
  await page.goto('/timesheets?tab=reports');
  const from = page.getByRole('group', { name: 'From' });
  for (const [part, digits] of [['month', '01'], ['day', '01'], ['year', '2026']] as const) {
    await from.getByRole('spinbutton', { name: new RegExp(`^${part},`, 'i') }).click();
    await page.keyboard.type(digits);
  }
  const line = page.getByRole('row', { name: new RegExp(`Website ${run}`) });
  await expect(line).toContainText('7:50');
  await expect(line).toContainText('100%');
  await accessible(page, 'timesheet report en');
  await shot(page, 'timesheets-report-en-1280');
  await line.getByRole('button', { name: /Show entries/ }).click();
  await expect(page.getByRole('cell', { name: 'Start page' })).toBeVisible();
  noProblems(page);

  // Locked for its person, until a correction with a reason; unsaved hours are not lost by a wrong step.
  await mine.reload();
  await mine.getByRole('button', { name: 'Correct this week' }).click();
  await mine.getByRole('textbox', { name: /What was wrong/ }).fill('Tuesday was an hour');
  await mine.getByRole('button', { name: 'Start the correction' }).click();
  await expect(cells.nth(0)).toBeFocused();
  await cells.nth(1).fill('1');
  const written = await week.innerText();
  await mine.getByRole('button', { name: 'Next week' }).click();
  await mine.getByRole('alertdialog').getByRole('button', { name: 'Save and go on' }).click();
  await expect(week).not.toHaveText(written);
  await expect(week).toContainText(' to ');
  await mine.goBack(); // the same visit again (R-2799)
  await expect(week).toHaveText(written);
  await expect(cells.nth(1)).toHaveValue('1:00');
  await mine.goForward();
  await expect(week).not.toHaveText(written);
  await expect(week).toContainText(' to ');
  await mine.getByRole('button', { name: 'Previous week' }).click();
  await expect(cells.nth(1)).toHaveValue('1:00');

  // 360 pixels: the grid scrolls inside its own region; Urdu runs the other way.
  await mine.setViewportSize({ width: 360, height: 800 });
  await fitsWidth(mine);
  await onTop(mine);
  await shot(mine, 'timesheets-grid-en-360');
  await display(staff.context, { language: 'ur' });
  await mine.reload();
  await expect(cells).toHaveCount(7);
  expect(await mine.evaluate(() => document.documentElement.dir)).toBe('rtl');
  expect(await mainText(mine)).toContain('منظوری کے لیے بھیجیں');
  await fitsWidth(mine);
  await onTop(mine);
  await cells.nth(0).focus();
  await mine.keyboard.press('ArrowLeft');
  await expect(cells.nth(1)).toBeFocused();
  await accessible(mine, 'timesheet grid ur 360');
  await shot(mine, 'timesheets-grid-ur-360');
  await mine.setViewportSize({ width: 1280, height: 900 });
  await shot(mine, 'timesheets-grid-ur-1280');
  noProblems(mine);
  await Promise.all([staff.context.close(), hr.context.close()]);
});
