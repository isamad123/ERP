// Project timesheets (slice S1.90; FR-HRM-ATT-22, FR-XM-05, FR-XM-32): the grid by keyboard, what is sent, a refusal at its cell, another window, taking back and correcting, unsaved hours, the read
// view with what a correction changes, the reports with their drill-down, the lists, off and denied, Urdu.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, fireEvent, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import axe from 'axe-core';
import type { MyWeekView, OwnSheet, SheetEntry } from '../../api/timesheets';
import { COMPANY, json, posts, problem, sent, serve, shell, show, showRouted } from './expense-test-kit';
import TimesheetApprovalCard from './timesheets-approval-card';
import TimesheetsScreen from './timesheets';

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

const DAYS = Array.from({ length: 7 }, (_, i) => ({ date: `2026-12-${14 + i}`, open: true, attendanceMinutes: i === 0 ? 485 : null }));
const WEB = { id: 'p1', code: 'WEB', name: { en: 'Website', ur: 'ویب سائٹ' }, clientName: { en: 'Acme' }, firstDay: null, lastDay: null, billable: true, bookable: true, tasks: [{ id: 't1', code: 'DES', name: { en: 'Design' }, open: true }] };
const OWN = { id: 'p2', code: 'OWN', name: { en: 'Office move' }, clientName: null, firstDay: null, lastDay: '2026-12-15', billable: false, bookable: true, tasks: [] };
const e = (date: string, minutes: number, extra: Partial<SheetEntry> = {}): SheetEntry => ({ date, projectId: 'p1', taskId: null, billable: true, minutes, note: null, ...extra });
const sheet = (extra: Partial<OwnSheet> = {}): OwnSheet => ({ id: 's1', versionNo: 1, status: 'draft', rowVersion: 3, correctionReason: null, returnNote: null, submittedAt: null, approvedAt: null, instanceId: null, entries: [e('2026-12-14', 450, { note: 'Header' })], ...extra });
const view = (extra: Partial<MyWeekView> = {}): MyWeekView => ({
  enabled: true, employmentId: 'e1', companyId: COMPANY, employments: [{ id: 'e1', employeeNo: 'E-1', companyId: COMPANY }], weekStart: '2026-12-14', weekEnd: '2026-12-20', today: '2026-12-21', days: DAYS, attendanceShown: true,
  limits: { dayMinutes: 600, weekMinutes: null }, sheet: sheet(), before: null, projects: [WEB, OWN], versions: [], ...extra,
});
const ME = ['hrm.timesheets.create', 'hrm.timesheets.read'];
const open = (permissions = ME, path = '/timesheets?week=2026-12-14', locale: 'en' | 'ur' = 'en') => showRouted('/timesheets/*', <TimesheetsScreen />, shell(permissions), path, locale);
const cell = (name: RegExp) => screen.getByRole('textbox', { name }) as HTMLInputElement;
async function accessible() {
  const found = (await axe.run(document.querySelector('.erp-page') ?? document.body, { rules: { 'color-contrast': { enabled: false }, region: { enabled: false } } })).violations.filter((v) => v.impact === 'serious' || v.impact === 'critical');
  expect(found.map((v) => `${v.id}: ${v.nodes[0]?.html ?? ""}`)).toEqual([]);
}

describe('FR-HRM-ATT-22 my week', () => {
  it('is written with the keyboard alone and sent as exact minutes', async () => {
    serve((method) => (method === 'PUT' ? json(view({ sheet: sheet({ status: 'submitted', rowVersion: 4, instanceId: 'w1' }) })) : json(view())));
    open();
    const user = userEvent.setup();
    const monday = await screen.findByRole('textbox', { name: /Website, Monday.* with a note/ }) as HTMLInputElement;
    expect([monday.value, screen.getByRole('row', { name: /Attendance/ }).textContent]).toEqual(['7:30', expect.stringContaining('8:05')]);
    await user.click(monday);
    await user.keyboard('{ArrowRight}');
    expect(document.activeElement).toBe(cell(/^Website, Tuesday/));
    await user.keyboard('1,5{F2}');
    expect(document.activeElement).toBe(cell(/^Note: Website, Tuesday/));
    await user.keyboard('Footer{Escape}');
    expect(document.activeElement).toBe(cell(/^Website, Tuesday/));
    expect(cell(/^Website, Tuesday/).value).toBe('1:30');
    await accessible();
    await user.click(screen.getByRole('button', { name: 'Send for approval' }));
    await waitFor(() => expect(posts()).toHaveLength(1));
    expect(posts()[0]?.body).toEqual({ employmentId: 'e1', rowVersion: 3, submit: true, entries: [e('2026-12-14', 450, { note: 'Header' }), e('2026-12-15', 90, { note: 'Footer' })] });
    expect(await screen.findByRole('button', { name: 'Take the week back' })).toBeTruthy(); // it waits now: nothing to type any more
    expect(screen.queryByRole('textbox')).toBeNull();
  });

  it('adds a row with the project\'s own billable mark, closes the days outside the project and warns above the day limit', async () => {
    serve(() => json(view()));
    open();
    const user = userEvent.setup();
    await user.type(await screen.findByRole('combobox', { name: /^Project/ }), 'office');
    await user.click(await screen.findByRole('option', { name: /Office move/ }));
    await user.click(screen.getByRole('button', { name: 'Add row' }));
    const row = screen.getByRole('row', { name: /Office move/ });
    expect((within(row).getByRole('checkbox') as HTMLInputElement).checked).toBe(false);
    expect([cell(/^Office move, Tuesday/).disabled, cell(/^Office move, Wednesday/).disabled]).toEqual([false, true]); // it ends on Tuesday
    await user.type(cell(/^Office move, Monday/), '3');
    await user.tab();
    expect(screen.getByRole('status').textContent).toMatch(/Monday.*more than the hours your company allows in a day/);
    await user.click(screen.getByRole('button', { name: /Remove the row Office move/ }));
    expect(screen.queryByRole('row', { name: /Office move/ })).toBeNull();
  });

  it('R-2796 keeps the place of the keyboard when a row comes or goes, when the week is sent and when it is taken back', async () => {
    let status: OwnSheet['status'] = 'draft';
    const now = () => view({ sheet: sheet({ status, rowVersion: status === 'draft' ? 3 : 4, instanceId: status === 'draft' ? null : 'w1' }) });
    serve((method, url) => { if (method === 'PUT') status = 'submitted'; if (url.includes('withdraw')) status = 'draft'; return json(now()); });
    open();
    const user = userEvent.setup();
    const focused = () => document.activeElement?.getAttribute('aria-label') ?? document.activeElement?.textContent;
    for (const name of ['Office move', 'Website']) {
      await user.type(await screen.findByRole('combobox', { name: /^Project/ }), name);
      await user.click(await screen.findByRole('option', { name: new RegExp(name) }));
      await user.click(screen.getByRole('button', { name: 'Add row' }));
      expect(focused()).toMatch(new RegExp(`^${name}, Monday`));
    }
    expect((document.activeElement as HTMLInputElement).value).toBe(''); // the second Website row, not the first
    await user.click(screen.getByRole('button', { name: /Remove the row Office move/ }));
    expect(focused()).toMatch(/Remove the row Website/); // the row that took its place
    await user.keyboard('{Enter}');
    expect(document.activeElement).toBe(screen.getByRole('combobox', { name: /^Project/ })); // it was the last one
    await user.click(screen.getByRole('button', { name: 'Send for approval' }));
    await waitFor(() => expect(focused()).toBe('Take the week back'));
    await user.keyboard('{Enter}');
    await waitFor(() => expect(focused()).toMatch(/^Website, Monday/));
  });

  it('R-2797 warns above a limit set since only where a correction grows what was approved', async () => {
    serve(() => json(view({ limits: { dayMinutes: 480, weekMinutes: 480 }, sheet: sheet({ versionNo: 2, entries: [e('2026-12-14', 600)] }), before: [e('2026-12-14', 600)] })));
    open();
    const user = userEvent.setup();
    const monday = await screen.findByRole('textbox', { name: /^Website, Monday/ });
    const says = () => screen.getByRole('status').textContent;
    expect(says()).toBe('');
    await user.clear(monday);
    await user.type(monday, '9');
    await user.tab();
    expect(says()).toBe('');
    await user.clear(monday);
    await user.type(monday, '10:01');
    await user.tab();
    expect(says()).toMatch(/more than the hours your company allows in a day.*more than the hours your company allows in a week/);
  });

  it('puts a refusal at its cell and keeps what was typed', async () => {
    serve((method) => (method === 'PUT' ? problem('errors.data.invalid_request', 400, { 'entries[1].projectId': ['errors.hrm.timesheet.project_closed'] }) : json(view())));
    open();
    const user = userEvent.setup();
    await user.type(await screen.findByRole('textbox', { name: /^Website, Tuesday/ }), 'abc');
    await user.click(screen.getByRole('button', { name: 'Save draft' }));
    expect(posts()).toHaveLength(0); // what cannot be read is not sent
    const tuesday = cell(/^Website, Tuesday/);
    await waitFor(() => expect(document.activeElement).toBe(tuesday));
    await user.clear(tuesday);
    await user.type(tuesday, '2');
    await user.click(screen.getByRole('button', { name: 'Save draft' }));
    await waitFor(() => expect(tuesday.getAttribute('aria-invalid')).toBe('true'));
    expect(document.getElementById(tuesday.getAttribute('aria-describedby') ?? '')?.textContent).toMatch(/Tuesday.*closed and takes no new hours/);
    expect(tuesday.value).toBe('2:00');
  });

  it('does not overwrite another window: the refusal offers the saved week', async () => {
    let version = 3;
    serve((method) => { if (method === 'PUT') { version = 9; return problem('errors.data.concurrency_conflict', 409); } return json(view({ sheet: sheet({ rowVersion: version, entries: [e('2026-12-14', version * 60)] }) })); });
    open();
    const user = userEvent.setup();
    const monday = await screen.findByRole('textbox', { name: /^Website, Monday/ });
    await user.clear(monday);
    await user.type(monday, '5');
    await user.click(screen.getByRole('button', { name: 'Save draft' }));
    await user.click(await screen.findByRole('button', { name: 'Load the saved week' }));
    await waitFor(() => expect(cell(/^Website, Monday/).value).toBe('9:00'));
  });

  it('asks before unsaved hours are left behind, and goes on once they are saved', async () => {
    serve((method, url) => (method === 'PUT' ? json(view({ sheet: sheet({ rowVersion: 4 }) })) : json(url.includes('2026-12-21') ? view({ weekStart: '2026-12-21', weekEnd: '2026-12-27', sheet: null }) : view())));
    const router = open();
    const user = userEvent.setup();
    await user.type(await screen.findByRole('textbox', { name: /^Website, Tuesday/ }), '1');
    const leaving = new Event('beforeunload', { cancelable: true });
    window.dispatchEvent(leaving);
    expect(leaving.defaultPrevented).toBe(true);
    await user.click(screen.getByRole('button', { name: 'Next week' }));
    await user.click(within(await screen.findByRole('alertdialog')).getByRole('button', { name: 'Stay' }));
    expect([router.state.location.search, cell(/^Website, Tuesday/).value]).toEqual(['?week=2026-12-14', '1:00']);
    await user.click(screen.getByRole('button', { name: 'Next week' }));
    await user.click(within(await screen.findByRole('alertdialog')).getByRole('button', { name: 'Save and go on' }));
    await waitFor(() => expect(router.state.location.search).toBe('?week=2026-12-21'));
    expect(posts()).toHaveLength(1);
  });

  it('R-2799 the same week under another address asks nothing and keeps what was typed', async () => {
    const now = new Intl.DateTimeFormat('en-CA', { timeZone: shell(ME).me.timeZone }).format(new Date());
    const at = (n: number) => new Date(Date.parse(`${now}T00:00:00Z`) + n * 86_400_000).toISOString().slice(0, 10);
    const week = (from: number, extra: Partial<MyWeekView> = {}) => view({ weekStart: at(from), weekEnd: at(from + 6), today: now, days: DAYS.map((d, i) => ({ ...d, date: at(from + i) })), limits: { dayMinutes: null, weekMinutes: null }, ...extra });
    let version = 3;
    const reads: string[] = [];
    serve((method, url) => {
      if (method === 'PUT') { version++; return json(week(-3, { sheet: sheet({ rowVersion: version, entries: [e(at(-3), 60)] }) })); }
      reads.push(url);
      return json(url.includes(at(-4)) ? week(-10, { sheet: null }) : week(-3, { sheet: sheet({ rowVersion: version, entries: [e(at(-3), version === 3 ? 450 : 60)] }) }));
    });
    const router = open(ME, '/timesheets');
    const user = userEvent.setup();
    const first = async () => (await screen.findAllByRole('textbox', { name: /^Website/ }))[0] as HTMLInputElement;
    await user.clear(await first());
    await user.type(await first(), '1');
    const same = async () => {
      expect(screen.queryByRole('alertdialog')).toBeNull();
      expect(screen.queryByText('Loading the week')).toBeNull();
      expect((await first()).value).toMatch(/^1(:00)?$/);
      expect((await first()).closest('[hidden]')).toBeNull();
    };
    // "This week", any other day of it, its employment named, and the menu entry again.
    await user.click(screen.getByRole('button', { name: 'This week' }));
    await waitFor(() => expect(router.state.location.search).toBe(`?week=${now}`));
    await same();
    for (const to of [`/timesheets?week=${at(-3)}`, `/timesheets?week=${at(3)}&person=e1`, '/timesheets?tab=mine', '/timesheets']) {
      await act(() => router.navigate(to));
      expect(`${router.state.location.pathname}${router.state.location.search}`).toBe(to);
      await same();
    }
    expect(reads).toHaveLength(1);
    // Another week still asks; saved on the way out, it goes on, and the way back is open too.
    await user.click(screen.getByRole('button', { name: 'Previous week' }));
    await user.click(within(await screen.findByRole('alertdialog')).getByRole('button', { name: 'Save and go on' }));
    await waitFor(() => expect(router.state.location.search).toBe(`?week=${at(-4)}`));
    expect(posts()).toHaveLength(1);
    await user.click(await screen.findByRole('button', { name: 'This week' }));
    await same();
    // Without saving: the other week comes, and this one afterwards as it was stored.
    await user.clear(await first());
    await user.type(await first(), '5');
    await user.click(screen.getByRole('button', { name: 'Previous week' }));
    await user.click(within(await screen.findByRole('alertdialog')).getByRole('button', { name: 'Leave without saving' }));
    await waitFor(() => expect(router.state.location.search).toBe(`?week=${at(-4)}`));
    await user.click(await screen.findByRole('button', { name: 'This week' }));
    await same();
    expect(posts()).toHaveLength(1);
  });

  it('R-2799 the Back button brings the week left before, after a plain step and after "Save and go on"', async () => {
    const next = { weekStart: '2026-12-21', weekEnd: '2026-12-27', days: DAYS.map((d, i) => ({ ...d, date: `2026-12-${21 + i}` })), sheet: sheet({ entries: [e('2026-12-21', 240)] }) };
    serve((method, url) => (method === 'PUT' ? json(view({ sheet: sheet({ rowVersion: 4 }) })) : json(url.includes('2026-12-21') ? view(next) : view())));
    const router = open();
    const user = userEvent.setup();
    const shown = async (search: string, hours: string) => {
      await waitFor(() => expect(router.state.location.search).toBe(search));
      await waitFor(() => expect(cell(/^Website, Monday/).value).toBe(hours));
      expect(screen.queryByText('Loading the week')).toBeNull();
      expect(cell(/^Website, Monday/).closest('[hidden]')).toBeNull();
    };
    await shown('?week=2026-12-14', '7:30');
    for (const typed of [false, true]) {
      if (typed) await user.type(cell(/^Website, Tuesday/), '1');
      await user.click(screen.getByRole('button', { name: 'Next week' }));
      if (typed) await user.click(within(await screen.findByRole('alertdialog')).getByRole('button', { name: 'Save and go on' }));
      await shown('?week=2026-12-21', '4:00');
      await act(() => router.navigate(-1));
      await shown('?week=2026-12-14', '7:30');
      await act(() => router.navigate(1));
      await shown('?week=2026-12-21', '4:00');
      await act(() => router.navigate(-1));
      await shown('?week=2026-12-14', '7:30');
    }
  });

  it('copies last week without its notes', async () => {
    serve((_, url) => json(url.includes('2026-12-13') ? view({ weekStart: '2026-12-07', sheet: sheet({ entries: [e('2026-12-08', 120, { note: 'old', taskId: 't1' }), e('2026-12-11', 60, { projectId: 'p2', billable: false })] }) }) : view()));
    open();
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Copy last week' }));
    expect((await screen.findByRole('textbox', { name: /^Website, Design, Tuesday/ }) as HTMLInputElement).value).toBe('2:00');
    expect(await screen.findByText(/1 cell copied from last week. 1 row was left out/)).toBeTruthy();
    expect(screen.queryByRole('textbox', { name: /Design, Tuesday.*with a note/ })).toBeNull();
  });

  it('FR-XM-05 an approved week is read only and corrected by a new version with a reason', async () => {
    const approved = view({ sheet: sheet({ status: 'approved' }) });
    serve((method) => json(method === 'POST' ? view({ sheet: sheet({ id: 's2', versionNo: 2, correctionReason: 'Wrong client' }), before: [e('2026-12-14', 450)] }) : approved));
    open();
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Correct this week' }));
    expect(screen.queryByRole('textbox', { name: /Website/ })).toBeNull();
    const dialog = screen.getByRole('dialog');
    await user.type(within(dialog).getByRole('textbox', { name: /What was wrong/ }), 'Wrong client');
    await user.click(within(dialog).getByRole('button', { name: 'Start the correction' }));
    expect(await screen.findByRole('textbox', { name: /^Website, Monday/ })).toBeTruthy();
    expect(posts()[0]).toMatchObject({ url: '/api/hrm/my/timesheets/2026-12-14/correction', body: { employmentId: 'e1', reason: 'Wrong client' } });
    expect(screen.getByRole('button', { name: 'Give up the correction' })).toBeTruthy();
  });

  it('ends the request of a returned correction before it is given up', async () => {
    serve(() => json(view({ sheet: sheet({ versionNo: 2, instanceId: 'w9', returnNote: 'Monday is wrong' }) })));
    open();
    expect(await screen.findByText('Monday is wrong')).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: 'Give up the correction' }));
    await waitFor(() => expect(posts().map((c) => c.url)).toEqual(['/api/wf/instances/w9/withdraw', '/api/hrm/my/timesheets/2026-12-14/give-up']));
  });

  it('shows what stands when the company is switched off, and says when there is no employment', async () => {
    serve(() => json(view({ enabled: false })));
    open();
    expect(await screen.findByText('Timesheets are switched off for your company')).toBeTruthy();
    expect([screen.queryByRole('textbox'), screen.queryByRole('button', { name: /Correct|Send|Save/ })]).toEqual([null, null]);
    expect(screen.getByRole('table', { name: 'Hours of the week' }).textContent).toContain('7:30');
    cleanup();
    serve(() => problem('errors.hrm.timesheet.no_employment', 409));
    open();
    expect(await screen.findByText('You have no timesheet')).toBeTruthy();
  });

  it('works in Urdu, where the right arrow goes to the day before', async () => {
    serve(() => json(view()));
    open(ME, '/timesheets?week=2026-12-14', 'ur');
    const inputs = await waitFor(() => { const all = [...document.querySelectorAll<HTMLInputElement>('input[data-cell]')]; expect(all).toHaveLength(7); return all; });
    document.querySelector('table')!.style.direction = 'rtl'; // jsdom does not work the direction out from the page
    inputs[1]?.focus();
    fireEvent.keyDown(inputs[1]!, { key: 'ArrowRight' });
    expect(document.activeElement).toBe(inputs[0]);
    expect(screen.getByRole('button', { name: 'منظوری کے لیے بھیجیں' })).toBeTruthy();
    await accessible();
  });
});

const REPORT = { code: 'hours', total: 2, offset: 0, minutes: 660, billableMinutes: 360, billableShare: 0.5455, items: [
  { id: 'c1', code: 'ACME', name: { en: 'Acme' }, period: '2026-12-14', periodEnd: '2026-12-20', minutes: 460, billableMinutes: 360, billableShare: 0.7826 },
  { id: null, code: null, name: null, period: null, periodEnd: null, minutes: 200, billableMinutes: 0, billableShare: 0 }] };

describe('FR-HRM-ATT-22 what others see', () => {
  it('shows the approver the week and what a correction changes', async () => {
    serve(() => json({ ...view({ before: [e('2026-12-14', 450), e('2026-12-16', 60)] }), employeeNo: 'E-1', name: 'Mona Me', sheet: sheet({ status: 'submitted', versionNo: 2, correctionReason: 'Two hours less', entries: [e('2026-12-14', 330, { note: 'Header' })] }) }));
    const { container } = show(<TimesheetApprovalCard documentId="s2" documentType="hrm.timesheet" companyId={COMPANY} instanceId="w1" requesterUserId="u2" />, shell(['hrm.timesheets.read']));
    expect(await screen.findByText('Two hours less')).toBeTruthy();
    const row = screen.getByRole('row', { name: /Website/ });
    expect(row.textContent).toMatch(/5:30.*was .*7:30/);
    expect(row.textContent).toMatch(/was .*1:00/); // an hour that is no longer there
    expect(container.textContent).toContain('Header');
    expect(within(container).queryByRole('button')).toBeNull(); // the decision is the inbox's own
  });

  it('opens the entries behind a line of the report with the same filter, narrowed to the line', async () => {
    serve((_, url) => json(url.includes('/entries') ? { ...REPORT, total: 1, items: [{ id: 'n1', timesheetId: 's1', date: '2026-12-14', employeeNo: 'E-1', name: 'Mona Me', project: { code: 'WEB', name: { en: 'Website' } }, client: { code: 'ACME', name: { en: 'Acme' } }, task: null, billable: true, minutes: 460, note: 'Header', approved: true }] } : REPORT));
    open(['hrm.timesheet_reports.read'], '/timesheets');
    expect((await screen.findByRole('row', { name: /Acme/ })).textContent).toMatch(/7:40.*6:00.*78.26%/);
    expect(screen.getByRole('row', { name: /Own work, no client/ })).toBeTruthy();
    expect(screen.queryByRole('button', { name: /Export/ })).toBeNull(); // not without the right to export
    await userEvent.click(screen.getByRole('button', { name: /Show entries of Own work/ }));
    await waitFor(() => expect(sent[sent.length - 1]?.url).toContain('/timesheet-reports/entries?'));
    expect(await screen.findByRole('cell', { name: 'Header' })).toBeTruthy();
    expect(screen.getByRole('button', { name: /Own work, no client. Show all/ })).toBeTruthy();
  });

  it('keeps the lists: a refused change is told in words, and people are named one by one', async () => {
    const row = { companyId: COMPANY, isActive: true, rowVersion: 2 };
    const p = { ...row, id: 'p1', code: 'WEB', nameI18n: { en: 'Website' }, clientId: 'c1', firstDay: null, lastDay: null, openTo: 'members', billableDefault: true };
    serve((method, url) => (method === 'PUT' && url.endsWith('/members') ? json({ projectId: 'p1', rowVersion: 3, people: [] }) : method === 'PUT' ? new Response(JSON.stringify({ title: 'errors.data.rule', status: 400, detail: 'ck_timesheet_lists_rules' }), { status: 400 })
      : url.includes('/members') ? json({ projectId: 'p1', rowVersion: 2, people: [{ employmentId: 'e1', employeeNo: 'E-1', name: 'Mona Me' }] })
        : json({ next: null, items: url.includes('clients') ? [{ ...row, id: 'c1', code: 'ACME', nameI18n: { en: 'Acme' } }] : url.includes('tasks') ? [] : [p, { ...p, id: 'p9', code: 'OLD', isActive: false }] })));
    open(['hrm.timesheet_projects', 'hrm.timesheet_clients', 'hrm.timesheet_project_tasks'].flatMap((x) => [`${x}.read`, `${x}.create`, `${x}.update`]), '/timesheets');
    const user = userEvent.setup();
    expect((await screen.findByRole('row', { name: /WEB/ })).textContent).toContain('Named people only');
    expect(screen.queryByText('OLD')).toBeNull(); // closed ones only when asked for
    await accessible();
    await user.click(screen.getByRole('button', { name: 'Change WEB' }));
    await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Save' }));
    expect(await within(screen.getByRole('dialog')).findByText(/its client cannot change/)).toBeTruthy();
    await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Cancel' }));
    await user.click(screen.getByRole('button', { name: 'People of WEB' }));
    await user.click(await screen.findByRole('button', { name: 'Remove E-1' }));
    await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(posts()[1]).toMatchObject({ url: '/api/hrm/timesheet-projects/p1/members', body: { employmentIds: [], rowVersion: 2 } }));
  });

  it('says so when nothing here is for the person, and when a week is not theirs to see', async () => {
    serve(() => problem('errors.data.not_found', 404));
    open([], '/timesheets');
    expect(await screen.findByText('You cannot see this')).toBeTruthy();
    cleanup();
    open(ME, '/timesheets/s9');
    expect(await screen.findByText('This week was not found')).toBeTruthy();
  });
});
