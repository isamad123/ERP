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
import REAL_BATCH from '../../../../../../tests/WebAnswers/payment-batch.json';
import REAL_FAILED from '../../../../../../tests/WebAnswers/payment-failed.json';
import REPLY_ALONE from '../../../../../../tests/WebAnswers/payment-batch-reply-alone.json';
import NO_ACCOUNT from '../../../../../../tests/WebAnswers/payment-no-account.json';
import SAME_ACCOUNT from '../../../../../../tests/WebAnswers/payment-same-account.json';

const problem = (status: number, title: string, extra: Record<string, unknown> = {}) => new Response(JSON.stringify({ title, status, ...extra }), { status, headers: { 'Content-Type': 'application/problem+json' } });
const BATCH = (o: Record<string, unknown> = {}) => ({
  id: 'b1', batchNo: 'PB-0001', payRunId: 'r1', companyId: 'c', mode: 'bank_transfer', kind: 'regular', status: 'validated', lineCount: 2, currencyCode: 'PKR', valueDate: '2026-11-30',
  companyBankAccountId: 'acc-1', templateId: null, validatedAt: '2026-11-30T05:00:00Z', downloadedAt: null, downloadedByName: null, fileId: null, fileChecksum: null, cancelledAt: null, cancelReason: null,
  rowVersion: 2, totalAmount: 250000.5, ...o,
});
const LINE = (o: Record<string, unknown> = {}) => ({
  id: 'l1', lineNo: 1, reference: 'PB-0001-0001', employmentId: 'e1', employeeNo: 'E-1', status: 'pending', mode: 'bank_transfer', accountTitle: 'A One', bankId: 'bk', accountNumber: '****1234', iban: 'PK**********9876',
  bankReference: null, failureReason: null, reissuedInReference: null, valueDate: null, statusAt: null, splitNote: null, amount: 100000, ...o,
});
const RUN = { id: 'r1', runNo: 'PR-2026-11-001', companyId: 'c', payGroupId: 'g', payPeriodId: 'p', kind: 'regular', currencyCode: 'PKR', status: 'locked', employeeCount: 2, rowVersion: 1, stageLog: [], employees: {} };
const COVERAGE = { runId: 'r1', status: 'locked', net: 250000.5, active: 2, covered: true, lines: { pending: 1, failed: 1 }, paid: 0, failed: 1 };
const DETAIL = (batch: Record<string, unknown> = {}, lines = [LINE()], validation: unknown = null) => ({
  batch: BATCH(batch), validation, lines, total: lines.length, payAgain: lines.filter((l) => l.status === 'failed').length, confirm: null as unknown, confirmations: [] as unknown[],
});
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
    if (url.includes('/payment-batch-views')) return json({ total: 1, items: [BATCH({ status: 'downloaded', downloadedAt: '2026-11-30T06:00:00Z', downloadedByName: 'Hira HR' })] });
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
      if (method === 'POST' && url.endsWith('/download')) return json({ batchId: 'b1', fileId: 'f1', checksum: 'abc123def456', downloadedAt: '2026-11-30T06:00:00Z', downloadedByName: 'Hira HR', first: true });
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

  it('G23_B93 says of each failed payment whether the account is another one now, from a real answer of the server', async () => {
    serve(() => json(REAL_FAILED));
    show(<Routes><Route path="/payroll/payments/failed" element={<FailedPaymentsPage />} /></Routes>, shell(READ), '/payroll/payments/failed');
    const table = await screen.findByRole('table', { name: 'Failed payments' });
    expect(within(table).getByText('EMP-00001')).toBeTruthy();
    expect(within(table).getByText('Corrected')).toBeTruthy();
    expect(within(table).getByText('Still the account the bank refused')).toBeTruthy();
    expect(within(table).getAllByRole('link', { name: 'Open batch PR-202611-01-B1' })[0]?.getAttribute('href')).toBe(`/payroll/payment-batches/${REAL_FAILED.items[0]?.batchId}`);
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

describe('G23 what a batch still needs from a person', () => {
  const failed = (o: Record<string, unknown> = {}) => DETAIL({ status: 'partially_paid', ...o }, [LINE({ status: 'failed', failureReason: 'Closed account' })]);
  const reissues = () => posts().filter((p) => p.url.endsWith('/reissue')).map((p) => p.body);

  it('G23_B93 names who still has the refused account, pays the corrected ones, and the same account only with a reason', async () => {
    let answers = 0;
    batchPage(failed(), ALL, (method, url) => (method === 'POST' && url.endsWith('/reissue')
      ? (answers++ === 0 ? new Response(JSON.stringify(SAME_ACCOUNT), { status: 409, headers: { 'Content-Type': 'application/problem+json' } }) : json({ items: [BATCH({ id: `b${answers}`, batchNo: `PB-000${answers}`, kind: 'repayment' })], reissued: [] })) : undefined));
    await userEvent.click(await screen.findByRole('button', { name: 'Pay failed lines again' }));
    expect(await screen.findByText(/The bank refused this account, and it is still the same one/)).toBeTruthy();
    expect(screen.getByText('Line 2: employee EMP-00002')).toBeTruthy();
    expect((button('Pay again to the same account') as HTMLButtonElement).disabled).toBe(true);
    await userEvent.type(screen.getByRole('textbox', { name: 'Why the account is right after all' }), 'Open again');
    await userEvent.click(button('Pay again to the same account'));
    expect(await screen.findByRole('link', { name: 'Open the new batch PB-0002' })).toBeTruthy();
    expect(reissues()).toEqual([{}, { sameAccountReason: 'Open again' }]);
    cleanup();

    answers = 0;
    batchPage(failed(), ALL, (method, url) => (method === 'POST' && url.endsWith('/reissue')
      ? (answers++ === 0 ? new Response(JSON.stringify(SAME_ACCOUNT), { status: 409, headers: { 'Content-Type': 'application/problem+json' } }) : json({ items: [BATCH({ id: 'b9', batchNo: 'PB-0009' })], reissued: [] })) : undefined));
    await userEvent.click(await screen.findByRole('button', { name: 'Pay failed lines again' }));
    await userEvent.click(await screen.findByRole('button', { name: 'Pay only the corrected ones (1)' }));
    await screen.findByRole('link', { name: 'Open the new batch PB-0009' });
    expect(reissues().at(-1)).toEqual({ onlyCorrected: true });
  });

  it('G23_R_3799 names whoever has no account at all and still offers to pay the corrected ones, from a real answer of the server', async () => {
    let answers = 0;
    batchPage({ ...DETAIL({ status: 'partially_paid' }, [LINE({ status: 'failed' })]), payAgain: 2 }, ALL, (method, url) => (method === 'POST' && url.endsWith('/reissue')
      ? (answers++ === 0 ? new Response(JSON.stringify(NO_ACCOUNT), { status: 409, headers: { 'Content-Type': 'application/problem+json' } }) : json({ items: [BATCH({ id: 'b9', batchNo: 'PB-0009' })], reissued: [] })) : undefined));
    await userEvent.click(await screen.findByRole('button', { name: 'Pay failed lines again' }));
    expect(await screen.findByText(/There is no payment account in force to pay to/)).toBeTruthy();
    expect(screen.getByText('Line 2: employee EMP-00002')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Pay again to the same account' })).toBeNull(); // no reason helps where there is no account
    expect(screen.queryByRole('textbox', { name: 'Why the account is right after all' })).toBeNull();
    await userEvent.click(button('Pay only the corrected ones (1)'));
    await screen.findByRole('link', { name: 'Open the new batch PB-0009' });
    expect(posts().filter((c) => c.url.endsWith('/reissue')).at(-1)?.body).toEqual({ onlyCorrected: true });
  });

  it('G23_R_3796 says who loads the reply, and shows one that was loaded alone, from a real answer of the server', async () => {
    batchPage({ ...DETAIL({ status: 'downloaded' }), confirm: { answer: 'somebody_else', waiting: 1 } });
    expect(await screen.findByText(/Somebody else loads the bank's reply/)).toBeTruthy();
    expect(screen.queryByLabelText('Bank reply file')).toBeNull();
    cleanup();
    batchPage({ ...DETAIL({ status: 'downloaded' }), confirm: { answer: 'alone', waiting: 1 } });
    expect(await screen.findByText(/nobody else may load the bank's reply/)).toBeTruthy();
    expect(screen.getByLabelText('Bank reply file')).toBeTruthy();
    cleanup();
    batchPage(REPLY_ALONE);
    const kept = await screen.findByRole('region', { name: "Bank's reply loaded by the person who made the batch" });
    expect(within(kept).getByText(new RegExp(`${REPLY_ALONE.confirmations[0]!.byName}\\. Payments answered: 2\\.`))).toBeTruthy();
    expect(within(kept).getByText('Done by one person alone.')).toBeTruthy();
    expect(screen.queryByRole('region', { name: 'Paid without a file from the bank' })).toBeNull();
  });

  it('G23_B93 a repayment can be cancelled, and what a cancelled one was to pay is paid again from it', async () => {
    batchPage(DETAIL({ kind: 'repayment' }), ALL, (method, url) => (method === 'POST' && url.endsWith('/cancel') ? json({ cancelled: [] }) : undefined));
    await userEvent.click(await screen.findByRole('button', { name: 'Cancel the batch' }));
    expect(screen.getByText(/can be paid again from here/)).toBeTruthy();
    cleanup();
    batchPage({ ...DETAIL({ kind: 'repayment', status: 'cancelled', cancelReason: 'x' }), payAgain: 1 });
    expect(await screen.findByRole('button', { name: 'Pay failed lines again' })).toBeTruthy();
  });

  it('G23_B94 shows what was confirmed and by whom from a real answer, and confirms the rest with date, reference and reason, once', async () => {
    let release: (r: Response) => void = () => undefined;
    batchPage(REAL_BATCH, ALL, (method, url) => (method === 'POST' && url.endsWith('/confirm') ? (new Promise<Response>((resolve) => { release = resolve; }) as unknown as Response) : undefined));
    const part = await screen.findByRole('region', { name: 'Paid without a file from the bank' });
    const said = REAL_BATCH.confirmations[0]!;
    expect(within(part).getByText(new RegExp(`${said.byName}\\. Payments confirmed: 2\\. Paid on .*, reference Statement 2027/14`))).toBeTruthy();
    expect(within(part).getByText(said.reason)).toBeTruthy();
    expect(within(part).queryByText('Done by one person alone.')).toBeNull();
    await userEvent.click(button('Confirm the payments'));
    const dialog = screen.getByRole('dialog');
    expect(within(dialog).getByText('Payments waiting: 1')).toBeTruthy();
    const send = within(dialog).getByRole('button', { name: 'Confirm as paid' }) as HTMLButtonElement;
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Reference of the bank/ }), 'Statement 15');
    await userEvent.type(within(dialog).getByRole('textbox', { name: /How you know/ }), 'Seen on the statement');
    expect(send.disabled).toBe(true); // the date is missing
    const [month, day, year] = within(dialog).getAllByRole('spinbutton');
    await userEvent.click(month!); await userEvent.keyboard('12');
    await userEvent.click(day!); await userEvent.keyboard('29');
    await userEvent.click(year!); await userEvent.keyboard('2026');
    const except = within(dialog).getByRole('textbox', { name: /Lines the bank did not pay/ });
    await userEvent.type(except, 'x');
    expect(send.disabled).toBe(true);
    await userEvent.clear(except);
    await userEvent.type(except, '3, 17');
    await userEvent.click(send);
    await userEvent.click(send);
    expect(posts().filter((p) => p.url.endsWith('/confirm')).map((p) => p.body)).toEqual([{ valueDate: '2026-12-29', reference: 'Statement 15', reason: 'Seen on the statement', exceptLineNos: [3, 17] }]);
    release(problem(409, 'errors.hrm.payment.confirmed_by_maker'));
    expect(await within(dialog).findByText(/somebody else has to confirm its payments/)).toBeTruthy(); // the refusal in words, what was typed stays
    expect((within(dialog).getByRole('textbox', { name: /How you know/ }) as HTMLTextAreaElement).value).toBe('Seen on the statement');
  });

  it('G23_B94 the maker reads that somebody else has to, a person alone is told it is recorded, and nobody else sees the part', async () => {
    batchPage({ ...REAL_BATCH, confirmations: [], confirm: { answer: 'somebody_else', waiting: 3 } });
    expect(await screen.findByText(/Then somebody else confirms them: you made this batch/)).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Confirm the payments' })).toBeNull();
    cleanup();
    batchPage({ ...REAL_BATCH, confirmations: [{ ...REAL_BATCH.confirmations[0]!, alone: true }], confirm: { answer: 'alone', waiting: 3 } });
    await userEvent.click(await screen.findByRole('button', { name: 'Confirm the payments' }));
    expect(within(screen.getByRole('dialog')).getByText(/recorded as done by one person alone/)).toBeTruthy();
    expect(screen.getByText('Done by one person alone.')).toBeTruthy();
    cleanup();
    batchPage({ ...REAL_BATCH, confirmations: [], confirm: null });
    await screen.findByRole('heading', { name: /Payment batch/ });
    expect(screen.queryByRole('region', { name: 'Paid without a file from the bank' })).toBeNull();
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
