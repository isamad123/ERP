// Making and changing a scheduled report (S1.99; FR-ADM-OPS-10, R-3040, R-3041): what may be chosen, what is sent, what a change keeps, and what happens to typed values when a send fails or somebody else changed the schedule.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import type { ReportSchedule } from '../../api/exports-admin';
import SchedulesScreen from './exports-schedules';
import { COMPANY, json, shell, show } from './access-test-support';

const MAY = ['itg.report_schedules.manage', 'itg.exports.run'];
const schedule = (o: Partial<ReportSchedule> = {}): ReportSchedule => ({
  id: 's1', name: 'Branches', source: 'org.branches', format: 'csv', status: 'active', ownerName: 'Sara', recipients: [{ userId: 'u1', name: 'Ali Raza' }], frequency: 'monthly', runTime: '07:30', timeZone: 'Asia/Karachi', weekday: null, monthDay: 5,
  nextRunAt: '2026-12-28T02:30:00Z', lastRunAt: null, consecutiveFailures: 0, pausedReason: null, failedRunsLast30Days: 0, companyId: COMPANY, rowVersion: 4,
  definition: { query: { companyId: COMPANY, isActive: true }, search: 'main', sort: 'code', language: 'ur', columns: ['code', 'secret'], labels: { code: 'Code then', secret: 'Old column' } }, ...o,
});
const COLUMNS = [
  { field: 'code', key: 'code', fieldClass: null, access: 'visible', names: { en: 'Branch code' } }, { field: 'name', key: 'name', fieldClass: null, access: 'visible', names: { en: 'Branch name' } },
  { field: 'phone', key: 'phone', fieldClass: 'personal', access: 'visible', names: { en: 'Phone' } }, { field: 'rowVersion', key: 'row_version', fieldClass: null, access: 'visible', names: null },
];
interface Sent { method: string; url: string; body: Record<string, unknown> | null }
let sent: Sent[] = [];
function serve(one: () => ReportSchedule = schedule, write: () => Response | Promise<Response> = () => json({})) {
  sent = [];
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    const method = init?.method ?? 'GET';
    if (method !== 'GET') { sent.push({ method, url, body: init?.body ? JSON.parse(String(init.body)) : null }); return write(); }
    if (url.includes('/columns')) return json(COLUMNS);
    if (url.endsWith('/exports/sources')) return json([{ code: 'org.branches', alwaysHeld: false, limitedToCompany: true, area: 'org' }, { code: 'hrm.trail_day', alwaysHeld: true, limitedToCompany: false, area: 'hrm' }]);
    if (url.includes('people-lookup') || url.includes('/people')) return json([{ id: 'u1', displayName: 'Ali Raza', username: 'ali' }]);
    if (url.endsWith('/failures')) return json([]);
    if (url.endsWith('/scheduled-reports/s1')) return json(one());
    return json([schedule()]);
  }));
}
const open = (permissions = MAY, writable = true) => show('/', '/', <SchedulesScreen />, shell(permissions, writable));
const dialog = () => screen.getByRole('dialog');
const save = () => within(dialog()).getByRole('button', { name: 'Save' });
async function change() {
  await userEvent.click(await screen.findByRole('button', { name: /^Change/ }));
  await screen.findByRole('checkbox', { name: 'Branch code' }, { timeout: 5000 });
}
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('S1.99 FR-ADM-OPS-10 a scheduled report is made on a page', () => {
  it('says what is missing one by one, then sends the company, the headings and the people', async () => {
    serve();
    open();
    await userEvent.click(await screen.findByRole('button', { name: 'New schedule' }));
    await screen.findByRole('dialog', {}, { timeout: 5000 });
    await userEvent.click(save());
    expect(within(dialog()).getByText('Give a name and a company.')).toBeTruthy();
    await userEvent.type(within(dialog()).getByRole('textbox', { name: /^Name/ }), 'Our branches');
    await userEvent.click(await within(dialog()).findByRole('button', { name: /Report or list/ }));
    const offered = await screen.findAllByRole('option');
    expect(offered).toHaveLength(1); // the one that always needs a person and a reason is not offered
    await userEvent.click(offered[0] as HTMLElement);
    await userEvent.click(await within(dialog()).findByRole('checkbox', { name: 'Branch code' }));
    expect(within(dialog()).queryByRole('checkbox', { name: 'Phone' })).toBeNull();
    expect(within(dialog()).getByText(/Not possible in a schedule.*Phone/)).toBeTruthy();
    await userEvent.click(save());
    expect(within(dialog()).getByText('Add at least one person who receives it.')).toBeTruthy();
    await userEvent.type(within(dialog()).getByRole('combobox', { name: /Add a person/ }), 'Ali');
    await userEvent.click(await screen.findByRole('option', { name: /Ali Raza/ }));
    const time = within(dialog()).getByRole('textbox', { name: /^Time/ });
    await userEvent.type(time, '7:5');
    await userEvent.click(save());
    expect(within(dialog()).getByText(/Give the time as hours and minutes/)).toBeTruthy();
    expect(sent).toEqual([]);
    await userEvent.clear(time);
    await userEvent.type(time, '07:05{Enter}');
    await waitFor(() => expect(sent).toHaveLength(1));
    expect(sent[0]).toMatchObject({ method: 'POST', url: '/api/itg/scheduled-reports', body: { name: 'Our branches', source: 'org.branches', query: { companyId: COMPANY }, columns: ['code'], recipients: ['u1'], frequency: 'monthly', monthDay: 1, weekday: null, runTime: '07:05', rowVersion: null } });
    expect((sent[0]?.body?.labels as Record<string, string>).code).toBe('Branch code');
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
  });

  it('a change keeps what the form does not show, and says so', async () => {
    serve();
    open();
    await change();
    expect(within(dialog()).getByText(/This schedule has filters, a search or an order/)).toBeTruthy();
    expect(within(dialog()).getByRole('checkbox', { name: /Old column/ })).toBeTruthy(); // a column not offered to this person is named, not dropped
    await userEvent.click(within(dialog()).getByRole('checkbox', { name: 'Branch name' }));
    await userEvent.click(save());
    await waitFor(() => expect(sent).toHaveLength(1));
    expect(sent[0]).toMatchObject({ method: 'PUT', url: '/api/itg/scheduled-reports/s1', body: { query: { companyId: COMPANY, isActive: true }, search: 'main', sort: 'code', language: 'ur', columns: ['code', 'secret', 'name'], labels: { code: 'Code then', secret: 'Old column', name: 'Branch name' }, monthDay: 5, rowVersion: 4 } });
  });

  it('changing only the time, in another language than the schedule was made in, leaves the headings and their order as they were', async () => {
    const was = schedule({ definition: { query: { companyId: COMPANY }, language: 'ur', columns: ['name', 'code'], labels: { name: 'دفتر کا نام', code: 'کوڈ' } } });
    serve(() => was);
    open();
    await change();
    const time = within(dialog()).getByRole('textbox', { name: /^Time/ });
    await userEvent.clear(time);
    await userEvent.type(time, '08:45');
    await userEvent.click(save());
    await waitFor(() => expect(sent).toHaveLength(1));
    const { runTime, columns, labels, language, query } = sent[0]?.body ?? {};
    expect(runTime).toBe('08:45');
    expect({ columns, labels, language, query }).toEqual(was.definition);
  });

  it('a list that cannot be read again after a failed save leaves the form and what was typed on show', async () => {
    serve(schedule, () => Promise.reject(new TypeError('cut')));
    let down = false;
    const usual = globalThis.fetch;
    vi.stubGlobal('fetch', vi.fn((url: string, init?: RequestInit) => {
      if ((init?.method ?? 'GET') !== 'GET') down = true;
      else if (down) return Promise.reject(new TypeError('cut'));
      return usual(url, init);
    }));
    open();
    await change();
    const name = within(dialog()).getByRole('textbox', { name: /^Name/ });
    await userEvent.clear(name);
    await userEvent.type(name, 'Mine');
    await userEvent.click(save());
    await within(dialog()).findByText(/not known whether the schedule was saved/);
    expect((await screen.findAllByText(/could not be read again/)).length).toBeGreaterThan(0);
    expect((within(dialog()).getByRole('textbox', { name: /^Name/ }) as HTMLInputElement).value).toBe('Mine');
    expect(screen.getByRole('article', { name: 'Branches', hidden: true })).toBeTruthy(); // the list too
  });

  it('names a recipient who has left, and saves once they are taken out', async () => {
    serve(() => schedule({ recipients: [{ userId: 'u1', name: 'Ali Raza', active: true }, { userId: 'u9', name: 'Gone Person', active: false }] }));
    open();
    await change();
    expect(within(dialog()).getByText('Cannot receive files any more')).toBeTruthy();
    await userEvent.click(save());
    expect(within(dialog()).getByText('Gone Person cannot receive files any more. Remove them from the list first.')).toBeTruthy();
    expect(sent).toEqual([]);
    await userEvent.click(within(dialog()).getByRole('button', { name: 'Remove Gone Person' }));
    await userEvent.click(save());
    await waitFor(() => expect(sent.map((s) => s.body?.recipients)).toEqual([['u1']]));
  });

  it('a run in between is no conflict; somebody else’s change is named, keeps what was typed, and goes in only at a second press', async () => {
    let now = schedule();
    let answers: Response[] = [];
    serve(() => now, () => answers.shift() ?? json({}));
    open();
    await change();
    const conflict = () => new Response(JSON.stringify({ title: 'errors.data.concurrency_conflict', status: 409 }), { status: 409, headers: { 'Content-Type': 'application/problem+json' } });
    const name = within(dialog()).getByRole('textbox', { name: /^Name/ });
    await userEvent.clear(name);
    await userEvent.type(name, 'Mine');
    now = schedule({ runTime: '09:00', rowVersion: 6 });
    answers = [conflict()];
    await userEvent.click(save());
    expect(await within(dialog()).findByText(/Somebody else changed this schedule/)).toBeTruthy();
    expect(sent).toHaveLength(1);
    expect((within(dialog()).getByRole('textbox', { name: /^Name/ }) as HTMLInputElement).value).toBe('Mine');
    now = schedule({ runTime: '09:00', rowVersion: 7, lastRunAt: '2026-12-28T04:00:00Z' }); // a delivery ran: a new version, the same schedule
    answers = [conflict()];
    await userEvent.click(save());
    await waitFor(() => expect(sent).toHaveLength(3));
    expect(sent.map((s) => s.body?.rowVersion)).toEqual([4, 6, 7]);
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
  });

  it('a lost answer is told as not known and the form stays as typed', async () => {
    serve(schedule, () => Promise.reject(new TypeError('cut')));
    open();
    await change();
    await userEvent.click(save());
    expect(await within(dialog()).findByText(/not known whether the schedule was saved/)).toBeTruthy();
    expect(screen.queryByText('The schedule is saved.')).toBeNull();
  });

  it('offers a report by its headings, although the report also answers columns that have none', async () => {
    serve();
    const usual = globalThis.fetch;
    vi.stubGlobal('fetch', vi.fn((url: string, init?: RequestInit) => {
      const column = (field: string, key: string) => ({ field, key, fieldClass: null, access: 'visible', names: null });
      if (url.includes('hrm.rpt_leave_balances') && url.includes('/columns')) return Promise.resolve(json([column('companyId', 'company_id'), column('employmentId', 'employment_id'), column('employeeNo', 'employee_no')]));
      if (url.endsWith('/exports/sources')) return Promise.resolve(json([{ code: 'hrm.rpt_leave_balances', alwaysHeld: false, limitedToCompany: true, area: 'hrm' }]));
      if (url.includes('/report-catalogue')) return Promise.resolve(json({ entries: [{ code: 'leave.balances', kind: 'report', exportType: 'hrm.rpt_leave_balances', nameKey: 'reports.leave.balances', filters: ['companyId'] }] }));
      return usual(url, init);
    }));
    open([...MAY, 'hrm.reports.hr.read']);
    await userEvent.click(await screen.findByRole('button', { name: 'New schedule' }));
    await userEvent.click(await within(await screen.findByRole('dialog', {}, { timeout: 5000 })).findByRole('button', { name: /Report or list/ }));
    await userEvent.click(await screen.findByRole('option'));
    await screen.findByRole('checkbox', { name: 'Employee number' });
    expect(within(dialog()).queryByRole('checkbox', { name: /companyId|employmentId/ })).toBeNull();
  });

  it('after a lost answer a second press finds what was made instead of making it twice', async () => {
    let rows: ReportSchedule[] = [];
    serve();
    const usual = globalThis.fetch;
    vi.stubGlobal('fetch', vi.fn((url: string, init?: RequestInit) => {
      if ((init?.method ?? 'GET') === 'GET' && url.endsWith('/scheduled-reports')) return Promise.resolve(json(rows));
      if (init?.method === 'POST') {
        const b = JSON.parse(String(init.body)) as Record<string, unknown>;
        sent.push({ method: 'POST', url, body: b });
        rows = [schedule({ id: 's9', name: 'Twice', source: 'org.branches', format: 'xlsx', runTime: '07:05', monthDay: 1, definition: { columns: ['code'], query: b.query as Record<string, unknown>, labels: b.labels as Record<string, string> } })];
        return Promise.reject(new TypeError('cut'));
      }
      return usual(url, init);
    }));
    open();
    await userEvent.click(await screen.findByRole('button', { name: 'New schedule' }));
    await screen.findByRole('dialog', {}, { timeout: 5000 });
    await userEvent.type(within(dialog()).getByRole('textbox', { name: /^Name/ }), 'Twice');
    await userEvent.click(await within(dialog()).findByRole('button', { name: /Report or list/ }));
    await userEvent.click(await screen.findByRole('option'));
    await userEvent.click(await within(dialog()).findByRole('checkbox', { name: 'Branch code' }));
    await userEvent.type(within(dialog()).getByRole('combobox', { name: /Add a person/ }), 'Ali');
    await userEvent.click(await screen.findByRole('option', { name: /Ali Raza/ }));
    await userEvent.type(within(dialog()).getByRole('textbox', { name: /^Time/ }), '07:05');
    await userEvent.click(save());
    expect(await within(dialog()).findByText(/not known whether the schedule was saved/)).toBeTruthy();
    await userEvent.click(save());
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect(sent).toHaveLength(1);
  });

  it('what was changed in the form after a lost answer is sent as a change of what was made, never left out', async () => {
    let now = schedule();
    let first = true;
    serve(() => now, () => {
      if (!first) return json({});
      first = false;
      now = schedule({ rowVersion: 5, definition: sent[0]?.body as ReportSchedule['definition'] }); // as it was sent, all rows of the company only
      return Promise.reject(new TypeError('cut'));
    });
    const conflictOnce = globalThis.fetch;
    vi.stubGlobal('fetch', vi.fn((url: string, init?: RequestInit) => {
      if (init?.method === 'PUT' && !first && JSON.parse(String(init.body)).rowVersion === 4) { sent.push({ method: 'PUT', url, body: JSON.parse(String(init.body)) }); return Promise.resolve(new Response(JSON.stringify({ title: 'errors.data.concurrency_conflict', status: 409 }), { status: 409, headers: { 'Content-Type': 'application/problem+json' } })); }
      return conflictOnce(url, init);
    }));
    open();
    await change();
    await userEvent.click(save());
    await within(dialog()).findByText(/not known whether the schedule was saved/);
    await userEvent.click(within(dialog()).getByRole('checkbox', { name: /Only the rows of the company/ }));
    await userEvent.click(save());
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect(sent.map((s) => [s.body?.rowVersion, (s.body?.query as Record<string, unknown>).companyId ?? null])).toEqual([[4, COMPANY], [4, null], [5, null]]);
  });

  it('after a lost answer to a change that was made, a second press is not told that somebody else changed it', async () => {
    let now = schedule();
    let first = true;
    serve(() => now, () => {
      if (!first) return new Response(JSON.stringify({ title: 'errors.data.concurrency_conflict', status: 409 }), { status: 409, headers: { 'Content-Type': 'application/problem+json' } });
      first = false;
      now = schedule({ name: 'Mine', rowVersion: 5, definition: schedule().definition }); // as it was sent
      return Promise.reject(new TypeError('cut'));
    });
    open();
    await change();
    const name = within(dialog()).getByRole('textbox', { name: /^Name/ });
    await userEvent.clear(name);
    await userEvent.type(name, 'Mine');
    await userEvent.click(save());
    await within(dialog()).findByText(/not known whether the schedule was saved/);
    await userEvent.click(save());
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect(sent).toHaveLength(2);
  });

  it('X3 R-3902 says that the files leave the names of people out, and sends a schedule made with them without them', async () => {
    serve(() => schedule({ definition: { ...schedule().definition!, columns: ['firstName', 'code'], labels: { firstName: 'Name', code: 'Code then' } } }));
    const plain = globalThis.fetch;
    vi.stubGlobal('fetch', vi.fn((url: string, init?: RequestInit) => (url.includes('/columns') ? Promise.resolve(json([...COLUMNS, { field: 'firstName', key: 'first_name', fieldClass: 'personal', access: 'visible', names: { en: 'First name' }, personName: true }])) : plain(url, init))));
    open();
    await change();
    expect(within(dialog()).getByText(/leave the names of people out.*First name/)).toBeTruthy();
    expect(within(dialog()).queryByRole('checkbox', { name: 'Name' })).toBeNull();
    expect(within(dialog()).getByText(/Not possible in a schedule/).textContent).not.toContain('First name');
    await userEvent.click(save());
    await waitFor(() => expect(sent).toHaveLength(1));
    expect(sent[0]?.body).toMatchObject({ columns: ['code'], labels: { code: 'Code then' } });
  });

  it('offers only the companies the right covers', async () => {
    serve();
    const all = shell(MAY);
    const two = [...all.me.companies, { id: 'c2', code: 'C2', name: { en: 'Second company' } }, { id: 'c3', code: 'C3', name: { en: 'Third company' } }];
    show('/', '/', <SchedulesScreen />, { ...all, me: { ...all.me, companies: two }, can: (code, company) => MAY.includes(code) && company !== 'c3' });
    await userEvent.click(await screen.findByRole('button', { name: 'New schedule' }));
    await userEvent.click(within(await screen.findByRole('dialog', {}, { timeout: 5000 })).getByRole('button', { name: /Company/ }));
    expect((await screen.findAllByRole('option')).map((o) => o.textContent)).toEqual(['First company', 'Second company']);
  });

  it('without the right to export nothing can be sent, and a read-only customer has no button', async () => {
    serve();
    open(['itg.report_schedules.manage']);
    await userEvent.click(await screen.findByRole('button', { name: 'New schedule' }));
    await screen.findByRole('dialog', {}, { timeout: 5000 });
    expect(within(dialog()).getByText(/You need the right to export lists/)).toBeTruthy();
    cleanup();
    open(MAY, false);
    await screen.findByRole('article', { name: 'Branches' });
    expect((screen.queryByRole('button', { name: 'New schedule' }) as HTMLButtonElement | null)?.disabled ?? true).toBe(true);
  });
});
