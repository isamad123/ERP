// The payroll journal screens (slice S1.45; FR-XM-27, D-43): the waiting worklist, the journal preview with its unmapped worklist, the export with its checksum, the history with the
// download, the permission-denied, empty and error states, the journal section of a finalized pay run, and the texts in both languages.
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { serverTextsReady } from '@erp/i18n';
import en from '@erp/i18n/messages/journals.en.json';
import ur from '@erp/i18n/messages/journals.ur.json';
import { json, posts, problem, sent, serve, shell, show, type Body } from '../hrm/leave-test-kit';
import JournalsScreen from './journals';
import RunsScreen from './runs';

const EVENT = (o: Record<string, unknown> = {}) => ({
  id: 'ev1', companyId: 'c', sourceType: 'hrm.pay_run', sourceId: 'r1', reference: 'PR-2026-11-001', version: 1, date: '2026-11-30', currency: 'PKR', total: 1250000.5, factCount: 6,
  supersedesId: null, superseded: false, exportId: null, createdAt: '2026-11-30T05:00:00Z', ...o,
});
const WAITING = { events: [EVENT(), EVENT({ id: 'ev2', sourceType: 'hrm.loan.disbursed', reference: 'LN-0001', total: 50000 })], formats: ['csv_generic', 'json_generic'] };
const LINES = [
  { lineNo: 1, reference: 'PR-2026-11-001', date: '2026-11-30', account: '5100-SAL', debit: 1250000.5, credit: null, currency: 'PKR', allocation: 'ADMIN', project: null, memo: 'Basic salary', reverses: null },
  { lineNo: 2, reference: 'PR-2026-11-001', date: '2026-11-30', account: '2100-NET', debit: null, credit: 1250000.5, currency: 'PKR', allocation: null, project: null, memo: null, reverses: null },
];
const OK = { lines: LINES, unmapped: [], totalDebit: 1250000.5, totalCredit: 1250000.5, balanced: true, complete: true, exportable: true };
const INCOMPLETE = { ...OK, lines: [LINES[0]], unmapped: [{ kind: 'pay_component', key: 'BONUS', allocation: 'SALES' }], balanced: false, complete: false, exportable: false };
const EXPORT = (o: Record<string, unknown> = {}) => ({
  id: 'x1', companyId: 'c', format: 'csv_generic', periodFrom: '2026-11-01', periodTo: '2026-11-30', eventCount: 1, lineCount: 2, totalDebit: 1250000.5, currency: 'PKR',
  checksum: 'abc123def4567890abc123def4567890', status: 'done', createdBy: 'u1', createdAt: '2026-11-30T06:00:00Z', reused: false, ...o,
});
const READ = ['hrm.pay.journal.read'];
const FULL = ['hrm.pay.journal.read', 'hrm.pay.journal.export'];

function serveJournals(over: { waiting?: unknown; preview?: unknown; exported?: Response } = {}, extra?: (m: string, u: string, b: Body) => Response | undefined) {
  serve((method, url, body) => {
    const custom = extra?.(method, url, body);
    if (custom) return custom;
    if (url.includes('/api/hrm/journals/waiting')) return json(over.waiting ?? WAITING);
    if (url.endsWith('/api/hrm/journals/preview')) return json(over.preview ?? OK);
    if (url.endsWith('/api/hrm/journals/exports') && method === 'POST') return over.exported ?? json(EXPORT());
    if (url.includes('/api/hrm/journals/exports')) return json({ items: [EXPORT()] });
    return json({});
  });
}
const ready = async () => { await screen.findByText('LN-0001'); };

beforeAll(async () => { await serverTextsReady; });
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('FR-XM-27 the waiting worklist', () => {
  it('lists the accounting events with their source, date and exact total', async () => {
    serveJournals();
    show(<JournalsScreen />, shell(FULL));
    await ready();
    expect(screen.getByText('Pay run')).toBeTruthy();
    expect(screen.getByText('Loan payout')).toBeTruthy();
    expect(screen.getByText(/1,250,000\.50/)).toBeTruthy();
    expect(screen.getByText('Choose one or more events to see the journal lines.')).toBeTruthy();
  });

  it('shows the journal lines and totals of the chosen events', async () => {
    serveJournals();
    show(<JournalsScreen />, shell(FULL));
    await ready();
    await userEvent.click(screen.getByRole('checkbox', { name: 'PR-2026-11-001' }));
    expect(await screen.findByRole('table', { name: 'Journal lines of the chosen events' })).toBeTruthy();
    expect(posts().find((p) => p.url.endsWith('/journals/preview'))?.body).toEqual({ companyId: '00000000-0000-7000-8000-000000000001', eventIds: ['ev1'] });
    expect(screen.getByText('5100-SAL')).toBeTruthy();
    expect(screen.getByText('Total debit')).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Export' })).toBeTruthy();
  });

  it('an incomplete journal shows the unmapped worklist with a way to the mapping and cannot be exported', async () => {
    serveJournals({ preview: INCOMPLETE });
    show(<JournalsScreen />, shell(FULL));
    await ready();
    await userEvent.click(screen.getByRole('checkbox', { name: 'PR-2026-11-001' }));
    const list = await screen.findByRole('table', { name: 'Items without an account' });
    expect(within(list).getByText('BONUS')).toBeTruthy();
    expect(within(list).getByText('Pay component')).toBeTruthy();
    expect(within(list).getByRole('link', { name: 'Map BONUS in the account mapping' }).getAttribute('href')).toContain('tab=mappings');
    expect((screen.getByRole('button', { name: 'Export' }) as HTMLButtonElement).disabled).toBe(true);
    expect(screen.getByText('Export is not possible until every item has an account.')).toBeTruthy();
  });

  it('an exportable journal is exported in the chosen format and shows the checksum and the download', async () => {
    serveJournals();
    show(<JournalsScreen />, shell(FULL));
    await ready();
    await userEvent.click(screen.getByRole('checkbox', { name: 'PR-2026-11-001' }));
    await userEvent.click(await screen.findByRole('button', { name: 'Export' }));
    expect(await screen.findByText('abc123def4567890abc123def4567890')).toBeTruthy();
    expect(posts().find((p) => p.url.endsWith('/journals/exports'))?.body).toEqual({ companyId: '00000000-0000-7000-8000-000000000001', eventIds: ['ev1'], format: 'csv_generic' });
    expect(screen.getByRole('button', { name: 'Download' })).toBeTruthy();
    expect(screen.queryByText(/same file as before/)).toBeNull();
  });

  it('says when the file is the same as before', async () => {
    serveJournals({ exported: json(EXPORT({ reused: true })) });
    show(<JournalsScreen />, shell(FULL));
    await ready();
    await userEvent.click(screen.getByRole('checkbox', { name: 'PR-2026-11-001' }));
    await userEvent.click(await screen.findByRole('button', { name: 'Export' }));
    expect(await screen.findByText(/same file as before/)).toBeTruthy();
  });

  it('a refused export (incomplete) is said in the server words and the preview is read again', async () => {
    serveJournals({ exported: problem('errors.journal.incomplete') });
    show(<JournalsScreen />, shell(FULL));
    await ready();
    await userEvent.click(screen.getByRole('checkbox', { name: 'PR-2026-11-001' }));
    await userEvent.click(await screen.findByRole('button', { name: 'Export' }));
    expect(await screen.findByText(/The journal is incomplete: some items have no account mapping/)).toBeTruthy();
    await waitFor(() => expect(sent.filter((c) => c.url.endsWith('/journals/preview')).length).toBe(2));
  });

  it('without the export permission there is no export button', async () => {
    serveJournals();
    show(<JournalsScreen />, shell(READ));
    await ready();
    await userEvent.click(screen.getByRole('checkbox', { name: 'PR-2026-11-001' }));
    await screen.findByRole('table', { name: 'Journal lines of the chosen events' });
    expect(screen.queryByRole('button', { name: 'Export' })).toBeNull();
  });

  it('read-only state hides the export button too', async () => {
    serveJournals();
    show(<JournalsScreen />, shell(FULL, false));
    await ready();
    await userEvent.click(screen.getByRole('checkbox', { name: 'PR-2026-11-001' }));
    await screen.findByRole('table', { name: 'Journal lines of the chosen events' });
    expect(screen.queryByRole('button', { name: 'Export' })).toBeNull();
  });
});

describe('FR-XM-27 states of the journal screen', () => {
  it('says there is no access without the journal read permission and asks the server nothing', async () => {
    serveJournals();
    show(<JournalsScreen />, shell([]));
    expect(await screen.findByText('You do not have access to the payroll journals.')).toBeTruthy();
    expect(sent.length).toBe(0);
  });

  it('says there is no access when the server refuses', async () => {
    serveJournals({}, (_m, url) => (url.includes('/waiting') ? problem('errors.auth.forbidden', 403) : undefined));
    show(<JournalsScreen />, shell(READ));
    expect(await screen.findByText('You do not have access to the payroll journals.')).toBeTruthy();
  });

  it('shows an empty state when nothing waits', async () => {
    serveJournals({ waiting: { events: [], formats: [] } });
    show(<JournalsScreen />, shell(FULL));
    expect(await screen.findByText('Nothing is waiting to be exported.')).toBeTruthy();
  });

  it('shows an error with a retry when the list fails', async () => {
    serveJournals({}, (_m, url) => (url.includes('/waiting') ? problem('errors.generic', 500) : undefined));
    show(<JournalsScreen />, shell(READ));
    expect(await screen.findByText('The journal could not be loaded.')).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Try again' })).toBeTruthy();
  });

  it('the history lists the exports and downloads a file with the signed-in session', async () => {
    serveJournals();
    show(<JournalsScreen />, shell(FULL), '/?tab=history');
    expect(await screen.findByRole('table', { name: 'Journal exports' })).toBeTruthy();
    expect(screen.getByText('abc123def4567890')).toBeTruthy();
    const create = vi.fn(() => 'blob:x');
    vi.stubGlobal('URL', Object.assign(URL, { createObjectURL: create, revokeObjectURL: vi.fn() }));
    serveJournals({}, (_m, url) => (url.includes('/file') ? new Response('a,b', { status: 200, headers: { 'Content-Disposition': 'attachment; filename="journal.csv"' } }) : undefined));
    await userEvent.click(screen.getByRole('button', { name: 'Download the file with checksum abc123de' }));
    await waitFor(() => expect(create).toHaveBeenCalled());
    expect(sent.some((c) => c.url.includes('/exports/x1/file?companyId='))).toBe(true);
  });

  it('the history says when nothing was exported', async () => {
    serve((_m, url) => (url.includes('/journals/exports') ? json({ items: [] }) : json({})));
    show(<JournalsScreen />, shell(FULL), '/?tab=history');
    expect(await screen.findByText('Nothing has been exported yet.')).toBeTruthy();
  });
});

describe('FR-XM-27 the journal section of a finalized pay run', () => {
  const RUN = (status: string) => ({
    id: 'r1', runNo: 'PR-2026-11-001', companyId: 'c', payGroupId: 'g1', payPeriodId: 'p1', kind: 'regular', currencyCode: 'PKR', status, employeeCount: 3, rowVersion: 5,
    snapshotTakenAt: '2026-11-30T05:00:00Z', stageLog: [], totalGross: 300000, totalNet: 250000, totalEmployer: 20000, employees: { calculated: 3 },
  });
  const RUN_JOURNAL = (preview: unknown) => ({ runId: 'r1', status: 'locked', events: [EVENT()], preview, formats: ['csv_generic'] });
  function openRun(status: string, perms: string[], preview: unknown = OK, extra?: (m: string, u: string, b: Body) => Response | undefined) {
    serve((method, url, body) => {
      const custom = extra?.(method, url, body);
      if (custom) return custom;
      if (url.endsWith('/summary')) return json(RUN(status));
      if (url.endsWith('/journal') && method === 'GET') return json(RUN_JOURNAL(preview));
      if (url.endsWith('/journal/export')) return json({ export: EXPORT(), runStatus: 'posted', posted: true });
      if (url.includes('/flags')) return json({ runId: 'r1', runNo: 'PR-2026-11-001', status, counts: {}, blocking: 0, excluded: 0, total: 0, items: [] });
      if (url.includes('/api/hrm/pay-groups')) return json({ items: [] });
      if (url.includes('/api/hrm/pay-calendar')) return json({ items: [], more: false });
      return json({});
    });
    show(<RunsScreen />, shell(['hrm.pay_runs.read', ...perms]), '/r1');
  }

  it('shows the events and exports the journal and marks the run posted', async () => {
    openRun('locked', FULL);
    expect(await screen.findByRole('heading', { name: 'Journal' })).toBeTruthy();
    expect(await screen.findByText(/PR-2026-11-001: Pay run/)).toBeTruthy();
    await userEvent.click(await screen.findByRole('button', { name: 'Export journal and mark posted' }));
    expect(await screen.findByText('abc123def4567890abc123def4567890')).toBeTruthy();
    expect(posts().find((p) => p.url.endsWith('/journal/export'))?.body).toEqual({ format: 'csv_generic' });
  });

  it('shows the unmapped worklist and no enabled export while something is unmapped', async () => {
    openRun('locked', FULL, INCOMPLETE);
    expect(await screen.findByRole('table', { name: 'Items without an account' })).toBeTruthy();
    expect((screen.getByRole('button', { name: 'Export journal and mark posted' }) as HTMLButtonElement).disabled).toBe(true);
  });

  it('says a refusal in the server words', async () => {
    openRun('locked', FULL, OK, (m, u) => (u.endsWith('/journal/export') && m === 'POST' ? problem('errors.journal.incomplete') : undefined));
    await userEvent.click(await screen.findByRole('button', { name: 'Export journal and mark posted' }));
    expect(await screen.findByText(/The journal is incomplete: some items have no account mapping/)).toBeTruthy();
  });

  it('has no journal section before the run is finalized or without the read permission', async () => {
    openRun('validated', FULL);
    await screen.findByRole('heading', { name: /Run PR-2026-11-001/ });
    expect(screen.queryByRole('heading', { name: 'Journal' })).toBeNull();
    cleanup();
    openRun('locked', []);
    await screen.findByRole('heading', { name: /Run PR-2026-11-001/ });
    expect(screen.queryByRole('heading', { name: 'Journal' })).toBeNull();
  });
});

describe('FR-KRN-LOC-01 the texts in both languages', () => {
  it('has the same keys in English and Urdu, with no empty text', () => {
    expect(Object.keys(ur).sort()).toEqual(Object.keys(en).sort());
    expect(Object.values(ur).every((v) => v.trim().length > 0)).toBe(true);
  });
});
