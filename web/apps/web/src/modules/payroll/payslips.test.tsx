// The payslip and payroll report screens (slice S1.40b; FR-HRM-PAY-28, FR-HRM-PAY-29, GHR-06): the employee's own list with exact money and the two downloads, the slip password (sent once, never
// shown back), the run's payslip status with making and resending, the reports with totals and the left-out rows, the denied and empty states, and the texts in both languages.
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { Route, Routes } from 'react-router';
import { serverTextsReady } from '@erp/i18n';
import en from '@erp/i18n/messages/payslips.en.json';
import ur from '@erp/i18n/messages/payslips.ur.json';
import { json, posts, sent, serve, shell, show } from '../hrm/leave-test-kit';
import MyPayslipsPage from './my-payslips';
import RunPayslipsPage from './run-payslips';
import PayrollReportsPage from './payroll-reports';
import { MyPayslipsWidget } from './payslip-widget';

const SLIP = (o: Record<string, unknown> = {}) => ({
  id: 's1', employmentId: 'e1', version: 1, runNo: 'PR-2026-11-001', taxYear: 2026, periodNo: 5, startDate: '2026-11-01', endDate: '2026-11-30', paymentDate: '2026-11-30', currencyCode: 'PKR',
  generatedAt: '2026-11-30T05:00:00Z', readAt: null, net: 123456.5, ...o,
});
const PASSWORD = (o: Record<string, unknown> = {}) => ({ hasEmployment: true, rule: 'user_set', isSet: false, setAt: null, minLength: 8, maxLength: 128, protectorAvailable: true, ...o });
const RUN_STATUS = (o: Record<string, unknown> = {}) => ({
  runId: 'r1', runStatus: 'locked', canGenerate: true, summary: { results: 2, generated: 1, missing: 1, noticesQueued: 1, noticesSkipped: 0 },
  items: [
    { resultId: 'x1', employmentId: 'e1', employeeNo: 'E-1', payslip: { id: 's1', version: 1, generatedAt: '2026-11-30T05:00:00Z', readAt: null }, notice: { status: 'queued', reason: null, attempt: 1, at: '2026-11-30T05:01:00Z' } },
    { resultId: 'x2', employmentId: 'e2', employeeNo: 'E-2', payslip: null, notice: null },
  ], ...o,
});
const RUN = { id: 'r1', runNo: 'PR-2026-11-001', currencyCode: 'PKR', status: 'locked' };
const REPORTS = { reports: [
  { code: 'register', exportType: 'hrm.rpt_pay_register', columns: [{ jsonName: 'employeeNo', fieldClass: null }, { jsonName: 'net', fieldClass: 'salary' }] },
  { code: 'bank_advice', exportType: 'hrm.rpt_pay_bank_advice', columns: [{ jsonName: 'employeeNo', fieldClass: null }, { jsonName: 'amount', fieldClass: 'salary' }] },
] };
const REPORT = (o: Record<string, unknown> = {}) => ({
  code: 'register', runId: 'r1', runNo: 'PR-2026-11-001', runStatus: 'locked', currencyCode: 'PKR', columns: [{ jsonName: 'employeeNo', fieldClass: null }, { jsonName: 'net', fieldClass: 'salary' }],
  rows: [{ employeeNo: 'E-1', net: 90000.25 }, { employeeNo: 'E-2', net: 750 }], total: 2, totals: { employees: 2, net: 90750.25 }, hiddenRows: 0, ...o,
});

beforeAll(async () => { await serverTextsReady; });
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

const minePage = (permissions = ['hrm.pay_results.read'], slips: unknown[] = [SLIP()], password: unknown = PASSWORD(), handler?: (method: string, url: string, body: unknown) => Response | undefined) => {
  serve((method, url, body) => {
    const custom = handler?.(method, url, body);
    if (custom) return custom;
    if (url.endsWith('/my/payslips')) return json({ items: slips });
    if (url.endsWith('/my/payslip-password')) return json(password);
    return json({});
  });
  show(<Routes><Route path="/me/payslips" element={<MyPayslipsPage />} /></Routes>, shell(permissions), '/me/payslips');
};

describe('FR_HRM_PAY_28 my payslips', () => {
  it('FR_HRM_PAY_28 lists the employee own payslips with exact money, the period and the new mark', async () => {
    minePage();
    await screen.findByRole('heading', { name: 'My payslips' });
    const table = screen.getByRole('table', { name: 'Your payslips' });
    expect(within(table).getByText(/123,456\.50/)).toBeTruthy();
    expect(within(table).getByText('2026 · period 5')).toBeTruthy();
    expect(within(table).getByText('New')).toBeTruthy();
    expect(within(table).getByRole('button', { name: /Download the payslip of 2026 · period 5 as a PDF/ })).toBeTruthy();
    expect(within(table).getByRole('button', { name: /password-protected copy/ })).toBeTruthy();
  });

  it('FR_HRM_PAY_28 shows the empty state and a person with no employment is told so', async () => {
    minePage(['hrm.pay_results.read'], []);
    expect(await screen.findByText(/You have no payslips yet/)).toBeTruthy();
    cleanup();
    minePage(['hrm.pay_results.read'], [], PASSWORD({ hasEmployment: false }));
    expect(await screen.findByText(/You have no employment, so there are no payslips/)).toBeTruthy();
  });

  it('FR_HRM_PAY_28 sends the chosen slip password once and never shows it back', async () => {
    minePage(['hrm.pay_results.read'], [SLIP()], PASSWORD(), (method, url) => (method === 'PUT' && url.endsWith('/my/payslip-password') ? json({ isSet: true, setAt: '2026-12-01T05:00:00Z' }) : undefined));
    await screen.findByRole('heading', { name: 'Password of the protected copy' });
    expect(screen.getByText('You have not chosen a password yet.')).toBeTruthy();
    await userEvent.type(screen.getByLabelText(/New password/), 'alpha-alpha-alpha-1');
    await userEvent.click(screen.getByRole('button', { name: 'Save password' }));
    await waitFor(() => expect(sent.some((c) => c.method === 'PUT' && c.url === '/api/hrm/my/payslip-password')).toBe(true));
    expect(sent.find((c) => c.method === 'PUT')?.body).toEqual({ password: 'alpha-alpha-alpha-1' });
    await waitFor(() => expect((screen.getByLabelText(/New password/) as HTMLInputElement).value).toBe(''));
    expect(document.body.textContent).not.toContain('alpha-alpha-alpha-1');
  });

  it('FR_HRM_PAY_28 explains the id rule without a password field, and says when the protecting tool is missing', async () => {
    minePage(['hrm.pay_results.read'], [SLIP()], PASSWORD({ rule: 'id_digits_birth_year', protectorAvailable: false }));
    await screen.findByText(/made from your national ID and your year of birth/);
    expect(screen.queryByLabelText(/New password/)).toBeNull();
    expect(screen.getByText(/not installed on the server/)).toBeTruthy();
    expect(screen.queryByRole('button', { name: /password-protected copy/ })).toBeNull();
  });

  it('FR_HRM_PAY_28 shows the denied state', async () => {
    serve(() => new Response(JSON.stringify({ title: 'errors.access.forbidden', status: 403 }), { status: 403, headers: { 'Content-Type': 'application/problem+json' } }));
    show(<Routes><Route path="/me/payslips" element={<MyPayslipsPage />} /></Routes>, shell([]), '/me/payslips');
    expect(await screen.findByText('You may not open payslips.')).toBeTruthy();
  });
});

describe('FR_HRM_PAY_28 the payslips of a run', () => {
  const runPage = (permissions = ['hrm.pay.payslip.read_all', 'hrm.pay.payslip.generate', 'hrm.pay.payslip.resend'], data: unknown = RUN_STATUS(), handler?: (method: string, url: string, body: unknown) => Response | undefined) => {
    serve((method, url, body) => {
      const custom = handler?.(method, url, body);
      if (custom) return custom;
      if (url.endsWith('/summary')) return json({ ...RUN, employeeCount: 2, stageLog: [], employees: {}, rowVersion: 1 });
      if (url.includes('/payslips')) return json(data);
      return json({});
    });
    show(<Routes><Route path="/payroll/runs/:id/payslips" element={<RunPayslipsPage />} /></Routes>, shell(permissions), '/payroll/runs/r1/payslips');
  };

  it('FR_HRM_PAY_28 shows who has a payslip and whose notice went out, without any amount', async () => {
    runPage();
    await screen.findByRole('heading', { name: 'Payslips of PR-2026-11-001' });
    const table = screen.getByRole('table', { name: 'Payslips of the run' });
    expect(within(table).getByText('E-1')).toBeTruthy();
    expect(within(table).getByText('Version 1')).toBeTruthy();
    expect(within(table).getByText('No payslip yet')).toBeTruthy();
    expect(within(table).getByText('Queued')).toBeTruthy();
    expect(document.body.textContent).not.toMatch(/PKR/);
  });

  it('FR_HRM_PAY_28 asks for the missing payslips, or every one again, and resends a notice', async () => {
    runPage(undefined, RUN_STATUS(), (method, url) => {
      if (method === 'POST' && url.endsWith('/payslips')) return json({ runId: 'r1', jobRunId: 'j1', regenerate: false }, 202);
      if (method === 'POST' && url.endsWith('/resend')) return json({ payslipId: 's1', attempt: 2, status: 'queued', reason: null });
      return undefined;
    });
    await screen.findByRole('heading', { name: /Payslips of/ });
    await userEvent.click(screen.getByRole('button', { name: 'Make the missing payslips' }));
    await waitFor(() => expect(posts().some((c) => c.url === '/api/hrm/pay-runs/r1/payslips')).toBe(true));
    expect(posts().find((c) => c.url === '/api/hrm/pay-runs/r1/payslips')?.body).toEqual({ regenerate: false });
    await userEvent.click(screen.getByRole('button', { name: 'Make every payslip again' }));
    await waitFor(() => expect(posts().filter((c) => c.url === '/api/hrm/pay-runs/r1/payslips')).toHaveLength(2));
    expect(posts().filter((c) => c.url === '/api/hrm/pay-runs/r1/payslips')[1]?.body).toEqual({ regenerate: true });
    await userEvent.click(screen.getByRole('button', { name: 'Send the notice of E-1 again' }));
    await waitFor(() => expect(posts().some((c) => c.url === '/api/hrm/payslips/s1/resend')).toBe(true));
  });

  it('FR_HRM_PAY_28 offers nothing to make before the run is locked, and nothing without the right', async () => {
    runPage(undefined, RUN_STATUS({ runStatus: 'approved', canGenerate: false }));
    expect(await screen.findByText('Payslips are made only after the run is locked.')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Make the missing payslips' })).toBeNull();
    cleanup();
    runPage(['hrm.pay.payslip.read_all']);
    await screen.findByRole('heading', { name: /Payslips of/ });
    expect(screen.queryByRole('button', { name: 'Make the missing payslips' })).toBeNull();
    expect(screen.queryByRole('button', { name: /Send the notice/ })).toBeNull();
    cleanup();
    runPage([]);
    expect(await screen.findByText('You may not open the payslips of this run.')).toBeTruthy();
  });
});

describe('FR_HRM_PAY_29 the payroll reports', () => {
  const reportsPage = (permissions = ['hrm.pay_reports.read'], answer: unknown = REPORT()) => {
    serve((_method, url) => {
      if (url.startsWith('/api/hrm/payroll-reports/')) return json(answer);
      if (url === '/api/hrm/payroll-reports') return json(REPORTS);
      if (url.startsWith('/api/hrm/pay-runs')) return json({ items: [RUN, { id: 'r0', runNo: 'PR-2026-10-001', status: 'calculated', currencyCode: 'PKR' }] });
      return json({});
    });
    show(<Routes><Route path="/payroll/reports" element={<PayrollReportsPage />} /></Routes>, shell(permissions), '/payroll/reports');
  };

  it('FR_HRM_PAY_29 asks for a run first, then shows the rows with exact money and the totals', async () => {
    reportsPage();
    await screen.findByRole('heading', { name: 'Payroll reports' });
    expect(await screen.findByText('Choose a run to see its reports.')).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: /Payroll run/ }));
    await userEvent.click(await screen.findByRole('option', { name: 'PR-2026-11-001' }));
    expect(screen.queryByRole('option', { name: 'PR-2026-10-001' })).toBeNull(); // a run that is not locked has no reports yet
    const table = await screen.findByRole('table');
    expect(within(table).getByText('E-1')).toBeTruthy();
    expect(within(table).getByText(/90,000\.25/)).toBeTruthy();
    expect(screen.getByText(/90,750\.25/, { selector: 'dd *, dd' })).toBeTruthy();
    expect(sent.some((c) => c.url.startsWith('/api/hrm/payroll-reports/register?runId=r1'))).toBe(true);
  });

  it('FR_HRM_PAY_29 says how many rows are left out when field security hides salary', async () => {
    reportsPage(['hrm.pay_reports.read'], REPORT({ rows: [], total: 0, totals: {}, hiddenRows: 3 }));
    await userEvent.click(await screen.findByRole('button', { name: /Payroll run/ }));
    await userEvent.click(await screen.findByRole('option', { name: 'PR-2026-11-001' }));
    expect(await screen.findByText(/3 rows are left out because your access does not include salary amounts/)).toBeTruthy();
    expect(screen.getByText('This report has no rows for the people you may see.')).toBeTruthy();
  });

  it('FR_HRM_PAY_29 shows the denied state', async () => {
    serve(() => new Response(JSON.stringify({ title: 'errors.access.forbidden', status: 403 }), { status: 403, headers: { 'Content-Type': 'application/problem+json' } }));
    show(<Routes><Route path="/payroll/reports" element={<PayrollReportsPage />} /></Routes>, shell([]), '/payroll/reports');
    expect(await screen.findByText('You may not open the payroll reports.')).toBeTruthy();
  });
});

describe('FR_HRM_SSP_01 the home tile', () => {
  it('FR_HRM_SSP_01 counts the payslips not opened yet and links to the page', async () => {
    serve(() => json({ items: [SLIP(), SLIP({ id: 's2', readAt: '2026-11-30T06:00:00Z' })] }));
    show(<ul><MyPayslipsWidget /></ul>, shell(['hrm.pay_results.read']), '/');
    expect(await screen.findByText('You have 1 new payslip')).toBeTruthy();
    expect(screen.getByRole('link', { name: 'Open my payslips' }).getAttribute('href')).toBe('/me/payslips');
  });
});

describe('FR_HRM_PAY_28 texts in both languages', () => {
  it('FR_HRM_PAY_28 has the same keys in English and Urdu and no empty text', () => {
    expect(Object.keys(ur).sort()).toEqual(Object.keys(en).sort());
    for (const [key, value] of Object.entries(ur)) expect(value.trim().length, key).toBeGreaterThan(0);
    for (const key of Object.keys(en).filter((k) => k.startsWith('rpt.col.'))) expect(key.length).toBeGreaterThan(8);
  });
});
