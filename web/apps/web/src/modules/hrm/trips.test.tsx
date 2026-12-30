// Travel requests and card statements (slice S1.75d; FR-HRM-EXP-04, FR-HRM-EXP-08, FR-XM-32, GHR-06): exact amounts in what is sent, the server's words, hidden amounts, who may do what, Urdu.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import axe from 'axe-core';
import CardStatementsScreen from './card-statements';
import { ClaimReadOnly } from './expense-claim';
import { COMPANY, CONTEXT, claim, json, posts, problem, raw, sent, serve, shell, show } from './expense-test-kit';
import TripApprovalCard from './trip-approval-card';
import TripsScreen from './trips';
import type { CardLine, TripView } from '../../api/travel';
import TO_PAY from '../../../../../../tests/WebAnswers/travel-request-to-pay.json';

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

const TRIP: TripView = {
  id: 't1', requestNo: 'TR-2026-00001', status: 'approved', employmentId: 'e1', employeeNo: 'E-1', purpose: 'Client visit', startDate: '2026-11-20', endDate: '2026-11-22', currencyCode: 'PKR', hasAdvance: true,
  amountsHidden: false, estimatedCost: '2000.0000', advanceRequested: '1500.0000', advanceApproved: '1000.0000', advanceOpen: '300.0000', submittedAt: null, instanceId: 'w1', returned: false, canEdit: false, canDecide: false, canPayOut: true,
  canSettle: false, rowVersion: 4, legsHidden: false, legs: [{ fromPlace: 'Lahore', toPlace: 'Karachi', travelOn: '2026-11-20', mode: 'air', notes: null }],
  entries: [{ kind: 'paid', amount: '1000.0000', entryDate: '2026-11-18', reference: 'BANK-1', claimId: null }, { kind: 'applied', amount: '700.0000', entryDate: '2026-11-25', reference: null, claimId: 'k1' }],
  claims: [{ id: 'k1', claimNo: 'EXP-0001', status: 'reimbursed', approvedTotal: '700.0000', advanceApplied: '700.0000' }],
};
const wire = (v: object) => raw(JSON.stringify(v).replace(/"(amount|estimatedCost|advanceRequested|advanceApproved|advanceOpen|advanceApplied|approvedTotal)":"([-0-9.]+)"/g, '"$1":$2'));
const TRAVEL = ['hrm.travel_requests.read', 'hrm.travel_requests.create', 'hrm.expense_claims.create'];
const describedBy = (e: HTMLElement) => (e.getAttribute('aria-describedby') ?? '').split(' ').map((id) => document.getElementById(id)?.textContent ?? '').join(' ');
async function accessible(container: HTMLElement) {
  const found = (await axe.run(container, { rules: { 'color-contrast': { enabled: false }, region: { enabled: false } } })).violations.filter((v) => v.impact === 'serious' || v.impact === 'critical');
  expect(found.map((v) => v.id)).toEqual([]);
}

describe('FR-HRM-EXP-04 travel requests', () => {
  it('shows a trip with its itinerary, what is still open and the claim that used the advance', async () => {
    serve(() => wire(TRIP));
    const { container } = show(<TripsScreen />, shell(TRAVEL), '/t1');
    expect(await screen.findByRole('heading', { name: 'Travel request TR-2026-00001' })).toBeTruthy();
    expect(screen.getByText('Advance still open').nextElementSibling?.textContent).toContain('300');
    expect(within(screen.getByRole('table', { name: 'Itinerary' })).getByText('Karachi')).toBeTruthy();
    const ledger = screen.getByRole('table', { name: 'Advance account' });
    expect(within(ledger).getByRole('link', { name: 'EXP-0001' }).getAttribute('href')).toBe('/expenses/claims/k1');
    expect(screen.queryByRole('button', { name: 'Record payout' })).toBeNull(); // the traveller never pays themselves
    expect(screen.getByRole('link', { name: 'Claim expenses' }).getAttribute('href')).toBe('/expenses/new?trip=t1');
    await accessible(container);
  });

  it('sends the typed amounts exactly and puts the server\'s words at the field that is wrong', async () => {
    serve((method, url) => (url.includes('new-context') ? json(CONTEXT) : method === 'POST' ? problem('errors.data.invalid_request', 400, { advanceRequested: ['errors.hrm.travel.advance_above_estimate'], 'legs[0].travelOn': ['errors.data.required'] }) : json({})));
    show(<TripsScreen />, shell(TRAVEL), '/new');
    await userEvent.type(await screen.findByRole('textbox', { name: /Purpose of the trip/ }), 'Client visit');
    await userEvent.type(screen.getByRole('textbox', { name: /Estimated cost PKR/ }), '1000.10');
    await userEvent.type(screen.getByRole('textbox', { name: /Advance needed PKR/ }), '1000.20');
    await userEvent.type(screen.getByRole('textbox', { name: /^From/ }), 'Lahore');
    await userEvent.click(screen.getByRole('button', { name: 'Submit for approval' }));
    expect(await screen.findByText('Correct the marked fields.')).toBeTruthy();
    const call = posts()[0]!;
    expect(call.text).toContain('"estimatedCost":1000.10');
    expect(call.text).toContain('"advanceRequested":1000.20');
    expect(call.body).toMatchObject({ submit: true, legs: [{ fromPlace: 'Lahore', mode: 'air' }] });
    expect(call.body).not.toHaveProperty('startDate'); // an empty date is left out, never sent as text
    expect(describedBy(screen.getByRole('textbox', { name: /Advance needed PKR/ }))).toMatch(/cannot be more than the estimated cost/);
  });

  it('lets finance record a return with a reference and shows why the server refuses it', async () => {
    serve((method) => (method === 'POST' ? problem('errors.hrm.travel.advance_balance') : wire({ ...TRIP, canSettle: true })));
    show(<TripsScreen />, shell(['hrm.travel_requests.read', 'hrm.travel_requests.settle']), '/t1');
    await userEvent.click(await screen.findByRole('button', { name: 'Record return' }));
    const dialog = screen.getByRole('dialog', { name: 'Record return' });
    expect(within(dialog).getByText(/Nothing is taken from salary/)).toBeTruthy();
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Amount PKR/ }), '300.5');
    expect((within(dialog).getByRole('button', { name: 'Record' }) as HTMLButtonElement).disabled).toBe(true); // no day and no reference yet
    for (const [part, digits] of [['month', '11'], ['day', '26'], ['year', '2026']] as const) await userEvent.type(within(dialog).getByRole('spinbutton', { name: new RegExp(part, 'i') }), digits);
    await userEvent.type(within(dialog).getByRole('textbox', { name: /reference/ }), 'R-7');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Record' }));
    expect(await within(dialog).findByText(/more than the approved advance, or more than what is still open/)).toBeTruthy();
    expect(posts()[0]!.text).toContain('"amount":300.5');
  });

  it('EXP-08 leaves the payout of an advance to somebody other than who approved it', async () => {
    const settle = shell(['hrm.travel_requests.read', 'hrm.travel_requests.settle']);
    serve(() => wire({ ...TRIP, canSettle: true }));
    show(<TripsScreen />, settle, '/t1');
    expect(await screen.findByRole('button', { name: 'Record payout' })).toBeTruthy();
    expect(screen.queryByText(/another person records its payout/)).toBeNull();
    cleanup();
    serve(() => wire({ ...TRIP, canSettle: true, canPayOut: false }));
    show(<TripsScreen />, settle, '/t1');
    expect(await screen.findByText('You approved this advance, so another person records its payout.')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Record payout' })).toBeNull();
    expect(screen.getByRole('button', { name: 'Record return' })).toBeTruthy();
    cleanup();
    serve(() => json(TO_PAY)); // the server's own answer to somebody who took no part in the approval (R-3441)
    show(<TripsScreen />, settle, '/t1');
    expect(await screen.findByRole('button', { name: 'Record payout' })).toBeTruthy();
  });

  it('GHR-06 says that amounts are hidden, never zero, and gives an approver no amount to type', async () => {
    serve(() => wire({ ...TRIP, status: 'submitted', amountsHidden: true, canDecide: true, estimatedCost: null, advanceRequested: null, advanceApproved: null, advanceOpen: null, entries: [], claims: [] }));
    show(<TripApprovalCard documentId="t1" documentType="hrm.travel_request" companyId={COMPANY} instanceId="w1" requesterUserId="u2" />, shell(['hrm.travel_requests.read']));
    expect((await screen.findAllByText('hidden', { exact: false })).length).toBeGreaterThan(0);
    expect(screen.queryByRole('textbox')).toBeNull();
  });

  it('GHR-06 R-2131 says that the itinerary is hidden from a reader who may not see where the person is', async () => {
    serve(() => wire({ ...TRIP, legsHidden: true, legs: [] }));
    show(<TripsScreen />, shell(['hrm.travel_requests.read']), '/t1');
    expect(await screen.findByText(/itinerary is shown only to the traveller/)).toBeTruthy();
    expect(screen.queryByText('Lahore')).toBeNull();
  });

  it('lets an approver allow less of the advance and shows Urdu', async () => {
    serve((method) => (method === 'POST' ? json({}) : wire({ ...TRIP, status: 'submitted', canDecide: true, advanceApproved: null, entries: [], claims: [] })));
    show(<TripApprovalCard documentId="t1" documentType="hrm.travel_request" companyId={COMPANY} instanceId="w1" requesterUserId="u2" />, shell(['hrm.travel_requests.decide']), '/', 'ur');
    const field = await screen.findByRole('textbox', { name: /آپ کی منظور کردہ پیشگی رقم/ });
    expect((field as HTMLInputElement).value).toBe('1500');
    await userEvent.clear(field);
    await userEvent.type(field, '900.25');
    await userEvent.click(screen.getByRole('button', { name: 'رقم محفوظ کریں' }));
    await waitFor(() => expect(posts()[0]?.text).toBe('{"amount":900.25}'));
  });
});

const LINE = (id: string, extra: Partial<CardLine> = {}): CardLine => ({ id, employmentId: null, employeeNo: null, date: '2026-11-20', amount: '250.50', currencyCode: 'PKR', merchant: `Shop ${id}`, reference: null, status: 'unmatched', method: null, claimLineId: null, alreadyReimbursed: false, ignoreReason: null, ...extra });
const STATEMENT = { statement: { id: 's1', statementRef: 'NOV', cardIssuer: 'Bank', currencyCode: 'PKR', paidBy: 'company', lineCount: 3 }, items: [LINE('a'), LINE('b', { status: 'matched', method: 'amount_date', claimLineId: 'l1', alreadyReimbursed: true }), LINE('c', { status: 'ignored', ignoreReason: 'Private' })] };
const CARDS = ['hrm.card_statements.read', 'hrm.card_statements.manage'];

describe('FR-HRM-EXP-08 card statements', () => {
  it('says who pays, warns about expenses paid twice and matches a transaction a person chooses', async () => {
    serve((method, url) => (url.endsWith('/candidates') ? json({ items: [{ claimLineId: 'l9', claimId: 'k9', claimNo: 'EXP-0009', employeeNo: 'E-12', date: '2026-11-19', amount: '250.50', currencyCode: 'PKR' }] }) : method === 'POST' ? json({}) : json(STATEMENT)));
    const { container } = show(<CardStatementsScreen />, shell(CARDS), '/s1');
    expect(await screen.findByText('1 matched expenses had already been reimbursed')).toBeTruthy();
    expect(screen.getByText('The company pays')).toBeTruthy();
    await accessible(container);
    await userEvent.click(screen.getByRole('button', { name: /Choose for Shop a/ }));
    const match = await screen.findByRole('button', { name: 'Match to EXP-0009' });
    expect(screen.getByText('E-12')).toBeTruthy(); // whose claim it is, before anybody's refund is stopped
    await userEvent.click(match);
    await waitFor(() => expect(posts()[0]).toMatchObject({ url: expect.stringContaining('/card-statement-lines/a/match') as string, body: { claimLineId: 'l9' } }));
  });

  it('reads the file first, never assumes who pays, and imports exactly what was shown', async () => {
    serve((_m, url) => (url.endsWith('/read-file')
      ? json(sent.filter((c) => c.url.endsWith('/read-file')).length === 1 ? { headers: ['Day', 'Total'], columns: { date: null, amount: null, currency: null, merchant: null, reference: null, employeeNo: null } }
        : { lines: [{ rowNo: 2, date: '2026-04-03', amount: '1250.50', currencyCode: null, merchant: 'Hotel', reference: null, employeeNo: 'E-77' }], problems: [], problemCount: 0 })
      : json({ id: 's2', matched: 1, unmatched: 0, alreadyReimbursed: 0 })));
    show(<CardStatementsScreen />, shell(CARDS), '/new');
    const choose = async (label: RegExp, option: string) => { await userEvent.click(screen.getByRole('button', { name: label })); await userEvent.click(await screen.findByRole('option', { name: option })); };
    await userEvent.upload(screen.getByLabelText('Statement file'), new File(['Day,Total\n03/04/2026,1250.50\n'], 'nov.csv', { type: 'text/csv' }));
    await screen.findByRole('heading', { name: 'Which column holds what' });
    expect((screen.getByRole('button', { name: 'Read the file' }) as HTMLButtonElement).disabled).toBe(true);
    await choose(/^Date|Date$/, 'Day');
    await choose(/Amount/, 'Total');
    await choose(/How dates are written/, 'dd/MM/yyyy');
    await userEvent.click(screen.getByRole('button', { name: 'Read the file' }));
    await userEvent.type(await screen.findByRole('textbox', { name: /Statement reference/ }), 'NOV');
    await userEvent.type(screen.getByRole('textbox', { name: /Statement currency/ }), 'pkr');
    expect((screen.getByRole('button', { name: 'Import and match' }) as HTMLButtonElement).disabled).toBe(true);
    await choose(/Who pays the card issuer/, 'The company pays');
    await userEvent.click(screen.getByRole('button', { name: 'Import and match' }));
    await waitFor(() => expect(posts().at(-1)?.body).toMatchObject({ statementRef: 'NOV', currencyCode: 'PKR', paidBy: 'company' }));
    expect(posts().at(-1)?.text).toContain('"amount":1250.50');
    expect(posts().at(-1)?.text).toContain('"employeeNo":"E-77"');
  });

  it('offers no action without the permission and tells a person who may not import', async () => {
    serve(() => json(STATEMENT));
    show(<CardStatementsScreen />, shell(['hrm.card_statements.read']), '/s1');
    await screen.findByText('Shop a');
    expect(screen.queryByRole('button', { name: /Choose|Undo|Match again/ })).toBeNull();
    cleanup();
    show(<CardStatementsScreen />, shell(['hrm.card_statements.read']), '/new');
    expect(screen.getByText('You may not see this')).toBeTruthy();
  });

  it('shows on the claim what the company card and the advance covered', () => {
    serve(() => json({ items: [] }));
    show(<ClaimReadOnly view={claim({ status: 'approved', canEdit: false, approvedTotal: '1200.0000', companyPaidTotal: '150.0000', advanceAppliedTotal: '0.0000', travelRequestId: 't1' })} />, shell(['hrm.expense_claims.read']));
    expect(screen.getByText('Paid by the company card').nextElementSibling?.textContent).toContain('150');
    expect(screen.queryByText('Travel advance used')).toBeNull();
    expect(screen.getByRole('link', { name: 'Open the trip' }).getAttribute('href')).toBe('/travel-requests/t1');
  });
});
