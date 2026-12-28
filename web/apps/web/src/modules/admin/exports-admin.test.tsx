// Scheduled reports (S1.74d3; FR-ADM-OPS-10) and the copy of all company data (FR-ADM-DAT-09): owners, recipients and failures; ask, second person, start and download, each only by whom it is for.
import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import en from '@erp/i18n/messages/exports-admin.en.json';
import SchedulesScreen from './exports-schedules';
import PortableScreen from './exports-portable';
import type { PortableExport, PortableWaiting, ReportSchedule } from '../../api/exports-admin';
import { json, shell, show } from './access-test-support';

interface Sent { method: string; url: string; body: unknown }
const sent: Sent[] = [];
function serve(get: (url: string) => unknown, write: () => Response | Promise<Response> = () => json({})) {
  sent.length = 0;
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    const method = init?.method ?? 'GET';
    if (method === 'GET') { const answer = get(url); return answer instanceof Response ? answer : json(answer); }
    sent.push({ method, url, body: init?.body ? JSON.parse(String(init.body)) : null });
    return write();
  }));
}
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

const schedule = (extra: Partial<ReportSchedule> = {}): ReportSchedule => ({
  id: 's1', name: 'Weekly headcount', source: 'hrm.employments', format: 'xlsx', status: 'active', ownerName: 'Sara Khan', recipients: [{ userId: 'u1', name: 'Ali Raza' }, { userId: 'u2', name: 'Bilal Aziz' }], frequency: 'weekly',
  runTime: '07:30', timeZone: 'Asia/Karachi', weekday: 1, monthDay: null, nextRunAt: '2026-12-28T02:30:00Z', lastRunAt: null, consecutiveFailures: 0, pausedReason: null, failedRunsLast30Days: 1, companyId: '00000000-0000-7000-8000-000000000001', rowVersion: 4,
  definition: { query: { status: 'active' }, search: null, sort: 'code', language: 'en', columns: ['employeeNo'], labels: { employeeNo: 'Number' } }, ...extra,
});
const failed = { id: 'x1', scheduleId: 's1', recipientName: 'Ali Raza', dueAt: '2026-12-21T02:30:00Z', status: 'failed', errorKey: 'errors.report_schedule.export_failed' };

describe('FR-ADM-OPS-10 scheduled report delivery', () => {
  const open = (rows: ReportSchedule[], permissions = ['itg.report_schedules.manage']) => {
    serve((url) => (url.endsWith('/failures') ? [failed] : url.endsWith('/runs') ? [] : rows));
    show('/', '/', <SchedulesScreen />, shell(permissions));
  };

  it('shows the owner, the recipients, when it runs and what failed, and pauses it', async () => {
    open([schedule()]);
    const card = await screen.findByRole('article', { name: 'Weekly headcount' });
    expect(within(card).getByText('Sara Khan')).toBeTruthy();
    expect(within(card).getByText('Bilal Aziz')).toBeTruthy();
    expect(within(card).getByText(/Every Monday at 07:30/)).toBeTruthy();
    expect(within(card).getByText('1 failure in 30 days')).toBeTruthy();
    const failures = await screen.findByRole('table', { name: 'Failures of the last 30 days' });
    expect(within(failures).getByText('Weekly headcount')).toBeTruthy();
    await userEvent.click(within(card).getByRole('button', { name: 'Pause' }));
    await waitFor(() => expect(sent).toEqual([{ method: 'POST', url: '/api/itg/scheduled-reports/s1/pause', body: null }]));
  });

  it('resumes a paused one, says why it stopped, and ends one only after a confirmation', async () => {
    open([schedule({ status: 'paused', pausedReason: 'errors.report_schedule.too_many_failures' })]);
    const card = await screen.findByRole('article', { name: 'Weekly headcount' });
    expect(within(card).getByText(/three runs in a row failed/)).toBeTruthy();
    const user = userEvent.setup();
    await user.click(within(card).getByRole('button', { name: 'End' }));
    expect(sent).toEqual([]);
    await user.click(within(screen.getByRole('alertdialog')).getByRole('button', { name: 'End the schedule' }));
    await waitFor(() => expect(sent.map((s) => `${s.method} ${s.url}`)).toEqual(['DELETE /api/itg/scheduled-reports/s1']));
  });

  it('L2: a double press sends one request', async () => {
    serve((url) => (url.includes('/failures') ? [] : [schedule()]), () => new Promise((resolve) => { setTimeout(() => resolve(json({})), 50); }));
    show('/', '/', <SchedulesScreen />, shell(['itg.report_schedules.manage']));
    const card = await screen.findByRole('article', { name: 'Weekly headcount' });
    await userEvent.dblClick(within(card).getByRole('button', { name: 'Pause' }));
    await waitFor(() => expect(sent.length).toBeGreaterThan(0));
    expect(sent).toHaveLength(1);
  });

  it('is refused without the permission', () => {
    open([schedule()], []);
    expect(screen.queryByRole('article')).toBeNull();
  });
});

describe('FR-ADM-DAT-09 the copy of all company data', () => {
  const copy = (extra: Partial<PortableExport> = {}): PortableExport => ({
    id: 'p1', status: 'done', requestedBy: 'u-me', reason: 'We move', createdAt: '2026-12-26T00:00:00Z', finishedAt: '2026-12-26T01:00:00Z', expiresAt: '2026-12-29T01:00:00Z', manifestSha256: 'feed', errorKey: null,
    parts: [{ number: 1, name: 'export-1.zip', size: 3 * 1024 * 1024, sha256: 'abc123' }], leftOut: [], ...extra,
  });
  const waiting = (extra: Partial<PortableWaiting> = {}): PortableWaiting => ({ requestId: 'c1', requestedByName: 'Sara Khan', reason: 'We move', mine: false, canApprove: true, approveProblem: null, ...extra });
  const open = (rows: PortableExport[], waits: PortableWaiting[] | Response = []) => {
    serve((url) => (url.endsWith('/waiting') ? waits : rows));
    show('/', '/', <PortableScreen />, shell(['itg.portable_exports.manage']));
  };

  it('is asked with a reason, and says before that it holds only what the asker may read and what a full copy needs', async () => {
    open([]);
    const user = userEvent.setup();
    expect(await screen.findByText(/holds only what the person who asks may read.*HR and payroll roles.*Attached files/)).toBeTruthy();
    await user.click(await screen.findByRole('button', { name: 'Ask for a copy' }));
    const dialog = screen.getByRole('alertdialog');
    await user.type(within(dialog).getByRole('textbox'), 'We move');
    await user.click(within(dialog).getByRole('button', { name: 'Send for approval' }));
    await waitFor(() => expect(sent).toEqual([{ method: 'POST', url: '/api/itg/portable-exports', body: { reason: 'We move' } }]));
  });

  it('H2: lets a second person approve it here, by the address that stays open under a locked licence', async () => {
    open([], [waiting()]);
    const user = userEvent.setup();
    expect(await screen.findByText(/Sara Khan asks for a copy of all company data/)).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Ask for a copy' })).toBeNull();
    await user.click(screen.getByRole('button', { name: 'Approve' }));
    const dialog = screen.getByRole('alertdialog');
    expect(within(dialog).getByText(/everything Sara Khan may read/)).toBeTruthy();
    await user.type(within(dialog).getByRole('textbox'), 'Agreed');
    await user.click(within(dialog).getByRole('button', { name: 'Approve' }));
    await waitFor(() => expect(sent).toEqual([{ method: 'POST', url: '/api/itg/portable-exports/approvals/c1/approve', body: { reason: 'Agreed' } }]));
  });

  it('H2: tells the asker that the request waits, and says when the waiting requests could not be read', async () => {
    open([], [waiting({ mine: true, canApprove: false })]);
    expect(await screen.findByText('Your request is waiting for a second person.')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Ask for a copy' })).toBeNull();
    cleanup();
    open([], json({ title: 'errors.unexpected' }, 500));
    expect(await screen.findByRole('button', { name: 'Try again' })).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Ask for a copy' })).toBeNull();
  });

  it('H1: has a text for every part of the HR data design and every reason the server can name', () => {
    const src = '../../../../../../src/';
    const areas = [...readFileSync(resolve(import.meta.dirname, src, 'Modules/Hrm/Erp.Hrm.Infrastructure/Generated/HrmDataAreas.g.cs'), 'utf8').matchAll(/\] = "([^"]+)"/g)].map((m) => `port.area.${m[1]}`);
    const reasons = [...readFileSync(resolve(import.meta.dirname, src, 'Platform/Erp.Kernel.Application/Itg/PortableExportRules.cs'), 'utf8').matchAll(/public const string \w+ = "([a-z_]+)"/g)].map((m) => `port.reason.${m[1]}`).filter((r) => !r.endsWith('not_readable_by_requester'));
    expect(areas.length).toBeGreaterThan(200);
    expect(reasons.length).toBeGreaterThan(6);
    expect([...new Set([...areas, ...reasons])].filter((key) => !(key in en))).toEqual([]);
  });

  it('H1: a finished copy says by area what the asker may not read, and what stays out of every copy', async () => {
    open([copy({ leftOut: [{ area: 'hrm.pay', reason: 'not_readable_by_requester', whole: true }, { area: 'hrm.people', reason: 'not_readable_by_requester', whole: false }, { area: 'iam', reason: 'security', whole: false }, { area: 'new', reason: 'new_reason', whole: true }] })]);
    const warning = (await screen.findByText(/This copy is not complete/)).closest('.erp-banner')! as HTMLElement;
    expect(within(warning).getByText('Pay and payroll (nothing of it is here)')).toBeTruthy();
    expect(within(warning).getByText('Employees (in part)')).toBeTruthy();
    expect(warning.textContent).not.toContain('Users and access');
    expect(warning.compareDocumentPosition(screen.getByRole('button', { name: 'Download export-1.zip' })) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    expect(screen.getByText('Passwords, sessions and keys')).toBeTruthy();
    expect(screen.getByText('new_reason')).toBeTruthy();
    cleanup();
    open([copy()]);
    await screen.findByText('abc123');
    expect(screen.queryByText(/This copy is not complete/)).toBeNull();
  });

  it('gives the files with their checksums to the person who asked, and to nobody else', async () => {
    open([copy()]);
    expect(await screen.findByText('abc123')).toBeTruthy();
    expect(screen.getByText(/delete them when they are no longer needed/)).toBeTruthy(); // L8
    expect(screen.getByRole('button', { name: 'Download export-1.zip' })).toBeTruthy();
    cleanup();
    open([copy({ requestedBy: 'u9' }), copy({ id: 'p2', requestedBy: 'u9', status: 'approved', parts: [] })]);
    expect(await screen.findByText(/Only the person who asked can download it/)).toBeTruthy();
    expect(screen.queryByRole('button', { name: /Download/ })).toBeNull();
    expect(screen.queryByRole('button', { name: 'Make the copy' })).toBeNull();
  });

  it('is started by the person who asked once it is approved', async () => {
    open([copy({ status: 'approved', parts: [] })]);
    await userEvent.click(await screen.findByRole('button', { name: 'Make the copy' }));
    await waitFor(() => expect(sent.map((s) => s.url)).toEqual(['/api/itg/portable-exports/p1/start']));
  });
});
