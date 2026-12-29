// Rosters of managers and HR (gap part G25; FR-HRM-ATT-07; R-3780 to R-3785): who gets a shift, a published roster, the copy to the next period, throwing a draft away, handing it to HR, and the page of planned shifts,
// which is shown the real answer of the server (tests/WebAnswers/planned-shifts.json).
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { Route, Routes } from 'react-router';
import { loadLocale, serverTextsReady } from '@erp/i18n';
import PLANNED from '../../../../../../tests/WebAnswers/planned-shifts.json';
import { COMPANY, json, sent, serve, shell, show } from './leave-test-kit';
import { nextPeriod } from './rosters-dialogs';
import RostersScreen from './rosters';
import MyShiftsScreen from './shifts-mine';

beforeAll(async () => { await serverTextsReady; await loadLocale('ur'); });
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

const ROSTER = { id: 'r1', companyId: COMPANY, name: 'April', orgUnitId: null, periodStart: '2026-04-01', periodEnd: '2026-04-30', publishedAt: null, publishedBy: null, readyAt: null, readyBy: null, copiedFromRosterId: null, status: 'draft', rowVersion: 3 };
const LINE = { id: 'l1', companyId: COMPANY, rosterId: 'r1', employmentId: 'e1', workDate: '2026-04-02', shiftId: 's1', dayType: 'working', rosterStatus: 'draft', reason: null, rowVersion: 1 };
const PERSON = { id: 'e2', personId: 'p2', employeeNo: 'E-2', companyId: COMPANY, status: 'active', person: { firstName: 'Sana', lastName: 'Iqbal' } };
const DONE = { people: 1, created: 21, replaced: 0, kept: 0, ownLeftOut: false, lockedDays: 0, plannedElsewhere: 0, outsideEmployment: 0, shiftNotInForce: 0 };
const MANAGER = ['hrm.rosters.read', 'hrm.rosters.create', 'hrm.rosters.update', 'hrm.employments.read'];
const HR = [...MANAGER, 'hrm.rosters.publish', 'hrm.rosters.amend', 'org.org_units.read', 'hrm.grades.read'];

function server(roster: Partial<typeof ROSTER>, change: () => Response = () => json(DONE)) {
  serve((method, url) => {
    if (method !== 'GET') return change();
    if (url.includes('/checks')) return json({ messages: [] });
    if (url.includes('/api/hrm/roster-lines')) return json({ items: [LINE], next: null });
    if (/\/api\/hrm\/rosters\/[^/?]+$/.test(url)) return json({ ...ROSTER, ...roster });
    if (url.includes('/api/hrm/rosters')) return json({ items: [], next: null });
    if (url.includes('/api/hrm/shifts')) return json({ items: [{ id: 's1', code: 'DAY', nameI18n: { en: 'Day' } }], next: null });
    if (url.includes('/api/hrm/employee-list')) return json({ items: [PERSON], next: null });
    if (url.includes('/api/hrm/grades')) return json({ items: [{ id: 'g5', code: 'G5', nameI18n: { en: 'Grade five' } }], next: null });
    if (url.includes('/custom-fields/')) return json({ fields: [] });
    return json({ items: [], holidays: [], next: null });
  });
}
const open = (permissions: string[]) => show(<Routes><Route path="/time/rosters/*" element={<RostersScreen />} /></Routes>, shell(permissions), '/time/rosters/r1');
const change = () => sent.find((s) => s.method !== 'GET');
async function choose(dialog: HTMLElement, name: RegExp, option: string) {
  await userEvent.click(within(dialog).getByRole('button', { name }));
  await userEvent.click(await screen.findByRole('option', { name: option }));
}

describe('G25 the copy of a roster', () => {
  it.each([
    ['2026-04-01', '2026-04-30', '2026-05-01', '2026-05-31'], // the 31st is not lost
    ['2027-01-01', '2027-01-31', '2027-02-01', '2027-02-28'],
    ['2026-11-01', '2026-12-31', '2027-01-01', '2027-02-28'],
    ['2026-03-02', '2026-03-08', '2026-03-09', '2026-03-15'],
    ['2026-03-26', '2026-04-25', '2026-04-26', '2026-05-26'],
  ])('FR-HRM-ATT-07 %s to %s goes to %s to %s, as the server counts', (from, to, start, end) => expect(nextPeriod(from, to)).toEqual({ start, end }));

  it('FR-HRM-ATT-07 shows both dates and sends them', async () => {
    server({}, () => json({ id: 'r2' }, 201));
    open(MANAGER);
    await userEvent.click(await screen.findByRole('button', { name: 'Copy forward' }));
    await userEvent.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(change()?.body).toEqual({ periodStart: '2026-05-01', periodEnd: '2026-05-31' }));
  });
});

describe('G25 who gets a shift', () => {
  it('FR-HRM-ATT-07 gives it to people chosen one by one', async () => {
    server({});
    open(MANAGER);
    await userEvent.click(await screen.findByRole('button', { name: 'Assign a shift' }));
    const dialog = await screen.findByRole('dialog');
    await choose(dialog, /^Shift|Shift$/, 'DAY Day');
    await choose(dialog, /Who/, 'Chosen people');
    expect((within(dialog).getByRole('button', { name: 'Save' }) as HTMLButtonElement).disabled).toBe(true);
    await userEvent.type(within(dialog).getByRole('combobox', { name: /Add a person/ }), 'sana');
    await userEvent.click(await screen.findByRole('option', { name: /Sana Iqbal/ }));
    expect(within(dialog).getByRole('button', { name: 'Take out Sana Iqbal' })).toBeTruthy();
    await userEvent.click(within(dialog).getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(change()?.body).toEqual({ shiftId: 's1', employmentIds: ['e2'], from: '2026-04-01', to: '2026-04-30', weeklyOff: true, replace: false }));
    expect(await screen.findByText('1 people, 21 days added, 0 kept.')).toBeTruthy();
  });

  it('FR-HRM-ATT-07 offers a grade only to whoever may read grades, and says which days were left out and why', async () => {
    server({}, () => json({ ...DONE, lockedDays: 2, plannedElsewhere: 3 }));
    open(HR);
    await userEvent.click(await screen.findByRole('button', { name: 'Assign a shift' }));
    const dialog = await screen.findByRole('dialog');
    await choose(dialog, /^Shift|Shift$/, 'DAY Day');
    await waitFor(() => expect(sent.some((s) => s.url.includes('/api/hrm/grades'))).toBe(true));
    await choose(dialog, /Who/, 'A grade');
    await choose(dialog, /^Grade|Grade$/, 'Grade five');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(change()?.body).toMatchObject({ gradeId: 'g5' }));
    expect(await screen.findByText(/2 days were left out because attendance is locked for them\. 3 days were left out because another published roster has them\./)).toBeTruthy();
    cleanup();
    server({});
    open(MANAGER);
    await userEvent.click(await screen.findByRole('button', { name: 'Assign a shift' }));
    await userEvent.click(within(await screen.findByRole('dialog')).getByRole('button', { name: /Who/ }));
    expect((await screen.findAllByRole('option')).map((o) => o.textContent)).toEqual(["Everyone in the roster's unit or company", 'Chosen people']);
  });

  it('FR-HRM-ATT-07 adds people to a published roster with a reason', async () => {
    server({ status: 'published' });
    open(HR);
    await userEvent.click(await screen.findByRole('button', { name: 'Add people' }));
    const dialog = await screen.findByRole('dialog');
    await choose(dialog, /^Shift|Shift$/, 'DAY Day');
    await userEvent.type(within(dialog).getByRole('combobox', { name: /Add a person/ }), 'sana');
    await userEvent.click(await screen.findByRole('option', { name: /Sana Iqbal/ }));
    expect((within(dialog).getByRole('button', { name: 'Save' }) as HTMLButtonElement).disabled).toBe(true);
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Reason/ }), 'Joined late');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(change()?.body).toMatchObject({ employmentIds: ['e2'], reason: 'Joined late' }));
  });
});

describe('G25 a draft', () => {
  it('FR-HRM-ATT-07 is thrown away after a question, with the version read', async () => {
    server({}, () => new Response(null, { status: 204 }));
    open(MANAGER);
    await userEvent.click(await screen.findByRole('button', { name: 'Throw away' }));
    await userEvent.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Throw away' }));
    await waitFor(() => expect(change()).toMatchObject({ method: 'DELETE', url: '/api/hrm/rosters/r1?rowVersion=3' }));
    expect(await screen.findByText('The draft was thrown away.')).toBeTruthy();
  });

  it('FR-HRM-ATT-07 stays as it is when no answer came, and is not said to be gone or kept', async () => {
    server({}, () => { throw new TypeError('network'); });
    open(MANAGER);
    await userEvent.click(await screen.findByRole('button', { name: 'Throw away' }));
    await userEvent.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Throw away' }));
    expect(await within(screen.getByRole('dialog')).findByText(/not known|no answer/i)).toBeTruthy();
    expect(screen.queryByText('The draft was thrown away.')).toBeNull();
  });

  it('FR-HRM-ATT-07 is handed to HR by a planner who may not publish, and HR sees it', async () => {
    server({});
    open(MANAGER);
    expect(await screen.findByRole('button', { name: 'Ready to publish' })).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Publish' })).toBeNull();
    await waitFor(() => expect((screen.getByRole('button', { name: 'Ready to publish' }) as HTMLButtonElement).disabled).toBe(false));
    await userEvent.click(screen.getByRole('button', { name: 'Ready to publish' }));
    await waitFor(() => expect(change()).toMatchObject({ method: 'POST', url: '/api/hrm/rosters/r1/ready', body: { rowVersion: 3 } }));
    cleanup();
    server({ readyAt: '2026-03-20T06:00:00Z' } as never);
    open(HR);
    expect(await screen.findByText(/Marked as ready to publish on 20 March 2026/)).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Publish' })).toBeTruthy();
  });

  it('FR-HRM-ATT-07 lets days be taken out for one person', async () => {
    server({}, () => json({ removed: 30 }));
    open(MANAGER);
    await userEvent.click(await screen.findByRole('button', { name: 'Fill days' }));
    const dialog = await screen.findByRole('dialog');
    await userEvent.type(within(dialog).getByRole('combobox', { name: /Employee/ }), 'sana');
    await userEvent.click(await screen.findByRole('option', { name: /Sana Iqbal/ }));
    await choose(dialog, /Day/, 'Take the days out');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Save' }));
    await waitFor(() => expect((change()?.body as { changes: unknown[] } | undefined)?.changes).toHaveLength(30));
    expect((change()?.body as { changes: unknown[] }).changes[0]).toEqual({ employmentId: 'e2', workDate: '2026-04-01', remove: true });
  });
});

describe('G25 my shifts', () => {
  const page = (path = '/me/shifts', permissions = ['hrm.shift_effective.read'], locale: 'en' | 'ur' = 'en') => show(<Routes><Route path="/me/shifts/*" element={<MyShiftsScreen />} /></Routes>, shell(permissions), path, locale);

  it.each([['en', ['Weekly off', 'Nothing planned', '09:00 to 17:00']], ['ur', ['ہفتہ وار تعطیل', 'کوئی منصوبہ نہیں', '09:00 سے 17:00']]] as const)('FR-HRM-ATT-07 opens with the real answer of the server (%s)', async (locale, words) => {
    serve((_m, url) => (url.includes('/shifts/planned') ? json(PLANNED) : json({ items: [] })));
    page('/me/shifts', undefined, locale);
    for (const text of words) expect(await screen.findByText(text)).toBeTruthy();
    expect(screen.getAllByRole('row')).toHaveLength(PLANNED.days.length + 1);
  });

  it('FR-HRM-ATT-07 opens the person and the day of the message', async () => {
    serve((_m, url) => (url.includes('/shifts/planned') ? json({ ...PLANNED, own: false }) : json({ items: [] })));
    page(`/me/shifts/${PLANNED.employmentId}/2026-12-31`);
    expect(await screen.findByText('The day of the message')).toBeTruthy();
    expect(screen.getByRole('heading', { level: 1, name: 'Shifts of the coming days' })).toBeTruthy();
    expect(sent.find((s) => s.url.includes('/shifts/planned'))?.url).toBe(`/api/hrm/shifts/planned?employment=${PLANNED.employmentId}&from=2026-12-31&to=2027-01-27`);
  });

  it('FR-HRM-ATT-07 asks nothing without the right', async () => {
    serve(() => json({}, 500));
    page('/me/shifts', []);
    expect(await screen.findByText('You may not see shifts.')).toBeTruthy();
    expect(sent).toHaveLength(0);
  });
});
