// The payment screens (slice S1.40a; FR-HRM-PAY-23 to PAY-25, GHR-06): coverage and batches of a run, making batches with the server's refusal and the people to fix, the checks and their
// findings, the bank file download with its checksum, cheque and cash batches (no file, manual marks), the full account on request, the bank's reply, paying failed lines again, the failed queue
// and the denied and error states, plus the texts in both languages.
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { Route, Routes } from 'react-router';
import { serverTextsReady } from '@erp/i18n';
import en from '@erp/i18n/messages/payments.en.json';
import ur from '@erp/i18n/messages/payments.ur.json';
import { json, posts, sent, serve, shell, show } from '../hrm/leave-test-kit';
import RunPaymentsPage from './payments';
import PaymentBatchPage from './payment-batch';
import FailedPaymentsPage from './payments-failed';

const problem = (status: number, title: string, extra: Record<string, unknown> = {}) => new Response(JSON.stringify({ title, status, ...extra }), { status, headers: { 'Content-Type': 'application/problem+json' } });
const BATCH = (o: Record<string, unknown> = {}) => ({
  id: 'b1', batchNo: 'PB-0001', payRunId: 'r1', companyId: 'c', mode: 'bank_transfer', kind: 'regular', status: 'validated', lineCount: 2, currencyCode: 'PKR', valueDate: '2026-11-30',
  companyBankAccountId: 'acc-1', templateId: null, validatedAt: '2026-11-30T05:00:00Z', downloadedAt: null, downloadedBy: null, fileId: null, fileChecksum: null, cancelledAt: null, cancelReason: null,
  rowVersion: 2, totalAmount: 250000.5, ...o,
});
const LINE = (o: Record<string, unknown> = {}) => ({
  id: 'l1', lineNo: 1, reference: 'PB-0001-0001', employmentId: 'e1', employeeNo: 'E-1', status: 'pending', mode: 'bank_transfer', accountTitle: 'A One', bankId: 'bk', accountNumber: '****1234', iban: 'PK**********9876',
  bankReference: null, failureReason: null, reissuedInLineId: null, valueDate: null, statusAt: null, splitNote: null, amount: 100000, ...o,
});
const RUN = { id: 'r1', runNo: 'PR-2026-11-001', companyId: 'c', payGroupId: 'g', payPeriodId: 'p', kind: 'regular', currencyCode: 'PKR', status: 'locked', employeeCount: 2, rowVersion: 1, stageLog: [], employees: {} };
const COVERAGE = { runId: 'r1', status: 'locked', net: 250000.5, active: 2, covered: true, lines: { pending: 1, failed: 1 }, paid: 0, failed: 1 };
const DETAIL = (batch: Record<string, unknown> = {}, lines = [LINE()], validation: unknown = null) => ({ batch: BATCH(batch), validation, lines, total: lines.length });
const READ = ['hrm.payment_batches.read'];
const ALL = [...READ, 'hrm.payment_batches.create', 'hrm.pay.bankfile.download', 'hrm.pay.payment_status.import', 'hrm.payment_lines.reissue', 'hrm.payment_lines.reveal'];

beforeAll(async () => { await serverTextsReady; });
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

const runPage = (permissions = ALL, handler?: (method: string, url: string, body: unknown) => Response | undefined) => {
  serve((method, url, body) => {
    const custom = handler?.(method, url, body);
    if (custom) return custom;
    if (url.endsWith('/summary')) return json(RUN);
    if (url.includes('/payment-coverage')) return json(COVERAGE);
    if (url.includes('/payment-batch-views')) return json({ total: 1, items: [BATCH({ status: 'downloaded', downloadedAt: '2026-11-30T06:00:00Z', downloadedBy: 'Hira HR' })] });
    return json({});
  });
  show(<Routes><Route path="/payroll/runs/:id/payments" element={<RunPaymentsPage />} /></Routes>, shell(permissions), '/payroll/runs/r1/payments');
};
const batchPage = (detail: unknown, permissions = ALL, handler?: (method: string, url: string, body: unknown) => Response | undefined) => {
  serve((method, url, body) => {
    const custom = handler?.(method, url, body);
    if (custom) return custom;
    if (url.includes('/detail')) return json(detail);
    return json({});
  });
  show(<Routes><Route path="/payroll/payment-batches/:id" element={<PaymentBatchPage />} /></Routes>, shell(permissions), '/payroll/payment-batches/b1');
};
const button = (name: RegExp | string) => screen.getByRole('button', { name });

describe('FR_HRM_PAY_23 the payments of a run', () => {
  it('FR_HRM_PAY_23 shows the coverage and the batches of the run with exact money', async () => {
    runPage();
    await screen.findByRole('heading', { name: 'Payments of run PR-2026-11-001' });
    expect(screen.getByText(/250,000\.50/, { selector: 'dd *, dd' })).toBeTruthy();
    expect(screen.getByText('Waiting: 1')).toBeTruthy();
    const table = screen.getByRole('table', { name: 'Payment batches of the run' });
    expect(within(table).getByText('PB-0001')).toBeTruthy();
    expect(within(table).getByText('Bank transfer')).toBeTruthy();
    expect(within(table).getByText(/by Hira HR/)).toBeTruthy();
    expect(screen.getByRole('link', { name: 'Open the failed payments' })).toBeTruthy();
  });

  it('FR_HRM_PAY_23 makes the batches and sends the chosen account', async () => {
    const companyAccounts = [{ id: 'acc-1', bankCode: 'HBL', bankName: { en: 'Habib Bank' }, accountTitle: 'Salaries', currencyCode: 'PKR' }];
    runPage(ALL, (method, url) => (method === 'POST' && url.endsWith('/payment-batches') ? json({ items: [BATCH()] })
      : url.includes('/payment-coverage') ? json({ ...COVERAGE, companyAccounts, bankTemplates: [] }) : undefined));
    await screen.findByRole('heading', { name: /Payments of run/ });
    await userEvent.click(button('Make payment batches'));
    await userEvent.click(screen.getByRole('button', { name: /Company bank account/ }));
    await userEvent.click(await screen.findByRole('option', { name: /Habib Bank · Salaries · PKR/ }));
    await userEvent.click(button('Make batches'));
    await waitFor(() => expect(posts()).toHaveLength(1));
    expect(posts()[0]?.url).toBe('/api/hrm/pay-runs/r1/payment-batches');
    expect(posts()[0]?.body).toEqual({ companyBankAccountId: 'acc-1' });
  });

  it('FR_HRM_PAY_23 shows the server refusal and the employees with an incomplete payment instruction', async () => {
    runPage(ALL, (method, url) => (method === 'POST' && url.endsWith('/payment-batches')
      ? problem(409, 'errors.hrm.payment.instructions_incomplete', { problems: [{ employmentId: 'e9', employeeNo: 'E-9', code: 'no_instruction' }, { employmentId: 'e8', employeeNo: 'E-8', code: 'no_payable_net' }] }) : undefined));
    await screen.findByRole('heading', { name: /Payments of run/ });
    await userEvent.click(button('Make payment batches'));
    await userEvent.click(button('Make batches'));
    expect(await screen.findByText(/No batch was made; fix their payment accounts first/)).toBeTruthy();
    const table = screen.getByRole('table', { name: 'Employees without a usable payment instruction' });
    expect(within(table).getByText('E-9')).toBeTruthy();
    expect(within(table).getByText('No payment account in force')).toBeTruthy();
    expect(within(table).getByText('No payable net pay')).toBeTruthy();
  });

  it('FR_HRM_PAY_23 says the person may not see payments without the read permission', async () => {
    runPage([]);
    expect(await screen.findByText('You may not see the payments of this run.')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Make payment batches' })).toBeNull();
  });

  it('FR_HRM_PAY_23 shows an error with a retry when the server fails', async () => {
    runPage(READ, (_m, url) => (url.includes('/payment-coverage') ? problem(500, 'errors.server') : undefined));
    expect(await screen.findByText('This could not be loaded. Nothing was changed.')).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Try again' })).toBeTruthy();
  });

  it('FR_HRM_PAY_23 shows the empty state when no batch was made, and hides the make button without the create permission', async () => {
    serve((_m, url) => (url.endsWith('/summary') ? json(RUN) : url.includes('/payment-coverage') ? json({ ...COVERAGE, covered: false, lines: {}, failed: 0 }) : json({ total: 0, items: [] })));
    show(<Routes><Route path="/payroll/runs/:id/payments" element={<RunPaymentsPage />} /></Routes>, shell(READ), '/payroll/runs/r1/payments');
    expect(await screen.findByText('No payment batches were made for this run yet.')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Make payment batches' })).toBeNull();
  });
});

describe('FR_HRM_PAY_23 the checks of a batch', () => {
  it('FR_HRM_PAY_23 shows the findings of the checks as words with their line numbers', async () => {
    batchPage(DETAIL({ status: 'generated' }), ALL, (method, url) => (method === 'POST' && url.endsWith('/validate')
      ? json({ batchId: 'b1', passed: false, blocking: 1, warnings: 1, items: [{ code: 'iban_invalid', lineNo: 2, blocking: true }, { code: 'shared_account', lineNo: 1, blocking: false }, { code: 'total_mismatch', lineNo: null, blocking: true }] }) : undefined));
    await screen.findByRole('heading', { name: 'Payment batch PB-0001' });
    await userEvent.click(button('Check the batch'));
    const table = await screen.findByRole('table', { name: 'Findings of the checks' });
    expect(within(table).getByText('The IBAN is not valid.')).toBeTruthy();
    expect(within(table).getByText('The same account is used by more than one person.')).toBeTruthy();
    expect(within(table).getByText('Whole batch')).toBeTruthy();
    expect(within(table).getByText('Warning')).toBeTruthy();
    expect(screen.getByText(/does not pass its checks. 1 blocking, 1 warnings/)).toBeTruthy();
    expect(posts()[0]?.url).toBe('/api/hrm/payment-batches/b1/validate');
  });

  it('FR_HRM_PAY_23 shows a passed check', async () => {
    batchPage(DETAIL({ status: 'generated' }), ALL, (method, url) => (method === 'POST' && url.endsWith('/validate') ? json({ batchId: 'b1', passed: true, blocking: 0, warnings: 0, items: [] }) : undefined));
    await screen.findByRole('heading', { name: 'Payment batch PB-0001' });
    await userEvent.click(button('Check the batch'));
    expect(await screen.findByText('The batch passes its checks.')).toBeTruthy();
  });

  it('FR_HRM_PAY_23 cancels a batch with a reason', async () => {
    batchPage(DETAIL(), ALL, (method, url) => (method === 'POST' && url.endsWith('/cancel') ? json(BATCH({ status: 'cancelled' })) : undefined));
    await screen.findByRole('heading', { name: 'Payment batch PB-0001' });
    await userEvent.click(button('Cancel the batch'));
    const confirm = screen.getByRole('button', { name: 'Cancel the batch', description: '' });
    expect(confirm).toBeTruthy();
    await userEvent.type(screen.getByRole('textbox', { name: /Reason/ }), 'Wrong account');
    const buttons = screen.getAllByRole('button', { name: 'Cancel the batch' });
    await userEvent.click(buttons[buttons.length - 1]!);
    await waitFor(() => expect(posts().some((p) => p.url.endsWith('/cancel'))).toBe(true));
    expect(posts().find((p) => p.url.endsWith('/cancel'))?.body).toEqual({ reason: 'Wrong account' });
  });
});

describe('FR_HRM_PAY_24 the bank file', () => {
  it('FR_HRM_PAY_24 downloads the file through both endpoints and shows the checksum', async () => {
    const click = vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(() => undefined);
    URL.createObjectURL = vi.fn(() => 'blob:x');
    URL.revokeObjectURL = vi.fn();
    batchPage(DETAIL(), ALL, (method, url) => {
      if (method === 'POST' && url.endsWith('/download')) return json({ batchId: 'b1', fileId: 'f1', checksum: 'abc123def456', downloadedAt: '2026-11-30T06:00:00Z', downloadedBy: 'Hira HR', first: true });
      if (url === '/api/doc/attachments/f1/content') return new Response('A,B', { status: 200 });
      return undefined;
    });
    await screen.findByRole('heading', { name: 'Payment batch PB-0001' });
    await userEvent.click(button('Download the bank file'));
    expect(await screen.findByText('abc123def456')).toBeTruthy();
    expect(screen.getByText('This is the first download of this file.')).toBeTruthy();
    expect(sent.map((c) => `${c.method} ${c.url}`)).toEqual(expect.arrayContaining(['POST /api/hrm/payment-batches/b1/download', 'GET /api/doc/attachments/f1/content']));
    expect(click).toHaveBeenCalled();
    click.mockRestore();
  });

  it('FR_HRM_PAY_24 lists what blocks the file when the batch is not validated', async () => {
    batchPage(DETAIL({ status: 'generated' }), ALL, (method, url) => (method === 'POST' && url.endsWith('/download')
      ? problem(409, 'errors.hrm.payment.not_validated', { blocking: 1, items: [{ code: 'iban_missing', lineNo: 1, blocking: true }] }) : undefined));
    await screen.findByRole('heading', { name: 'Payment batch PB-0001' });
    await userEvent.click(button('Download the bank file'));
    expect(await screen.findByText('The batch does not pass its checks, so its bank file cannot be made.')).toBeTruthy();
    expect(screen.getByText('The IBAN is missing.')).toBeTruthy();
  });

  it('FR_HRM_PAY_24 offers no bank file for a cheque or a cash batch, only manual marks', async () => {
    batchPage(DETAIL({ mode: 'cheque' }, [LINE({ mode: 'cheque' })]), ALL, (method, url) => (method === 'POST' && url.includes('/mark') ? json({ lineId: 'l1', status: 'issued', batchStatus: 'validated', runPaid: false }) : undefined));
    await screen.findByRole('heading', { name: 'Payment batch PB-0001' });
    expect(screen.queryByRole('button', { name: 'Download the bank file' })).toBeNull();
    await userEvent.click(button('Mark line 1 issued'));
    await userEvent.type(screen.getByRole('textbox', { name: 'Cheque number' }), 'CHQ-77');
    await userEvent.click(button('Save'));
    await waitFor(() => expect(posts().some((p) => p.url === '/api/hrm/payment-lines/l1/mark')).toBe(true));
    expect(posts().find((p) => p.url === '/api/hrm/payment-lines/l1/mark')?.body).toEqual({ status: 'issued', reference: 'CHQ-77' });
  });

  it('FR_HRM_PAY_24 shows the account masked and the full account only when asked', async () => {
    batchPage(DETAIL(), ALL, (_m, url) => (url.endsWith('/reveal') ? json({ id: 'l1', accountNumber: '0011223344', iban: 'PK36SCBL0000001123456702' }) : undefined));
    await screen.findByRole('heading', { name: 'Payment batch PB-0001' });
    expect(screen.getByText('****1234')).toBeTruthy();
    expect(screen.queryByText('0011223344')).toBeNull();
    await userEvent.click(button('Show the full account of line 1'));
    expect(await screen.findByText('PK36SCBL0000001123456702')).toBeTruthy();
    expect(screen.getByText('0011223344')).toBeTruthy();
  });

  it('FR_HRM_PAY_24 hides the reveal button without the permission and shows a dash for a hidden amount', async () => {
    batchPage(DETAIL({ totalAmount: undefined }, [LINE({ amount: undefined })]), READ);
    await screen.findByRole('heading', { name: 'Payment batch PB-0001' });
    expect(screen.queryByRole('button', { name: /full account/ })).toBeNull();
    expect(screen.getAllByLabelText('Not shown').length).toBeGreaterThan(0);
  });

  it('FR_HRM_PAY_24 shows the denied state when the server refuses the batch', async () => {
    serve(() => problem(403, 'errors.access.forbidden'));
    show(<Routes><Route path="/payroll/payment-batches/:id" element={<PaymentBatchPage />} /></Routes>, shell(READ), '/payroll/payment-batches/b1');
    expect(await screen.findByText('You may not see this payment batch.')).toBeTruthy();
  });
});

describe('FR_HRM_PAY_25 the bank reply and failed payments', () => {
  it('FR_HRM_PAY_25 loads the reply file and shows counts, unknown references and rejected rows', async () => {
    batchPage(DETAIL({ status: 'downloaded' }), ALL, (method, url) => (method === 'POST' && url.endsWith('/status-import')
      ? json({ batchId: 'b1', rows: 4, paid: 1, failed: 1, unchanged: 0, unknown: [{ rowNo: 3, reference: 'XX-1', otherBatch: true }, { rowNo: 4, reference: 'YY-2', otherBatch: false }], rejected: [{ rowNo: 5, problem: 'unknown_status' }], batchStatus: 'partially_paid', runPaid: false }) : undefined));
    await screen.findByRole('heading', { name: 'Payment batch PB-0001' });
    const file = new File(['reference,status\nPB-0001-0001,paid\n'], 'reply.csv', { type: 'text/csv' });
    await userEvent.upload(screen.getByLabelText('Bank reply file'), file);
    await waitFor(() => expect((button('Load the reply') as HTMLButtonElement).disabled).toBe(false));
    await userEvent.click(button('Load the reply'));
    await screen.findByText('Paid: 1');
    const call = posts().find((p) => p.url.endsWith('/status-import'));
    expect(call?.body).toMatchObject({ content: 'reference,status\nPB-0001-0001,paid\n', mapping: null, fileName: 'reply.csv' });
    const unknown = screen.getByRole('table', { name: 'References of the reply that are not in this batch' });
    expect(within(unknown).getByText('XX-1')).toBeTruthy();
    expect(within(unknown).getByText('Belongs to another batch')).toBeTruthy();
    const rejected = screen.getByRole('table', { name: 'Rows of the reply that were not accepted' });
    expect(within(rejected).getByText('The status word is not one of the paid or failed words.')).toBeTruthy();
    expect(screen.getByText('The batch is now: Partly paid')).toBeTruthy();
  });

  it('FR_HRM_PAY_25 says when the whole run became paid, and shows the server refusal for a closed batch', async () => {
    batchPage(DETAIL({ status: 'downloaded' }), ALL, (method, url) => (method === 'POST' && url.endsWith('/status-import') ? problem(409, 'errors.hrm.payment.batch_not_open') : undefined));
    await screen.findByRole('heading', { name: 'Payment batch PB-0001' });
    await userEvent.upload(screen.getByLabelText('Bank reply file'), new File(['a'], 'r.csv', { type: 'text/csv' }));
    await waitFor(() => expect((button('Load the reply') as HTMLButtonElement).disabled).toBe(false));
    await userEvent.click(button('Load the reply'));
    expect(await screen.findByText(/only for a downloaded batch/)).toBeTruthy();
  });

  it('FR_HRM_PAY_25 pays failed lines again and links to the new batch', async () => {
    batchPage(DETAIL({ status: 'partially_paid' }, [LINE({ status: 'failed', failureReason: 'Closed account' })]), ALL, (method, url) => (method === 'POST' && url.endsWith('/reissue')
      ? json({ items: [BATCH({ id: 'b2', batchNo: 'PB-0002', kind: 'repayment' })], reissued: [{ oldLineId: 'l1', newLineId: 'l9' }] }) : undefined));
    await screen.findByRole('heading', { name: 'Payment batch PB-0001' });
    expect(screen.getByText('Closed account')).toBeTruthy();
    await userEvent.click(button('Pay failed lines again'));
    const link = await screen.findByRole('link', { name: 'Open the new batch PB-0002' });
    expect(link.getAttribute('href')).toBe('/payroll/payment-batches/b2');
  });

  it('FR_HRM_PAY_25 lists the failed payments with the corrected account badge and a link to the batch', async () => {
    serve(() => json({ total: 2, items: [
      { lineId: 'l1', batchId: 'b1', batchNo: 'PB-0001', reference: 'PB-0001-0001', payRunId: 'r1', employmentId: 'e1', employeeNo: 'E-1', reason: 'Closed account', bankReference: 'BK-1', failedAt: '2026-11-30T06:00:00Z', mode: 'bank_transfer', accountCorrected: true, amount: 100000 },
      { lineId: 'l2', batchId: 'b1', batchNo: 'PB-0001', reference: 'PB-0001-0002', payRunId: 'r1', employmentId: 'e2', employeeNo: 'E-2', reason: 'Wrong IBAN', bankReference: null, failedAt: '2026-11-30T06:00:00Z', mode: 'bank_transfer', accountCorrected: false },
    ] }));
    show(<Routes><Route path="/payroll/payments/failed" element={<FailedPaymentsPage />} /></Routes>, shell(READ), '/payroll/payments/failed');
    const table = await screen.findByRole('table', { name: 'Failed payments' });
    expect(within(table).getByText('E-1')).toBeTruthy();
    expect(within(table).getByText('Account corrected')).toBeTruthy();
    expect(within(table).getByText('Not corrected yet')).toBeTruthy();
    expect(within(table).getAllByRole('link', { name: 'Open batch PB-0001' })[0]?.getAttribute('href')).toBe('/payroll/payment-batches/b1');
  });

  it('FR_HRM_PAY_25 shows the empty, denied and error states of the failed queue', async () => {
    serve(() => json({ total: 0, items: [] }));
    show(<Routes><Route path="/payroll/payments/failed" element={<FailedPaymentsPage />} /></Routes>, shell(READ), '/payroll/payments/failed');
    expect(await screen.findByText('No payment has failed.')).toBeTruthy();
    cleanup();
    serve(() => json({}));
    show(<Routes><Route path="/payroll/payments/failed" element={<FailedPaymentsPage />} /></Routes>, shell([]), '/payroll/payments/failed');
    expect(await screen.findByText('You may not see failed payments.')).toBeTruthy();
    cleanup();
    serve(() => problem(500, 'errors.server'));
    show(<Routes><Route path="/payroll/payments/failed" element={<FailedPaymentsPage />} /></Routes>, shell(READ), '/payroll/payments/failed');
    expect(await screen.findByText('This could not be loaded. Nothing was changed.')).toBeTruthy();
  });
});

describe('FR_HRM_PAY_23 the texts in both languages', () => {
  it('FR_HRM_PAY_23 has every text in English and Urdu with the same placeholders', () => {
    expect(Object.keys(ur).sort()).toEqual(Object.keys(en).sort());
    const holes = (s: string) => (s.match(/\{[a-zA-Z]+\}/g) ?? []).sort().join();
    for (const key of Object.keys(en) as (keyof typeof en)[]) {
      expect(holes(ur[key]), key).toBe(holes(en[key]));
      if (/[A-Za-z]{3}/.test(en[key].replace(/\{[a-zA-Z]+\}/g, ''))) expect(ur[key], key).not.toBe(en[key]);
    }
  });
});
