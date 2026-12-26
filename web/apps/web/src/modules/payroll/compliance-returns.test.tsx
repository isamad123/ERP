// Returns and tax certificates screens (slice S1.46b; FR-HRM-CPL-02, CPL-05): the returns list with every version, making a return (the template, the locked runs and the period go to the server),
// the certificates list with the provisional mark and no figures without the salary class, the employee's own certificates on the tax page, the denied states and the texts in both languages.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import en from '@erp/i18n/messages/compliance.en.json';
import ur from '@erp/i18n/messages/compliance.ur.json';
import { json, problem, sent, serve, shell, show } from '../hrm/leave-test-kit';
import ComplianceScreen from './compliance';
import { MyCertificates } from './my-certificates';

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

const ret = (o: Record<string, unknown> = {}) => ({
  id: 'r1', companyId: 'co1', kind: 'return', returnCode: 'TESTRET', periodLabel: '2026-07', versionNo: 1, sourceRunIds: ['run1'], complianceTaskId: null, templateCode: 'TESTRET', templateVersion: 1,
  rowCount: 2, reason: null, createdAt: '2026-08-02T05:00:00Z', createdBy: 'u1', hasFile: true, ...o,
});
const FIGURES = { currency: 'TEST', gross: '1000.0000', deductions: '100.0000', net: '900.0000', taxableIncome: '1000.0000', taxDeducted: '50.0000', slabTaxableIncome: '1000.0000', slabTax: '50.0000', separateTaxedIncome: '0.0000', separateTax: '0.0000', periods: 1, previousEmployerTaxableIncome: '0.0000', previousEmployerTaxDeducted: '0.0000' };
const cert = (o: Record<string, unknown> = {}) => ({
  id: 'c1', companyId: 'co1', employmentId: 'e1', employeeNo: 'E-1', employeeName: 'Amna Test', taxYear: 2026, versionNo: 1, provisional: true, sourceRunIds: ['run1'], templateCode: 'TESTCERT', templateVersion: 1,
  reason: null, createdAt: '2026-08-02T05:00:00Z', figures: FIGURES, ...o,
});
const tpl = { id: 'tp1', companyId: 'co1', code: 'TESTRET', name: { en: 'Test return', ur: 'ٹیسٹ ریٹرن' }, kind: 'return', registerKind: null, authority: 'TEST AUTHORITY', fileType: 'csv', layout: { documentTemplate: 'test_doc' }, source: 'pack', versionNo: 1, isActive: true, rowVersion: 1 };

const BASE = ['hrm.compliance_tasks.read'];
const RETURNS = [...BASE, 'hrm.statutory_returns.read', 'hrm.statutory_returns.generate'];
const CERTS = [...BASE, 'hrm.pay.tax_certificate.read_all', 'hrm.pay.tax_certificate.generate'];

const serveAll = (extra?: (method: string, url: string, body: Record<string, unknown> | undefined) => Response | null) => serve((method, url, body) => {
  const own = extra?.(method, url, body);
  if (own) return own;
  if (url.includes('/api/hrm/compliance/tasks')) return json({ items: [], total: 0 });
  if (url.includes('/api/hrm/compliance/returns') && method === 'GET') return json({ items: [ret(), ret({ id: 'r2', versionNo: 2, reason: 'corrected' })] });
  if (url.includes('/api/hrm/compliance/templates') && method === 'GET') return json({ items: [tpl] });
  if (url.includes('/api/hrm/pay-runs')) return json({ items: [{ id: 'run1', runNo: 'RUN-1', companyId: 'co1', status: 'locked' }, { id: 'run2', runNo: 'RUN-2', companyId: 'co1', status: 'calculated' }] });
  if (url.includes('/api/hrm/tax-certificates') && method === 'GET') return json({ items: [cert(), cert({ id: 'c2', employeeName: 'Bilal Test', employeeNo: 'E-2', figures: null, provisional: false })] });
  return json({});
});

describe('FR-HRM-CPL-02 returns', () => {
  it('lists every version of a return with its runs and lines and downloads a file', async () => {
    serveAll();
    show(<ComplianceScreen />, shell(RETURNS));
    await userEvent.click(await screen.findByRole('tab', { name: 'Returns' }));
    const table = await screen.findByRole('region', { name: 'Returns' });
    expect(within(table).getAllByText('TESTRET').length).toBe(2);
    expect(within(table).getByText('Corrected')).toBeTruthy();
    expect(within(table).getAllByRole('button', { name: 'Download' }).length).toBe(2);
  });

  it('makes a return: only the template\'s company runs that are locked are offered, and the choice goes to the server', async () => {
    serveAll((method, url) => (url.endsWith('/returns/generate') && method === 'POST' ? json(ret({ id: 'r3', versionNo: 3 }), 201) : null));
    show(<ComplianceScreen />, shell(RETURNS));
    await userEvent.click(await screen.findByRole('tab', { name: 'Returns' }));
    await userEvent.click(await screen.findByRole('button', { name: 'Make a return' }));
    const make = await screen.findByRole('button', { name: 'Make the return' });
    expect((make as HTMLButtonElement).disabled).toBe(true);
    await userEvent.click(screen.getByRole('button', { name: /Return template/ }));
    await userEvent.click(await screen.findByRole('option', { name: /TESTRET/ }));
    await userEvent.type(screen.getByRole('textbox', { name: /Period/ }), '2026-07');
    expect(await screen.findByRole('checkbox', { name: /RUN-1/ })).toBeTruthy();
    await userEvent.click(screen.getByRole('checkbox', { name: /RUN-1/ }));
    await userEvent.click(make);
    await vi.waitFor(() => expect(sent.some((c) => c.url.endsWith('/returns/generate'))).toBe(true));
    expect(sent.find((c) => c.url.endsWith('/returns/generate'))!.body).toEqual({ templateId: 'tp1', payRunIds: ['run1'], periodLabel: '2026-07' });
  });

  it('shows the server\'s words when a return is refused and keeps the dialog open', async () => {
    serveAll((method, url) => (url.endsWith('/returns/generate') && method === 'POST' ? problem('errors.hrm.return.run_not_final') : null));
    show(<ComplianceScreen />, shell(RETURNS));
    await userEvent.click(await screen.findByRole('tab', { name: 'Returns' }));
    await userEvent.click(await screen.findByRole('button', { name: 'Make a return' }));
    await userEvent.click(screen.getByRole('button', { name: /Return template/ }));
    await userEvent.click(await screen.findByRole('option', { name: /TESTRET/ }));
    await userEvent.type(screen.getByRole('textbox', { name: /Period/ }), 'P1');
    await userEvent.click(await screen.findByRole('checkbox', { name: /RUN-1/ }));
    await userEvent.click(screen.getByRole('button', { name: 'Make the return' }));
    expect(await screen.findByText(/locked or later/)).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Make the return' })).toBeTruthy();
  });

  it('hides the tab without the right', async () => {
    serveAll();
    show(<ComplianceScreen />, shell(BASE));
    await screen.findByRole('tab', { name: 'Calendar' });
    expect(screen.queryByRole('tab', { name: 'Returns' })).toBeNull();
    expect(screen.queryByRole('tab', { name: 'Tax certificates' })).toBeNull();
  });
});

describe('FR-HRM-CPL-05 tax certificates', () => {
  it('lists certificates with the provisional mark and no figures where the salary class is missing', async () => {
    serveAll();
    show(<ComplianceScreen />, shell(CERTS));
    await userEvent.click(await screen.findByRole('tab', { name: 'Tax certificates' }));
    const table = await screen.findByRole('region', { name: 'Tax certificates' });
    expect(within(table).getByText('Amna Test')).toBeTruthy();
    expect(within(table).getAllByText('Provisional').length).toBe(1);
    expect(within(table).getAllByLabelText('Not shown without the salary class').length).toBe(2); // taxable income and tax of the one certificate
  });

  it('asks for the certificates of a year as a background job, with the new-version choice', async () => {
    serveAll((method, url) => (url.endsWith('/tax-certificates/generate') && method === 'POST' ? json({ jobRunId: 'j1' }, 202) : null));
    show(<ComplianceScreen />, shell(CERTS), '/');
    await userEvent.click(await screen.findByRole('tab', { name: 'Tax certificates' }));
    const make = await screen.findByRole('button', { name: 'Make the certificates' });
    expect((make as HTMLButtonElement).disabled).toBe(true);
    await userEvent.type(screen.getByRole('textbox', { name: /Tax year/ }), '2026');
    await userEvent.click(screen.getByRole('checkbox', { name: /new version/ }));
    await userEvent.click(make);
    await vi.waitFor(() => expect(sent.some((c) => c.url.endsWith('/tax-certificates/generate'))).toBe(true));
    expect(sent.find((c) => c.url.endsWith('/tax-certificates/generate'))!.body).toMatchObject({ taxYear: 2026, regenerate: true });
    expect(await screen.findByText(/being made/)).toBeTruthy();
  });

  it('names the people no certificate is made for, with the server\'s reason', async () => {
    serveAll((method, url) => (url.includes('/api/hrm/tax-certificates') && method === 'GET'
      ? json({ items: [cert()], withheld: [{ employmentId: 'e9', employeeNo: 'E-9', employeeName: 'Chanda Test', reason: 'errors.hrm.return.certificate_tax_differs' }] }) : null));
    show(<ComplianceScreen />, shell(CERTS));
    await userEvent.click(await screen.findByRole('tab', { name: 'Tax certificates' }));
    expect(await screen.findByText('1 employee has no certificate for this year')).toBeTruthy();
    expect(screen.getByText('Chanda Test')).toBeTruthy();
    expect(screen.getByText(/do not match the payslips of the year/)).toBeTruthy();
    expect(within(screen.getByRole('region', { name: 'Tax certificates' })).getByText('Amna Test')).toBeTruthy(); // everybody else has one
  });

  it('shows the employee only their own certificates, with the provisional mark, and nothing when there are none', async () => {
    serveAll((_method, url) => (url.endsWith('/api/hrm/my/tax-certificates') ? json({ items: [cert()] }) : null));
    show(<MyCertificates />, shell(['hrm.pay_results.read']));
    const table = await screen.findByRole('region', { name: 'My tax certificates' });
    expect(within(table).getByText('Provisional')).toBeTruthy();
    expect(within(table).getByRole('button', { name: 'Download' })).toBeTruthy();
    expect(sent.some((c) => c.url.endsWith('/api/hrm/my/tax-certificates'))).toBe(true);
    cleanup();
    serveAll((_method, url) => (url.endsWith('/api/hrm/my/tax-certificates') ? json({ items: [] }) : null));
    show(<MyCertificates />, shell(['hrm.pay_results.read']));
    await vi.waitFor(() => expect(screen.queryByRole('region', { name: 'My tax certificates' })).toBeNull());
  });
});

describe('the texts', () => {
  it('has every returns and certificates text in both languages', () => {
    const keys = Object.keys(en).filter((k) => /^cpl\.(ret|cert|mycert|tab\.(returns|certificates))/.test(k));
    expect(keys.length).toBeGreaterThan(40);
    expect(keys.filter((k) => !(k in ur))).toEqual([]);
  });
});
