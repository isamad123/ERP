// S1.100 item 3 (FR-HRM-LON-04): why an installment was held, released or moved: when, which, by whom and the reason, newest first and every page; nothing at all for whoever the server does not answer.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import type { LoanDetail } from '../../api/loans';
import { json, problem, sent, serve, shell, show } from '../hrm/leave-test-kit';
import { LoanAdjustments } from './loan-adjustments';

const NAMES = { people: [{ userId: 'u-clerk', employeeNo: 'E-77' }], periods: [{ id: 'p1', start: '2026-12-01', end: '2026-12-31' }, { id: 'p2', start: '2027-01-01', end: '2027-01-31' }] };
const LOAN = { id: 'l1', schedule: [{ id: 'i1', seq: 2 }], adjustmentNames: NAMES } as unknown as LoanDetail;
const HELD = { id: 'a1', installmentId: 'i1', action: 'hold', fromPeriodId: 'p1', toPeriodId: null, reason: 'Dispute with the employee', createdAt: '2026-12-02T06:00:00Z', createdBy: 'u-clerk' };
const MOVED = { id: 'a2', installmentId: 'i1', action: 'move', fromPeriodId: 'p1', toPeriodId: 'p2', reason: 'Asked for', createdAt: '2026-12-03T06:00:00Z', createdBy: 'u-hr' };

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('FR-HRM-LON-04 what was done to an installment', () => {
  it('tells every step with its reason and who did it, newest first, from every page', async () => {
    serve((_m, url) => (url.includes('after=a1') ? json({ items: [MOVED], next: null }) : json({ items: [HELD], next: 'a1' })));
    show(<LoanAdjustments d={LOAN} />, shell([]));
    const rows = within(await screen.findByRole('region', { name: 'Installments held, released or moved' })).getAllByRole('row');
    expect(rows).toHaveLength(3);
    expect(rows[1]!.textContent).toContain('Moved from');
    expect(rows[1]!.textContent).toMatch(/2027/);
    expect(rows[1]!.textContent).toContain('You');
    expect(rows[2]!.textContent).toContain('Held');
    expect(rows[2]!.textContent).toContain('Dispute with the employee');
    expect(rows[2]!.textContent).toContain('E-77');
  });

  it('says when nothing was done, and nothing at all to whoever the server does not name them to', async () => {
    serve(() => json({ items: [], next: null }));
    show(<LoanAdjustments d={LOAN} />, shell([]));
    expect(await screen.findByText('No installment of this loan was held, released or moved.')).toBeTruthy();
    cleanup();
    serve(() => json({ items: [HELD], next: null }));
    show(<LoanAdjustments d={{ ...LOAN, adjustmentNames: undefined } as unknown as LoanDetail} />, shell(['hrm.loans.read']));
    expect(screen.queryByText(/held, released or moved/)).toBeNull();
    expect(sent).toHaveLength(0);
  });

  it("a list that cannot be read says why in the server's words and can be read again", async () => {
    let fail = true;
    serve(() => (fail ? problem('errors.access.denied', 403) : json({ items: [HELD], next: null })));
    show(<LoanAdjustments d={LOAN} />, shell([]));
    const again = await screen.findByRole('button', { name: 'Try again' });
    fail = false;
    await userEvent.click(again);
    expect(await screen.findByText('Dispute with the employee')).toBeTruthy();
  });

  it('R-3167 R-3168 names a refusal without a text, and says when a reason is not shown to this person', async () => {
    serve(() => problem('errors.hrm.loan.brand_new_rule', 403));
    show(<LoanAdjustments d={LOAN} />, shell([]));
    expect(await screen.findByText(/The server refused this \(errors\.hrm\.loan\.brand_new_rule\)/)).toBeTruthy();
    cleanup();
    serve(() => json({ items: [{ ...HELD, reason: undefined }], next: null }));
    show(<LoanAdjustments d={LOAN} />, shell([]));
    expect(await screen.findByText('Not shown to you')).toBeTruthy();
  });
});
