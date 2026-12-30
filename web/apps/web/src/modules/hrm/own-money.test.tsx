// One's own money and what stops a payment (gap part G29; lines A33, B129 to B131, B133 to B135): the pages with the answers the server really gives (R-3441, tests/WebAnswers).
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import axe from 'axe-core';
import CLAIM from '../../../../../../tests/WebAnswers/claim-receipt-reused.json';
import SHARED from '../../../../../../tests/WebAnswers/fund-shared-again.json';
import OWN from '../../../../../../tests/WebAnswers/loan-own.json';
import PEOPLE from '../../../../../../tests/WebAnswers/loan-people.json';
import ASKED from '../../../../../../tests/WebAnswers/loan-to-decide.json';
import ALLOWANCES from '../../../../../../tests/WebAnswers/allowances.json';
import TRIP from '../../../../../../tests/WebAnswers/trip-write-off-waiting.json';
import AllowancesScreen from '../payroll/allowances';
import FundScreen from '../payroll/fund';
import LoanApprovalCard from '../payroll/loan-approval-card';
import LoansScreen from '../payroll/loans';
import ExpenseApprovalCard from './expense-approval-card';
import { COMPANY, json, lost, posts, problem, sent, serve, shell, show } from './expense-test-kit';
import ExpensesScreen from './expenses';
import TripsScreen from './trips';

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });
async function accessible(container: HTMLElement) {
  const found = (await axe.run(container, { rules: { 'color-contrast': { enabled: false }, region: { enabled: false } } })).violations.filter((v) => v.impact === 'serious' || v.impact === 'critical');
  expect(found.map((v) => v.id)).toEqual([]);
}
const card = (documentId: string, documentType: string) => ({ documentId, documentType, companyId: COMPANY, instanceId: 'w1', requesterUserId: 'u2' });

describe('FR-HRM-LON-02 whoever is asked sees what they agree to (B129)', () => {
  it('shows the reason and the installments an approval would build', async () => {
    serve(() => json(ASKED));
    const { container } = show(<LoanApprovalCard {...card(ASKED.id, 'hrm.loan_application')} />, shell([]));
    expect(await screen.findByText('A roof before the rains')).toBeTruthy();
    const plan = screen.getByRole('region', { name: 'Installments' });
    expect(within(plan).getAllByRole('row')).toHaveLength(1 + ASKED.plannedSchedule.length);
    expect(within(plan).getAllByText(/7,500/).length).toBeGreaterThanOrEqual(4);
    expect(screen.getByText('These installments are built when the loan is approved as it stands.')).toBeTruthy();
    await accessible(container);
  });

  it('shows the borrower the same plan on the loan page, and says nothing once it is no longer theirs to see', async () => {
    serve(() => json(OWN));
    show(<LoansScreen />, shell(['hrm.loans.read']), `/${OWN.id}`);
    expect(await screen.findByRole('region', { name: 'Installments' })).toBeTruthy();
    cleanup();
    serve(() => problem('errors.data.not_found', 404));
    show(<LoanApprovalCard {...card(ASKED.id, 'hrm.loan_application')} />, shell([]), '/', 'ur');
    expect(await screen.findByText('قرض کی تفصیل نہیں دکھائی جا سکی۔')).toBeTruthy();
  });
});

describe('FR-HRM-LON-02 FR-HRM-EXP-02 lists say whose each row is (B135)', () => {
  const [a, b] = PEOPLE.items as [typeof PEOPLE.items[number], typeof PEOPLE.items[number]];
  const rows = (extra: object) => ({ items: [a, b].map((x) => ({ id: x.id, employmentId: 'e-' + x.id, companyId: COMPANY, ...extra })), total: 2, next: null });

  it('names the person and the kind of each loan with one question for the page', async () => {
    serve((_m, url) => (url.includes('/people?') ? json(PEOPLE) : json(url.includes('/api/hrm/loans') ? rows({ loanNo: 'LN-1', loanTypeId: 't1', status: 'active' }) : [])));
    show(<LoansScreen />, shell(['hrm.loans.read']));
    expect(await screen.findByText(b.name)).toBeTruthy();
    expect(screen.getByText(a.employeeNo)).toBeTruthy();
    expect(screen.getAllByText('Loan type').length).toBeGreaterThanOrEqual(2);
    const asked = sent.filter((c) => c.url.includes('/people?'));
    expect(asked).toHaveLength(1);
    expect(asked[0]!.url).toBe(`/api/hrm/loans/people?ids=${a.id}&ids=${b.id}`);
  });

  it('leaves the number standing where the name may not be read, and the row where nothing is answered', async () => {
    serve((_m, url) => (url.includes('/people?') ? json({ items: [{ ...a, name: null, loanType: null }] }) : json(url.includes('/api/hrm/expense-claims') ? rows({ claimNo: 'EXP-1', status: 'submitted' }) : [])));
    show(<ExpensesScreen />, shell(['hrm.expense_claims.read']));
    expect(await screen.findByText(a.employeeNo)).toBeTruthy();
    expect(screen.queryByText(a.name)).toBeNull();
    expect(screen.getAllByText('EXP-1')).toHaveLength(2);
  });
});

describe('FR-HRM-EXP-02 one receipt in two claims (B134)', () => {
  it('tells whoever approves which other claim holds the receipt, and blocks nothing', async () => {
    serve(() => json(CLAIM));
    show(<ExpenseApprovalCard {...card(CLAIM.id, 'hrm.expense_claim')} />, shell(['hrm.expense_claims.approve']));
    expect(await screen.findByText('Same receipt in another claim')).toBeTruthy();
    expect(screen.getByText('EXP-2026-00001').closest('li')!.textContent).toBe('The receipt is also in: EXP-2026-00001');
    expect(screen.queryByText(/This category does not allow it/)).toBeNull();
  });
});

describe('FR-HRM-EXP-04 what is left of an advance (B133)', () => {
  const FINANCE = ['hrm.travel_requests.read', 'hrm.travel_requests.settle'];

  it('says that a write-off waits, and offers no second one', async () => {
    serve(() => json(TRIP));
    show(<TripsScreen />, shell(FINANCE), `/${TRIP.id}`);
    expect(await screen.findByText('A write-off of the rest of this advance waits for a second person.')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Write off the rest' })).toBeNull();
  });

  it('asks with a reason, shows how much, and a lost answer is not known and not sent again by itself', async () => {
    let answers = 0;
    serve((method) => (method !== 'POST' ? json({ ...TRIP, writeOffWaiting: false }) : answers++ === 0 ? lost() : json({ requestId: 'r1' }, 202)));
    const { container } = show(<TripsScreen />, shell(FINANCE), `/${TRIP.id}`);
    await userEvent.click(await screen.findByRole('button', { name: 'Write off the rest' }));
    const dialog = screen.getByRole('dialog', { name: 'Write off the rest' });
    expect(dialog.textContent).toMatch(/Open:.*12\.50/);
    const ask = within(dialog).getByRole('button', { name: 'Ask for the write-off' }) as HTMLButtonElement;
    expect(ask.disabled).toBe(true);
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Why it is not coming back/ }), 'Lost in the exchange office');
    await accessible(container);
    await userEvent.click(ask);
    expect(await within(dialog).findByText(/not known/i)).toBeTruthy();
    expect(posts()).toHaveLength(1);
    await waitFor(() => expect(ask.disabled).toBe(false));
    await userEvent.click(ask);
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect(posts()[1]).toMatchObject({ url: `/api/hrm/travel-requests/${TRIP.id}/advance-write-off`, body: { reason: 'Lost in the exchange office' } });
  });

  it('offers it neither to the traveller nor where nothing is open', async () => {
    serve(() => json({ ...TRIP, writeOffWaiting: false, canSettle: false }));
    show(<TripsScreen />, shell(['hrm.travel_requests.read']), `/${TRIP.id}`);
    expect(await screen.findByText('Advance still open')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Write off the rest' })).toBeNull();
    cleanup();
    serve(() => json({ ...TRIP, writeOffWaiting: false, advanceOpen: 0 }));
    show(<TripsScreen />, shell(FINANCE), `/${TRIP.id}`);
    expect(await screen.findByRole('button', { name: 'Close trip' })).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Write off the rest' })).toBeNull();
  });
});

describe('FR-HRM-CMP-04 profit shared for the same day again (B130)', () => {
  it('says when it was shared before and asks for a reason', async () => {
    serve((method, _url, body) => (method === 'POST' ? json(body?.preview ? SHARED : { requestId: 'r1', accounts: 2, total: 157.5 }, body?.preview ? 200 : 202) : json({ accounts: [] })));
    show(<FundScreen />, shell(['hrm.provident_fund_accounts.read', 'hrm.provident_fund_ledger.allocate']));
    await userEvent.click(await screen.findByRole('button', { name: 'Profit allocation' }));
    const dialog = await screen.findByRole('dialog');
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Scheme/ }), 'test_pf');
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Rate/ }), '5');
    for (const [part, digits] of [['month', '11'], ['day', '30'], ['year', '2026']] as const) await userEvent.type(within(dialog).getByRole('spinbutton', { name: new RegExp(part, 'i') }), digits);
    await userEvent.click(within(dialog).getByRole('button', { name: 'Show the shares' }));
    expect(await within(dialog).findByText(/already shared for this day/)).toBeTruthy();
    expect(within(dialog).getByText(/: 5%, 2 accounts$/)).toBeTruthy();
    const send = within(dialog).getByRole('button', { name: 'Send for approval' }) as HTMLButtonElement;
    expect(send.disabled).toBe(true);
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Reason/ }), 'The rest of the year');
    await userEvent.click(send);
    await waitFor(() => expect(posts().at(-1)?.body).toMatchObject({ schemeCode: 'test_pf', reason: 'The rest of the year' }));
  });
});

describe('FR-HRM-CMP-03 the allowance report over the whole salary (B131)', () => {
  it('names the parts nobody has decided on, shows the share of the salary and says what each month works out', async () => {
    serve(() => json(ALLOWANCES));
    const { container } = show(<AllowancesScreen />, shell(['hrm.comp.allowances.read']));
    const table = await screen.findByRole('table', { name: 'Allowances by employee' });
    expect(within(table).getByText(/45,000\.45/)).toBeTruthy();
    expect(within(table).getByText('Worked out each month')).toBeTruthy();
    const said = screen.getByText(/Nobody has said whether these pay parts are allowances/).closest('div')!;
    for (const x of ALLOWANCES.undecided) expect(said.textContent).toContain(x.componentCode);
    await accessible(container);
  });
});
