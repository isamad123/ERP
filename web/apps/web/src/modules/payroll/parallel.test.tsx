// The parallel-run comparison screen (slice S1.62a; FR-HRM-PAY-35, GHR-06, FR-XM-32): the list of comparisons, a new comparison, the legacy-file import (preview, then commit), the tolerance, the differences with
// and without amounts, accepting only with a reason, the report, the mappings, the permission-denied state and both languages.
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { serverTextsReady } from '@erp/i18n';
import en from '@erp/i18n/messages/parallel.en.json';
import ur from '@erp/i18n/messages/parallel.ur.json';
import { COMPANY, json, posts, problem, sent, serve, shell, show, type Body } from '../hrm/leave-test-kit';
import REAL_REPORT from '../../../../../../tests/WebAnswers/parallel-report.json';
import ParallelScreen from './parallel';

const RUN = (o: Record<string, unknown> = {}) => ({
  id: 'pr1', companyId: COMPANY, payRunId: 'r1', runNo: 'RUN-1', legacyLabel: 'Old system', periodStart: '2027-01-01', periodEnd: '2027-01-31', currencyCode: 'PKR', versionNo: 2, compareNo: 1,
  status: 'compared', current: true, rowCount: 40, fileId: 'f1', importedBy: 'u1', importedAt: '2027-02-01T10:00:00Z', comparedBy: 'u1', comparedAt: '2027-02-01T11:00:00Z', signedOffBy: null, signedOffAt: null,
  supersededAt: null, tolerancePercent: '0.0125', toleranceSet: true, tolerance: { amount: '5.0000' }, rowVersion: 1, ...o,
});
const DIFF = (o: Record<string, unknown> = {}) => ({
  id: 'd1', employmentId: 'e1', employeeNo: 'E-001', employeeKey: 'L-1', componentId: 'c1', componentCode: 'BASIC', isNet: false, class: 'amount_difference', accepted: false, acceptedReason: null, acceptedBy: null,
  acceptedAt: null, assignedTo: null, comment: null, currencyCode: 'PKR', rowVersion: 1, legacyAmount: '1000.0000', ourAmount: '1010.0000', difference: '10.0000',
  hints: [{ code: 'unpaid_leave', evidence: { days: 2 } }], ...o,
});
const HEAD = { employees: 40, matching: 30, withinTolerance: 5, accepted: 0, differing: 5, matchingFraction: 0.75, totalNetDifference: '120.0000', acceptedRows: 0, acceptedNetDifference: null, unexplained: 3, byClass: { match: 30, amount_difference: 5 } };
const REPORT = {
  run: RUN(), tolerance: { tolerancePercent: '0.0125', toleranceAmount: '5.0000' }, head: HEAD,
  byComponent: [{ componentId: 'c1', code: 'BASIC', rows: 40, needAttention: 5, unexplained: 3, totalDifference: '100.0000' }],
  byUnit: [{ unitId: 'u1', code: 'HQ', name: { en: 'Head office' }, employees: 40, unexplained: 3 }],
  unexplained: [DIFF()], unexplainedShown: 1,
};
const READ = ['hrm.parallel_runs.read'];
const MANAGE = [...READ, 'hrm.parallel_runs.manage'];
const ALL = [...MANAGE, 'hrm.parallel_runs.signoff', 'itg.exports.run'];

function serveRuns(over: { runs?: unknown[]; diffs?: unknown[]; denied?: boolean } = {}, extra?: (m: string, u: string, b: Body) => Response | undefined) {
  serve((method, url, body) => {
    const custom = extra?.(method, url, body);
    if (custom) return custom;
    if (over.denied) return problem('errors.access.forbidden', 403);
    if (url.includes('/pay-runs')) return json({ items: [{ id: 'r1', runNo: 'RUN-1', companyId: COMPANY, status: 'locked' }, { id: 'r2', runNo: 'RUN-2', companyId: COMPANY, status: 'calculated' }] });
    if (url.includes('/differences')) return json({ id: 'pr1', compareNo: 1, total: (over.diffs ?? [DIFF()]).length, offset: 0, limit: 50, items: over.diffs ?? [DIFF()] });
    if (url.includes('/report')) return json(REPORT);
    if (url.includes('/parallel-mappings')) return json({ companyId: COMPANY, mappings: [
      { id: 'm1', kind: 'component', legacyCode: 'BSC', componentId: 'c1', componentCode: 'BASIC', employmentId: null, employeeNo: null, isNet: false, validFrom: '2027-01-01', validTo: null, rowVersion: 1 },
      { id: 'm2', kind: 'component', legacyCode: 'NETPAY', componentId: null, componentCode: null, employmentId: null, employeeNo: null, isNet: true, validFrom: '2027-01-01', validTo: '2027-06-30', rowVersion: 1 }] });
    if (url.includes('/parallel-runs')) return json({ companyId: COMPANY, runs: over.runs ?? [RUN()] });
    return json({});
  });
}
const openRun = async (name = 'Open Old system 2') => { await userEvent.click(await screen.findByRole('button', { name })); };
const file = (name = 'legacy.csv') => new File(['k,c,a\nL-1,BSC,1000'], name, { type: 'text/csv' });
const forms = () => sent.filter((c) => c.body instanceof FormData).map((c) => ({ url: c.url, form: Object.fromEntries((c.body as unknown as FormData).entries()) }));

beforeAll(async () => { await serverTextsReady; });
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('FR-HRM-PAY-35 the comparisons', () => {
  it('lists every version with its status, the latest marked, the tolerance and the row count', async () => {
    serveRuns({ runs: [RUN(), RUN({ id: 'pr0', versionNo: 1, status: 'superseded', current: false, toleranceSet: false, tolerancePercent: null, tolerance: undefined })] });
    show(<ParallelScreen />, shell(ALL));
    const table = await screen.findByRole('table', { name: 'Parallel run comparisons' });
    const rows = within(table).getAllByRole('row');
    expect(rows.length).toBe(3);
    expect(within(rows[1]!).getByText('Old system')).toBeTruthy();
    expect(within(rows[1]!).getByText(/latest/)).toBeTruthy();
    expect(within(rows[1]!).getByText('Compared')).toBeTruthy();
    expect(within(rows[1]!).getByText(/1\.25%/)).toBeTruthy(); // the fraction 0.0125 is shown as a percentage by moving the point
    expect(within(rows[2]!).getByText('Replaced')).toBeTruthy();
    expect(within(rows[2]!).getByText('Not set')).toBeTruthy();
  });

  it('shows the empty state and the permission-denied state', async () => {
    serveRuns({ runs: [] });
    show(<ParallelScreen />, shell(READ));
    expect(await screen.findByText(/no comparisons yet/)).toBeTruthy();
    cleanup();
    serveRuns({ denied: true });
    show(<ParallelScreen />, shell(READ));
    expect(await screen.findByText('You do not have access to parallel run comparisons.')).toBeTruthy();
  });

  it('a person without any grant is refused before the server is asked', async () => {
    serveRuns();
    show(<ParallelScreen />, shell([]));
    expect(await screen.findByText('You do not have access to parallel run comparisons.')).toBeTruthy();
    expect(sent.length).toBe(0);
  });

  it('a new comparison needs a locked run and a name, offers only locked runs, and sends the tolerance only when typed', async () => {
    serveRuns({}, (m, u) => (m === 'POST' && u.endsWith('/parallel-runs') ? json(RUN({ id: 'pr9' }), 201) : undefined));
    show(<ParallelScreen />, shell(MANAGE));
    await userEvent.click(await screen.findByRole('button', { name: 'New comparison' }));
    const save = await screen.findByRole('button', { name: 'Create' });
    expect((save as HTMLButtonElement).disabled).toBe(true);
    await userEvent.click(screen.getByRole('button', { name: /Locked pay run/ }));
    expect(screen.queryByRole('option', { name: /RUN-2/ })).toBeNull();
    await userEvent.click(await screen.findByRole('option', { name: /RUN-1/ }));
    expect((save as HTMLButtonElement).disabled).toBe(true);
    await userEvent.type(screen.getByRole('textbox', { name: /Name of the legacy payroll/ }), 'Old system');
    await userEvent.type(screen.getByRole('textbox', { name: /Tolerance amount/ }), '5');
    await userEvent.click(save);
    await vi.waitFor(() => expect(posts().find((p) => p.url.endsWith('/parallel-runs'))?.body).toEqual({ payRunId: 'r1', legacyLabel: 'Old system', toleranceAmount: '5' }));
  });

  it('read-only state and a missing permission hide every action', async () => {
    serveRuns();
    show(<ParallelScreen />, shell(ALL, false));
    expect(screen.queryByRole('button', { name: 'New comparison' })).toBeNull();
    await openRun();
    expect(screen.queryByRole('button', { name: 'Compare' })).toBeNull();
    expect(screen.queryByRole('button', { name: 'Request sign-off' })).toBeNull();
    expect(screen.queryByRole('button', { name: 'Set tolerance' })).toBeNull();
  });

  it('the tolerance is saved as typed and compare and sign-off go to the server', async () => {
    serveRuns({}, (m, u) => {
      if (m === 'PUT' && u.endsWith('/tolerance')) return json(RUN());
      if (m === 'POST' && u.endsWith('/compare')) return json({ id: 'pr1', status: 'compared', compareNo: 2, differences: 7, head: HEAD });
      if (m === 'POST' && u.endsWith('/signoff-request')) return json({ id: 'pr1', status: 'compared', instanceId: 'i1', openTaskIds: ['t1'] }, 202);
      return undefined;
    });
    show(<ParallelScreen />, shell(ALL));
    await openRun();
    await userEvent.click(await screen.findByRole('button', { name: 'Set tolerance' }));
    const amount = screen.getByRole('textbox', { name: /Tolerance amount/ });
    await userEvent.clear(amount);
    await userEvent.type(amount, '2.5');
    await userEvent.click(screen.getByRole('button', { name: 'Save tolerance' }));
    await vi.waitFor(() => expect(sent.find((c) => c.method === 'PUT')?.body).toEqual({ amount: '2.5', percent: '0.0125' }));
    await userEvent.click(await screen.findByRole('button', { name: 'Request sign-off' }));
    expect(await screen.findByRole('link', { name: 'Approvals' })).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: 'Compare' }));
    await vi.waitFor(() => expect(posts().some((p) => p.url.endsWith('/parallel-runs/pr1/compare'))).toBe(true));
  });
});

describe('FR-HRM-PAY-35 the legacy-file import', () => {
  const dialog = async () => {
    await openRun();
    await userEvent.click(await screen.findByRole('button', { name: 'Import legacy file' }));
    return screen.findByRole('dialog');
  };
  const fill = async () => {
    await userEvent.upload(screen.getByLabelText('File'), file());
    await userEvent.type(screen.getByRole('textbox', { name: /Column of the employee key/ }), 'Emp');
    await userEvent.type(screen.getByRole('textbox', { name: /Column of the component code/ }), 'Code');
    await userEvent.type(screen.getByRole('textbox', { name: /Column of the amount/ }), 'Amt');
  };

  it('the preview shows the counts and nothing is stored; the commit then sends the same mapping', async () => {
    const REPORT_OK = { rows: 40, errors: 0, errorRows: [], employees: 10, unmatchedEmployees: 1, unmatchedKeys: ['L-99'], codes: 4, unmappedCodes: 1, unmappedCodeList: ['XYZ'] };
    serveRuns({}, (m, u) => {
      return m === 'POST' && u.endsWith('/import') ? json(REPORT_OK) : undefined;
    });
    show(<ParallelScreen />, shell(MANAGE));
    await dialog();
    await fill();
    const commit = screen.getByRole('button', { name: 'Import' });
    expect((commit as HTMLButtonElement).disabled).toBe(true); // checked first
    await userEvent.click(screen.getByRole('button', { name: 'Check the file' }));
    const report = await screen.findByRole('region', { name: 'Result of the file check' });
    expect(within(report).getByText('L-99', { exact: false })).toBeTruthy();
    expect(within(report).getByText(/XYZ/)).toBeTruthy();
    expect(within(report).getByText('40')).toBeTruthy();
    expect(forms().length).toBe(1);
    expect(forms()[0]!.form.preview).toBe('true');
    expect(JSON.parse(String(forms()[0]!.form.mapping))).toEqual({ employeeKey: 'Emp', componentCode: 'Code', amount: 'Amt' });
    expect((screen.getByRole('button', { name: 'Import' }) as HTMLButtonElement).disabled).toBe(false);
    await userEvent.click(screen.getByRole('button', { name: 'Import' }));
    await vi.waitFor(() => expect(forms().length).toBe(2));
    expect(forms()[1]!.form.preview).toBe('false');
    expect(forms()[1]!.url).toContain('/parallel-runs/pr1/import');
  });

  it('error rows are listed by number and the import cannot be committed', async () => {
    serveRuns({}, (m, u) => (m === 'POST' && u.endsWith('/import')
      ? json({ rows: 3, errors: 1, errorRows: [{ rowNo: 3, field: 'Amt', key: 'errors.hrm.parallel.column_missing' }], employees: 2, unmatchedEmployees: 0, unmatchedKeys: [], codes: 1, unmappedCodes: 0, unmappedCodeList: [] })
      : undefined));
    show(<ParallelScreen />, shell(MANAGE));
    await dialog();
    await fill();
    await userEvent.click(screen.getByRole('button', { name: 'Check the file' }));
    const table = await screen.findByRole('table', { name: 'Rows with errors' });
    expect(within(table).getByText('3')).toBeTruthy();
    expect(within(table).getByText(/no column with this name/)).toBeTruthy();
    expect((screen.getByRole('button', { name: 'Import' }) as HTMLButtonElement).disabled).toBe(true);
  });

  it('a refusal of the file is said in the server\'s words', async () => {
    serveRuns({}, (m, u) => (m === 'POST' && u.endsWith('/import') ? problem('errors.hrm.parallel.file_too_large', 400) : undefined));
    show(<ParallelScreen />, shell(MANAGE));
    await dialog();
    await fill();
    await userEvent.click(screen.getByRole('button', { name: 'Check the file' }));
    expect(await screen.findByText('The file is too large.')).toBeTruthy();
  });
});

describe('FR-HRM-PAY-35 the differences', () => {
  const open = async () => { await openRun(); await userEvent.click(await screen.findByRole('button', { name: 'Differences' })); await screen.findByRole('table', { name: 'Differences' }); };

  it('shows the amounts, the class and the hint of each row', async () => {
    serveRuns();
    show(<ParallelScreen />, shell(MANAGE));
    await open();
    const table = screen.getByRole('table', { name: 'Differences' });
    expect(within(table).getByText('Amount differs')).toBeTruthy();
    expect(within(table).getByText(/had unpaid leave/)).toBeTruthy();
    expect(within(table).getByText(/1,010/)).toBeTruthy();
  });

  it('a person without the salary class sees "Not shown" and never zero', async () => {
    const bare = DIFF();
    delete (bare as Record<string, unknown>).legacyAmount; delete (bare as Record<string, unknown>).ourAmount; delete (bare as Record<string, unknown>).difference;
    serveRuns({ diffs: [bare] });
    show(<ParallelScreen />, shell(MANAGE));
    await open();
    expect(screen.getAllByText('Not shown').length).toBe(3);
    expect(screen.queryByText(/0\.00/)).toBeNull();
  });

  it('the filters go to the server', async () => {
    serveRuns();
    show(<ParallelScreen />, shell(MANAGE));
    await open();
    await userEvent.click(screen.getByRole('checkbox', { name: 'Unexplained only' }));
    await vi.waitFor(() => expect(sent.some((c) => c.url.includes('/differences') && c.url.includes('unexplained=true'))).toBe(true));
    await userEvent.click(screen.getByRole('button', { name: /Class/ }));
    await userEvent.click(await screen.findByRole('option', { name: 'Rounding' }));
    await vi.waitFor(() => expect(sent.some((c) => c.url.includes('class=rounding'))).toBe(true));
  });

  it('accepting needs a reason and goes to the server with the chosen rows', async () => {
    serveRuns({ diffs: [DIFF(), DIFF({ id: 'd2', employeeNo: 'E-002' })] }, (m, u) => (m === 'POST' && u.endsWith('/accept') ? json({ accepted: 1 }) : undefined));
    show(<ParallelScreen />, shell(MANAGE));
    await open();
    const accept = screen.getByRole('button', { name: 'Accept' });
    expect((accept as HTMLButtonElement).disabled).toBe(true); // no row chosen
    await userEvent.click(screen.getByRole('checkbox', { name: 'Select E-001 BASIC' }));
    await userEvent.click(accept);
    const save = await screen.findByRole('button', { name: 'Save' });
    expect((save as HTMLButtonElement).disabled).toBe(true); // no reason yet
    await userEvent.type(screen.getByRole('textbox', { name: /Reason/ }), 'Unpaid leave in the old system');
    await userEvent.click(save);
    await vi.waitFor(() => expect(posts().find((p) => p.url.endsWith('/accept'))?.body).toEqual({ differenceIds: ['d1'], reason: 'Unpaid leave in the old system', accepted: true }));
  });

  it('assigning sends the person and the comment', async () => {
    serveRuns({}, (m, u) => (m === 'POST' && u.endsWith('/assign') ? json({ assigned: 1 }) : undefined));
    show(<ParallelScreen />, shell(MANAGE));
    await open();
    await userEvent.click(screen.getByRole('checkbox', { name: 'Select E-001 BASIC' }));
    await userEvent.click(screen.getByRole('button', { name: 'Hand over' }));
    await userEvent.type(await screen.findByRole('textbox', { name: /User to hand over to/ }), 'u-77');
    await userEvent.type(screen.getByRole('textbox', { name: 'Comment' }), 'Please check');
    await userEvent.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Hand over' }));
    await vi.waitFor(() => expect(posts().find((p) => p.url.endsWith('/assign'))?.body).toEqual({ differenceIds: ['d1'], assignedTo: 'u-77', comment: 'Please check' }));
  });

  it('a reader has no way to accept or hand over, and a refusal is shown in the server\'s words', async () => {
    serveRuns();
    show(<ParallelScreen />, shell(READ));
    await open();
    expect(screen.queryByRole('button', { name: 'Accept' })).toBeNull();
    expect(screen.queryByRole('checkbox', { name: /Select/ })).toBeNull();
    cleanup();
    serveRuns({}, (m, u) => (m === 'POST' && u.endsWith('/accept') ? problem('errors.hrm.parallel.not_acceptable', 409) : undefined));
    show(<ParallelScreen />, shell(MANAGE));
    await open();
    await userEvent.click(screen.getByRole('checkbox', { name: 'Select E-001 BASIC' }));
    await userEvent.click(screen.getByRole('button', { name: 'Accept' }));
    await userEvent.type(await screen.findByRole('textbox', { name: /Reason/ }), 'x');
    await userEvent.click(screen.getByRole('button', { name: 'Save' }));
    expect(await screen.findByText(/Only differences that need attention can be accepted/)).toBeTruthy();
  });

  it('a comparison not yet worked out says so', async () => {
    serveRuns({ runs: [RUN({ status: 'imported' })] });
    show(<ParallelScreen />, shell(MANAGE));
    await openRun();
    await userEvent.click(await screen.findByRole('button', { name: 'Differences' }));
    expect(await screen.findByText(/Import the legacy file and compare first/)).toBeTruthy();
  });
});

describe('FR-HRM-PAY-35 the report', () => {
  it('G23_B95 shows the accepted differences as a figure of their own, from a real answer of the server', async () => {
    serveRuns({}, (_m, u) => (u.includes('/report') ? json(REAL_REPORT) : undefined));
    show(<ParallelScreen />, shell(ALL));
    await openRun();
    await userEvent.click(await screen.findByRole('button', { name: 'Report' }));
    const facts = await screen.findByLabelText('Head figures');
    const value = (name: string) => within(facts).getByText(name).nextElementSibling?.textContent;
    expect(REAL_REPORT.head).toMatchObject({ employees: 3, matching: 1, withinTolerance: 0, accepted: 2, differing: 0, unexplained: 0 });
    expect(value('Differing, but accepted with a reason')).toBe('2');
    expect(value('Within tolerance')).toBe('0');
    expect(value('Share matching (without the accepted ones)')).toBe('33.3%');
    expect(value('Net difference accepted')).toMatch(/500/);
  });

  it('G23_B95 a sign-off asked for too early is refused in words with the number', async () => {
    serveRuns({}, (m, u) => (m === 'POST' && u.endsWith('/signoff-request')
      ? new Response(JSON.stringify({ title: 'errors.hrm.parallel.unexplained', status: 409, count: 3 }), { status: 409, headers: { 'Content-Type': 'application/problem+json' } }) : undefined));
    show(<ParallelScreen />, shell(ALL));
    await openRun();
    await userEvent.click(await screen.findByRole('button', { name: 'Request sign-off' }));
    expect(await screen.findByText(/Differences not explained yet: 3\./)).toBeTruthy();
  });

  it('shows the head figures and the tables, offers the export and prints through the browser', async () => {
    const print = vi.fn();
    vi.stubGlobal('print', print);
    serveRuns();
    show(<ParallelScreen />, shell(ALL));
    await openRun();
    await userEvent.click(await screen.findByRole('button', { name: 'Report' }));
    const facts = await screen.findByLabelText('Head figures');
    expect(within(facts).getByText('75.0%')).toBeTruthy();
    expect(within(facts).getByText('Total net difference')).toBeTruthy();
    expect(within(facts).getByText(/1\.25%/)).toBeTruthy();
    expect(screen.getByRole('table', { name: 'By class' })).toBeTruthy();
    expect(within(screen.getByRole('table', { name: 'By component' })).getByText('BASIC')).toBeTruthy();
    expect(within(screen.getByRole('table', { name: 'By unit' })).getByText('Head office')).toBeTruthy();
    expect(screen.getByRole('table', { name: 'Unexplained differences' })).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Export' })).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: 'Print or save as PDF' }));
    expect(print).toHaveBeenCalledTimes(1);
  });

  it('a person without the salary class sees "Not shown" for the money figures', async () => {
    serve((_method, url) => {
      if (url.includes('/report')) return json({ ...REPORT, head: { ...HEAD, totalNetDifference: null }, byComponent: [{ ...REPORT.byComponent[0]!, totalDifference: null }], unexplained: [{ ...DIFF(), difference: undefined }] });
      if (url.includes('/parallel-runs')) return json({ companyId: COMPANY, runs: [RUN()] });
      return json({});
    });
    show(<ParallelScreen />, shell(READ));
    await openRun();
    await userEvent.click(await screen.findByRole('button', { name: 'Report' }));
    await screen.findByLabelText('Head figures');
    expect(screen.getAllByText('Not shown').length).toBe(3);
    expect(screen.queryByRole('button', { name: 'Export' })).toBeNull();
  });
});

describe('FR-HRM-PAY-35 the mappings', () => {
  const open = async () => { await userEvent.click(await screen.findByRole('tab', { name: 'Mappings' })); await screen.findByRole('table', { name: 'Mappings' }); };

  it('lists the mappings with net pay named and an open end', async () => {
    serveRuns();
    show(<ParallelScreen />, shell(MANAGE));
    await open();
    expect(screen.getByText('BSC')).toBeTruthy();
    expect(screen.getByText('Net pay')).toBeTruthy();
    expect(screen.getAllByText('Open').length).toBeGreaterThan(0);
    expect(screen.getByRole('button', { name: 'End BSC' })).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'End NETPAY' })).toBeNull(); // already ended
  });

  it('adds a mapping with a date and ends one', async () => {
    serveRuns({}, (m, u) => (m === 'POST' && (u.endsWith('/parallel-mappings') || u.endsWith('/end')) ? json({ id: 'm9' }, 201) : undefined));
    show(<ParallelScreen />, shell(MANAGE));
    await open();
    await userEvent.click(screen.getByRole('button', { name: 'Add mapping' }));
    await userEvent.type(await screen.findByRole('textbox', { name: /Legacy code/ }), 'ALW');
    await userEvent.type(screen.getByRole('textbox', { name: /Maps to/ }), 'HRA');
    const save = screen.getByRole('button', { name: 'Save mapping' });
    expect((save as HTMLButtonElement).disabled).toBe(true); // no date yet
    await userEvent.type(screen.getByRole('group', { name: /Valid from/ }), '01012027');
    await vi.waitFor(() => expect((save as HTMLButtonElement).disabled).toBe(false));
    await userEvent.click(save);
    await vi.waitFor(() => expect(posts().find((p) => p.url.endsWith('/parallel-mappings'))?.body).toEqual({ companyId: COMPANY, kind: 'component', legacyCode: 'ALW', target: 'HRA', validFrom: '2027-01-01' }));
    await userEvent.click(screen.getByRole('button', { name: 'End BSC' }));
    await vi.waitFor(() => expect(posts().some((p) => p.url.endsWith('/parallel-mappings/m1/end'))).toBe(true));
  });

  it('a mapping file is checked first and imported only after a clean check', async () => {
    serveRuns({}, (m, u) => (m === 'POST' && u.endsWith('/parallel-mappings/import') ? json({ rows: 4, errors: 0, errorRows: [], created: 4 }) : undefined));
    show(<ParallelScreen />, shell(MANAGE));
    await open();
    await userEvent.click(screen.getByRole('button', { name: 'Import mapping file' }));
    await userEvent.upload(await screen.findByLabelText('File'), file('maps.csv'));
    const commit = screen.getByRole('button', { name: 'Import' });
    expect((commit as HTMLButtonElement).disabled).toBe(true);
    await userEvent.click(screen.getByRole('button', { name: 'Check the file' }));
    await screen.findByText(/no errors/);
    await userEvent.click(screen.getByRole('button', { name: 'Import' }));
    await vi.waitFor(() => expect(forms().length).toBe(2));
    expect(forms().map((f) => f.form.preview)).toEqual(['true', 'false']);
    expect(forms()[0]!.form.companyId).toBe(COMPANY);
  });

  it('a reader sees the list without any way to change it', async () => {
    serveRuns();
    show(<ParallelScreen />, shell(READ));
    await open();
    expect(screen.queryByRole('button', { name: 'Add mapping' })).toBeNull();
    expect(screen.queryByRole('button', { name: 'End BSC' })).toBeNull();
  });
});

describe('both languages carry the same texts', () => {
  it('every English key has an Urdu text with the same placeholders', () => {
    const urdu = ur as Record<string, string>;
    for (const [key, text] of Object.entries(en as Record<string, string>)) {
      expect(urdu[key], key).toBeTruthy();
      expect([...text.matchAll(/\{(\w+)\}/g)].map((m) => m[1]).sort()).toEqual([...urdu[key]!.matchAll(/\{(\w+)\}/g)].map((m) => m[1]).sort());
    }
    expect(Object.keys(urdu).length).toBe(Object.keys(en).length);
  });
});
