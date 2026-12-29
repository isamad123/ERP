// Loan changes and the compliance risk dashboard (slice S1.75c; FR-HRM-LON-04, FR-HRM-CPL-03, FR-XM-32): the borrower's request with the kind's own field, HR's hold, release and move with a
// reason, replaced installments left out of the schedule, the risk categories with "not available" never shown as zero, and both languages.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import loansEn from '@erp/i18n/messages/loans.en.json';
import loansUr from '@erp/i18n/messages/loans.ur.json';
import cplEn from '@erp/i18n/messages/compliance.en.json';
import cplUr from '@erp/i18n/messages/compliance.ur.json';
import { json, problem, sent, serve, shell, show } from '../hrm/leave-test-kit';
import { companyName } from '../../shell/context';
import LoansScreen from './loans';
import ComplianceScreen from './compliance';

const DETAIL = {
  id: 'l1', loanNo: 'LN-2026-00001', status: 'active', employmentId: 'e1', employeeNo: 'E-1', loanType: { id: 't1', code: 'ADV', kind: 'advance', nameI18n: { en: 'Salary advance' } },
  currencyCode: 'PKR', interestMethod: 'none', interestRate: 0, installments: 3, startPeriodId: 'p1', guarantorEmploymentId: null, disbursedOn: '2026-11-20', workflowInstanceId: 'w1', reason: null, rowVersion: 4,
  principal: 12000, balance: 8000, pendingReceipts: 0,
  schedule: [
    { id: 'i0', seq: 1, payPeriodId: 'p0', periodStart: '2026-10-01', periodEnd: '2026-10-31', status: 'superseded', recovered: false, principalAmount: 4000, interestAmount: 0 },
    { id: 'i1', seq: 2, payPeriodId: 'p1', periodStart: '2026-12-01', periodEnd: '2026-12-31', status: 'scheduled', recovered: false, principalAmount: 4000, interestAmount: 0 },
    { id: 'i2', seq: 3, payPeriodId: 'p2', periodStart: '2027-01-01', periodEnd: '2027-01-31', status: 'held', recovered: false, principalAmount: 4000, interestAmount: 0 },
  ],
  ledger: [],
};
const CALENDAR = { items: [
  { id: 'p1', companyId: 'c', payGroupId: 'g1', payGroupCode: 'G1', periodNo: 12, taxYear: 2026, startDate: '2026-12-01', endDate: '2026-12-31', cutOffDate: '2026-12-25', paymentDate: '2026-12-28', status: 'open', daysToCutOff: 3, daysToPayment: 6, rowVersion: 1 },
  { id: 'p9', companyId: 'c', payGroupId: 'g1', payGroupCode: 'G1', periodNo: 1, taxYear: 2027, startDate: '2027-02-01', endDate: '2027-02-28', cutOffDate: '2027-02-25', paymentDate: '2027-02-28', status: 'future', daysToCutOff: 60, daysToPayment: 66, rowVersion: 1 },
  { id: 'px', companyId: 'c', payGroupId: 'g2', payGroupCode: 'G2', periodNo: 2, taxYear: 2027, startDate: '2027-03-01', endDate: '2027-03-31', cutOffDate: '2027-03-25', paymentDate: '2027-03-28', status: 'future', daysToCutOff: 90, daysToPayment: 96, rowVersion: 1 },
], more: false };

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

const loanPage = (permissions: string[], extra?: (method: string, url: string) => Response | null) => {
  serve((method, url) => {
    const own = extra?.(method, url);
    if (own) return own;
    if (url.endsWith('/api/hrm/loans/l1/detail')) return json(DETAIL);
    if (url.includes('/api/hrm/pay-calendar')) return json(CALENDAR);
    return json({});
  });
  show(<LoansScreen />, shell(['hrm.loans.read', ...permissions]), '/l1');
};

describe('FR-HRM-LON-04 the borrower asks for a change', () => {
  it('sends the kind with its own number and the reason, and says it went for approval', async () => {
    loanPage(['hrm.loan_change_requests.create'], (m, u) => (m === 'POST' && u.endsWith('/api/hrm/loan-change-requests') ? json({ id: 'r1', loanId: 'l1', kind: 'skip', status: 'requested', instanceId: 'w' }, 202) : null));
    await userEvent.click(await screen.findByRole('button', { name: 'Ask for a change' }));
    const dialog = await screen.findByRole('dialog');
    const send = within(dialog).getByRole('button', { name: 'Send request' });
    expect((send as HTMLButtonElement).disabled).toBe(true);
    await userEvent.click(within(dialog).getByRole('button', { name: /What would you like/ }));
    await userEvent.click(await screen.findByRole('option', { name: 'Skip the next installments' }));
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Why do you ask/ }), 'Medical bills');
    await userEvent.click(send);
    await vi.waitFor(() => expect(sent.some((c) => c.url.endsWith('/api/hrm/loan-change-requests'))).toBe(true));
    expect(sent.find((c) => c.url.endsWith('/api/hrm/loan-change-requests'))!.body).toMatchObject({ loanId: 'l1', kind: 'skip', skipCount: 1, reason: 'Medical bills' });
  });

  it("shows the server's words when the loan policy does not offer the change, and offers no button without the permission", async () => {
    loanPage(['hrm.loan_change_requests.create'], (m, u) => (m === 'POST' && u.endsWith('/loan-change-requests') ? problem('errors.hrm.loan.change.not_offered', 409) : null));
    await userEvent.click(await screen.findByRole('button', { name: 'Ask for a change' }));
    const dialog = await screen.findByRole('dialog');
    await userEvent.click(within(dialog).getByRole('button', { name: /What would you like/ }));
    await userEvent.click(await screen.findByRole('option', { name: 'Settle the rest through payroll' }));
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Why do you ask/ }), 'Bonus received');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Send request' }));
    expect(await within(dialog).findByRole('alert')).toBeTruthy();
    cleanup();
    loanPage([]);
    await screen.findByRole('heading', { name: /LN-2026-00001/ });
    expect(screen.queryByRole('button', { name: 'Ask for a change' })).toBeNull();
  });
});

describe('FR-HRM-LON-04 HR holds, releases and moves an installment', () => {
  it('leaves replaced installments out and says how many, and offers each installment only what fits its state', async () => {
    loanPage(['hrm.loans.installments_adjust']);
    const schedule = await screen.findByRole('region', { name: 'Installments' });
    expect(within(schedule).getAllByRole('row')).toHaveLength(3); // the head and the two current installments
    expect(screen.getByText('1 earlier installments were replaced by a change and are not shown.')).toBeTruthy();
    const rows = within(schedule).getAllByRole('row');
    expect(within(rows[1]!).getByRole('button', { name: 'Hold' })).toBeTruthy();
    expect(within(rows[1]!).queryByRole('button', { name: 'Release' })).toBeNull();
    expect(within(rows[2]!).getByRole('button', { name: 'Release' })).toBeTruthy();
  });

  it('holds with a reason, and moves only to another open period of the same pay group', async () => {
    loanPage(['hrm.loans.installments_adjust'], (m, u) => (m === 'POST' && u.includes('/installments/') ? json({ loanId: 'l1', installmentId: 'i1', status: 'held', payPeriodId: 'p1', action: 'hold' }) : null));
    const rows = within(await screen.findByRole('region', { name: 'Installments' })).getAllByRole('row');
    await userEvent.click(within(rows[1]!).getByRole('button', { name: 'Hold' }));
    const hold = await screen.findByRole('dialog');
    const confirm = within(hold).getByRole('button', { name: 'Hold installment' });
    expect((confirm as HTMLButtonElement).disabled).toBe(true); // a reason is needed
    await userEvent.type(within(hold).getByRole('textbox', { name: /Reason/ }), 'Pay dispute');
    await userEvent.click(confirm);
    await vi.waitFor(() => expect(sent.some((c) => c.url.endsWith('/loans/l1/installments/i1/adjust'))).toBe(true));
    expect(sent.find((c) => c.url.endsWith('/adjust'))!.body).toMatchObject({ action: 'hold', reason: 'Pay dispute' });
    cleanup();

    loanPage(['hrm.loans.installments_adjust']);
    const again = within(await screen.findByRole('region', { name: 'Installments' })).getAllByRole('row');
    await userEvent.click(within(again[1]!).getByRole('button', { name: 'Move' }));
    const move = await screen.findByRole('dialog');
    await userEvent.click(await within(move).findByRole('button', { name: /New period/ }));
    const options = await screen.findAllByRole('option');
    expect(options).toHaveLength(1); // the other open period of group G1, not group G2's, not the installment's own
  });
});

describe('FR-HRM-LON-04 R-3169 R-2810 an answer to a hold that never came', () => {
  const lost = (): Response => { throw new TypeError('connection lost'); };
  const withStatus = (status: string) => ({ ...DETAIL, schedule: DETAIL.schedule.map((s) => (s.id === 'i1' ? { ...s, status } : s)) });
  let state: string;
  let readable: boolean;
  let answer: () => Response;
  let records: Record<string, unknown>[] = [];
  let before: Record<string, unknown>[] = [];
  let listed = true;
  let mayRead = true;
  const record = (createdBy: string, reason: string | undefined) => ({ id: `a${records.length}`, installmentId: 'i1', action: 'hold', reason, createdBy, createdAt: `2026-12-02T10:0${records.length}:00Z` });
  const byMe = () => { state = 'held'; records = [...records, record(shell([]).me.userId, 'Pay dispute')]; };
  const open = async () => {
    readable = true;
    records = before;
    loanPage(['hrm.loans.installments_adjust'], (m, u) => {
      if (m === 'POST' && u.includes('/installments/')) return answer();
      if (u.endsWith('/loans/l1/detail')) return readable ? json({ ...withStatus(state), ...(mayRead ? { adjustmentNames: { people: [{ userId: 'u-other', employeeNo: 'E-7' }], periods: [] } } : {}) }) : lost();
      if (u.includes('/loan-adjustments')) return listed ? json({ items: records, next: null }) : lost();
      return null;
    });
    const rows = within(await screen.findByRole('region', { name: 'Installments' })).getAllByRole('row');
    await userEvent.click(within(rows[1]!).getByRole('button', { name: 'Hold' }));
    const dialog = await screen.findByRole('dialog');
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Reason/ }), 'Pay dispute');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Hold installment' }));
    return dialog;
  };
  const posts = () => sent.filter((c) => c.method === 'POST').length;

  it('was done: it counts as done, the page shows it and nothing is sent twice', async () => {
    state = 'scheduled';
    answer = () => { byMe(); return lost(); };
    await open();
    await vi.waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    const rows = within(screen.getByRole('region', { name: 'Installments' })).getAllByRole('row');
    expect(within(rows[1]!).getByRole('button', { name: 'Release' })).toBeTruthy();
    expect(posts()).toBe(1);
  });

  it('cannot be read: it is "not known", the next press only reads, and the page behind stays', async () => {
    state = 'scheduled';
    answer = () => { readable = false; return lost(); };
    const dialog = await open();
    expect(await within(dialog).findByText(/it is not known whether this was done/)).toBeTruthy();
    readable = true;
    await userEvent.click(within(dialog).getByRole('button', { name: 'Read the loan again' }));
    expect(await within(dialog).findByText(/The change does not stand/)).toBeTruthy();
    expect(posts()).toBe(1);
    expect((within(dialog).getByRole('textbox', { name: /Reason/ }) as HTMLTextAreaElement).value).toBe('Pay dispute');
    answer = () => { state = 'held'; return json({ status: 'held' }); };
    await userEvent.click(within(dialog).getByRole('button', { name: 'Hold installment' }));
    await vi.waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect(posts()).toBe(2);
  });

  const SAME = /it is not known that the last change on record is yours/;
  const reasonOf = (dialog: HTMLElement) => (within(dialog).getByRole('textbox', { name: /Reason/ }) as HTMLTextAreaElement).value;

  it('R-3171 a colleague held the same installment meanwhile: it is not told as done, and the list names their reason', async () => {
    state = 'scheduled';
    answer = () => { state = 'held'; records = [record('u-other', 'Long illness')]; return lost(); };
    const dialog = await open();
    expect(await within(dialog).findByText(SAME)).toBeTruthy();
    expect(reasonOf(dialog)).toBe('Pay dispute');
    expect(screen.queryByText('The installment is held.')).toBeNull();
    expect(await screen.findByText('Long illness')).toBeTruthy();
    expect(posts()).toBe(1);
  });

  it('R-3171 who may not read the records is told the same, and records that cannot be read leave it "not known" until they can', async () => {
    state = 'scheduled'; mayRead = false;
    answer = () => { byMe(); return lost(); };
    expect(await within(await open()).findByText(SAME)).toBeTruthy();
    cleanup();
    state = 'scheduled'; mayRead = true; listed = false;
    const dialog = await open();
    expect(await within(dialog).findByText(/it is not known whether this was done/)).toBeTruthy();
    listed = true;
    await userEvent.click(within(dialog).getByRole('button', { name: 'Read the loan again' }));
    await vi.waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect(posts()).toBe(1);
  });

  it('R-3172 a hold that was made and released again meanwhile is not told as never done, and the list names both', async () => {
    state = 'scheduled'; mayRead = true; listed = true; before = [];
    answer = () => { byMe(); state = 'scheduled'; records = [...records, { ...record('u-other', 'Wrong month'), action: 'release' }]; return lost(); };
    const dialog = await open();
    expect(await within(dialog).findByText(SAME)).toBeTruthy();
    expect(within(dialog).queryByText(/does not stand|You can send it again/)).toBeNull();
    expect(reasonOf(dialog)).toBe('Pay dispute');
    expect(await screen.findByText('Wrong month')).toBeTruthy();
    expect(posts()).toBe(1);
  });

  it('R-3172 a hold of one’s own from before, with the same reason, does not count as this one', async () => {
    state = 'scheduled'; mayRead = true; listed = true;
    before = [{ ...record(shell([]).me.userId, 'Pay dispute'), id: 'old1' }, { ...record('u-other', 'Settled'), id: 'old2', action: 'release', createdAt: '2026-12-02T10:01:00Z' }];
    answer = lost;
    const dialog = await open();
    before = [];
    expect(await within(dialog).findByText(/The change does not stand/)).toBeTruthy();
  });

  it('a refusal stays a refusal, also without a text', async () => {
    state = 'scheduled';
    answer = () => problem('errors.hrm.loan.brand_new_rule', 409);
    const dialog = await open();
    expect((await within(dialog).findByRole('alert')).textContent).toBe('The server refused this (errors.hrm.loan.brand_new_rule). Nothing was changed.');
  });
});

describe('FR-HRM-CPL-03 the risk dashboard', () => {
  const risk = {
    categories: [
      { code: 'minimum_wage', available: true, count: 2, items: [{ employmentId: 'e1', employeeNo: 'E-1', payRunId: 'r', flags: ['below_minimum_wage'] }] },
      { code: 'missing_statutory_id', available: false, count: null, items: [] },
      { code: 'missing_registration', available: true, count: 0, items: [] },
      { code: 'expired_contract', available: true, count: 1, items: [{ employmentId: 'e2', employeeNo: 'E-2', endedOn: '2026-12-01' }] },
      { code: 'overdue_filing', available: true, count: 1, items: [{ taskId: 't', obligationId: 'o', period: '2026-11', dueDate: '2026-12-15', daysOverdue: 6 }] },
    ],
  };

  it('G6 says that a check is not set up or not done yet instead of "Nothing found"', async () => {
    const zero = (code: string, more: object) => ({ code, available: true, count: 0, items: [], payGroups: 3, uncheckedPayGroups: 0, reason: null, ...more });
    const answer = { categories: [zero('minimum_wage', { reason: 'not_set_up' }), zero('missing_statutory_id', { reason: 'tax_id_not_set_up' }), zero('missing_registration', { uncheckedPayGroups: 2 }), zero('expired_contract', {})] };
    const open = async (body: unknown) => {
      serve((_m, url) => (url.includes('/api/hrm/compliance/risk') ? json(body) : json({ items: [], total: 0 })));
      show(<ComplianceScreen />, shell(['hrm.compliance_tasks.read', 'hrm.compliance_risk.read']), '/');
      await userEvent.click(await screen.findByRole('tab', { name: 'Risks' }));
    };
    await open(answer);
    const wage = await screen.findByRole('region', { name: 'Pay below the minimum wage' });
    expect(within(wage).getByText(/This check is not set up/)).toBeTruthy();
    expect(within(wage).queryByText('Nothing found.')).toBeNull();
    expect(within(wage).queryByText('0')).toBeNull();
    const numbers = screen.getByRole('region', { name: 'Missing tax or statutory number' });
    expect(within(numbers).getByText(/Tax numbers are not checked/)).toBeTruthy();
    expect(within(numbers).getByText('Nothing found.')).toBeTruthy(); // the statutory numbers were looked at
    expect(within(screen.getByRole('region', { name: 'Missing contribution registration' })).getByText(/Not checked yet for 2 of 3 pay groups/)).toBeTruthy();
    expect(within(screen.getByRole('region', { name: 'Contract ended but the person is still employed' })).getByText('Nothing found.')).toBeTruthy();
    cleanup();
    // R-3498: on in one company, off in another: the count stands, and the company nobody looked at is named beside it.
    const [firm] = shell([]).me.companies;
    await open({ categories: [zero('minimum_wage', { reason: 'not_set_up_somewhere', notSetUpCompanies: [firm!.id] })] });
    const some = await screen.findByRole('region', { name: 'Pay below the minimum wage' });
    expect(within(some).getByText(`Not set up for ${companyName(firm!, 'en')}: nobody there was looked at.`)).toBeTruthy();
    expect(within(some).getByText('Nothing found.')).toBeTruthy();
    cleanup();
    await open({ categories: [zero('missing_registration', { reason: 'not_checked', uncheckedPayGroups: 3 })] });
    const never = await screen.findByRole('region', { name: 'Missing contribution registration' });
    expect(within(never).getByText('Not checked yet: no payroll run was validated.')).toBeTruthy();
    expect(within(never).queryByText('Nothing found.')).toBeNull();
  });

  it('shows each count with its people, "not available" instead of zero, and the denied state', async () => {
    serve((_m, url) => (url.includes('/api/hrm/compliance/risk') ? json(risk) : json({ items: [], total: 0 })));
    show(<ComplianceScreen />, shell(['hrm.compliance_tasks.read', 'hrm.compliance_risk.read']), '/');
    await userEvent.click(await screen.findByRole('tab', { name: 'Risks' }));
    const wage = await screen.findByRole('region', { name: 'Pay below the minimum wage' });
    expect(within(wage).getByText('E-1: below the minimum wage')).toBeTruthy();
    const unavailable = screen.getByRole('region', { name: 'Missing tax or statutory number' });
    expect(within(unavailable).getByText(/Not available to you/)).toBeTruthy();
    expect(within(unavailable).queryByText('0')).toBeNull();
    expect(within(screen.getByRole('region', { name: 'Missing contribution registration' })).getByText('Nothing found.')).toBeTruthy();
    expect(within(screen.getByRole('region', { name: 'Overdue filings' })).getByText(/2026-11: due .*, 6 days late/)).toBeTruthy();
    cleanup();
    serve(() => json({ items: [], total: 0 }));
    show(<ComplianceScreen />, shell(['hrm.compliance_tasks.read']), '/');
    await screen.findByRole('tablist');
    expect(screen.queryByRole('tab', { name: 'Risks' })).toBeNull();
  });
});

describe('both languages', () => {
  it('has an Urdu text for every new English text, in Urdu script', () => {
    for (const [en, ur] of [[loansEn, loansUr], [cplEn, cplUr]] as const) {
      for (const key of Object.keys(en).filter((k) => /^(loan\.(change|adjust|inst\.(held|superseded))|loan\.col\.actions|loan\.schedule\.replaced|cpl\.tab\.risk|cpl\.risk)/.test(k))) {
        const text = (ur as Record<string, string>)[key];
        expect(text, key).toBeTruthy();
        if (!/^[{}A-Za-z0-9:\s,.-]+$/.test(text!)) expect(text, key).toMatch(/[؀-ۿ]/);
      }
    }
  });
});
