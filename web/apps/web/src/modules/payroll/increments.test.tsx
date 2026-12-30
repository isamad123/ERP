// The increment cycle screen (slice S1.44a; FR-HRM-CMP-02, GHR-06, FR-XM-32): the cycle list with its budget left, a cycle's budget position with the overrun warning, the proposals with the
// manager's recommendation and HR's review, a person without the salary class (no amount at all), the server's words for a refusal, the permission-denied state and both languages.
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { serverTextsReady } from '@erp/i18n';
import en from '@erp/i18n/messages/increments.en.json';
import ur from '@erp/i18n/messages/increments.ur.json';
import { COMPANY, json, posts, problem, serve, shell, show, type Body } from '../hrm/leave-test-kit';
import IncrementsScreen from './increments';

const CYCLE = (o: Record<string, unknown> = {}) => ({
  id: 'cy1', companyId: COMPANY, name: 'Annual 2027', effectiveDate: '2027-01-01', status: 'open', currencyCode: 'PKR', basisComponentId: 'b1', reviewCycleId: null,
  exceptionApproved: false, exceptionReason: null, proposalCounts: { recommended: 2 }, rowVersion: 1,
  budget: { amount: 100, committed: 0, inApproval: 0, recommended: 110, left: -10, over: true }, ...o,
});
const PROPOSAL = (o: Record<string, unknown> = {}) => ({
  id: 'p1', cycleId: 'cy1', employmentId: 'e1', employeeNo: 'E-001', name: 'Amna Khan', status: 'recommended', rating: 'A', notes: null, currentAmount: 1000, proposedAmount: 1060,
  proposedPercent: 6, raise: 60, compaRatio: 0.9, suggestedPercent: 8, rowVersion: 1, ...o,
});
const MANAGER = ['hrm.increment_cycles.read', 'hrm.increment_proposals.read', 'hrm.increment_proposals.update'];
const HR = [...MANAGER, 'hrm.increment_proposals.review', 'hrm.increment_cycles.update', 'hrm.increment_cycles.create'];
const ALL = [...HR, 'hrm.increment_cycles.apply', 'hrm.increment_cycles.exception'];

function serveCycles(over: { cycle?: unknown; proposals?: unknown[]; denied?: boolean } = {}, extra?: (m: string, u: string, b: Body) => Response | undefined) {
  serve((method, url, body) => {
    const custom = extra?.(method, url, body);
    if (custom) return custom;
    if (over.denied) return problem('errors.access.forbidden', 403);
    if (url.includes('/proposals')) return json({ proposals: over.proposals ?? [PROPOSAL()] });
    if (url.includes('/increment-cycles/cy1')) return json(over.cycle ?? CYCLE());
    if (url.includes('/increment-cycles')) return json({ cycles: [over.cycle ?? CYCLE()] });
    if (url.includes('/pay-components')) return json({ items: [{ id: 'b1', code: 'BASIC' }] });
    return json({});
  });
}
const openCycle = async () => { await userEvent.click(await screen.findByRole('button', { name: 'Open Annual 2027' })); await screen.findByRole('table', { name: 'Increment proposals' }); };

beforeAll(async () => { await serverTextsReady; });
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('FR-HRM-CMP-02 the cycles and the budget', () => {
  it('G34 (B162) a raise that was decided on says when a calibration has made the rating another one since', async () => {
    serveCycles({ proposals: [PROPOSAL({ rating: '4', ratingInForce: '3' }), PROPOSAL({ id: 'p2', employeeNo: 'E-002', name: 'Bilal Ali', rating: '5', ratingInForce: null })] });
    show(<IncrementsScreen />, shell(ALL));
    await openCycle();
    const table = screen.getByRole('table', { name: 'Increment proposals' });
    expect(within(within(table).getByText(/Amna Khan/).closest('tr') as HTMLElement).getByText('Now 3')).toBeTruthy();
    expect(within(within(table).getByText(/Bilal Ali/).closest('tr') as HTMLElement).queryByText(/^Now /)).toBeNull();
  });

  it('lists the cycles with their status and the budget left, and shows the overrun of a cycle beyond its budget', async () => {
    serveCycles();
    show(<IncrementsScreen />, shell(ALL));
    const list = await screen.findByRole('table', { name: 'Increment cycles' });
    expect(within(list).getByText('Annual 2027')).toBeTruthy();
    expect(within(list).getByText('Open for recommendations')).toBeTruthy();
    await openCycle();
    expect(screen.getByText(/beyond the budget/)).toBeTruthy();
    expect(screen.getAllByText('Recommended').length).toBe(2); // the budget line and the proposal's status
  });

  it('a person who may not read the budget is told so and sees no amount', async () => {
    const noBudget: Record<string, unknown> = { ...CYCLE() };
    delete noBudget.budget; // the server leaves the budget out for a person without the salary class
    serveCycles({ cycle: noBudget, proposals: [PROPOSAL({ currentAmount: undefined, proposedAmount: undefined, raise: undefined, compaRatio: undefined })] });
    show(<IncrementsScreen />, shell(MANAGER));
    await openCycle();
    expect(screen.getByText('The budget is not shown to you.')).toBeTruthy();
    expect(screen.getAllByText('Hidden').length).toBeGreaterThan(0);
    expect(screen.queryByText(/1,000/)).toBeNull();
  });

  it('shows the permission-denied state', async () => {
    serveCycles({ denied: true });
    show(<IncrementsScreen />, shell(MANAGER));
    expect(await screen.findByText('You do not have access to increment cycles.')).toBeTruthy();
  });
});

describe('FR-HRM-CMP-02 recommendation, review and application', () => {
  it('a manager recommends a percentage and the server decides the amount', async () => {
    serveCycles({ proposals: [PROPOSAL({ status: 'proposed', proposedPercent: null, proposedAmount: 1000 })] });
    show(<IncrementsScreen />, shell(MANAGER));
    await openCycle();
    await userEvent.type(screen.getByRole('textbox', { name: 'Percent for E-001' }), '6');
    await userEvent.click(screen.getByRole('button', { name: 'Recommend E-001' }));
    await vi.waitFor(() => expect(posts().find((p) => p.url.endsWith('/increment-proposals/p1/recommend'))?.body).toEqual({ proposedPercent: 6, proposedAmount: null, notes: null }));
  });

  it('HR sends a recommended proposal to approval or sends it back', async () => {
    serveCycles();
    show(<IncrementsScreen />, shell(HR));
    await openCycle();
    await userEvent.click(screen.getByRole('button', { name: 'Send to approval E-001' }));
    await vi.waitFor(() => expect(posts().find((p) => p.url.endsWith('/increment-proposals/p1/review'))?.body).toEqual({ decision: 'send' }));
    await userEvent.click(screen.getByRole('button', { name: 'Send back E-001' }));
    await vi.waitFor(() => expect(posts().filter((p) => p.url.endsWith('/increment-proposals/p1/review')).length).toBe(2));
  });

  it('a refusal beyond the budget is said in plain words', async () => {
    serveCycles({}, (m, u) => (m === 'POST' && u.endsWith('/review') ? problem('errors.hrm.comp.over_budget', 409) : undefined));
    show(<IncrementsScreen />, shell(HR));
    await openCycle();
    await userEvent.click(screen.getByRole('button', { name: 'Send to approval E-001' }));
    expect(await screen.findByText(/go beyond the cycle's budget/)).toBeTruthy();
  });

  it('applying the approved raises reports what was applied, held and not applied', async () => {
    serveCycles({ cycle: CYCLE({ status: 'approved' }) }, (m, u) => (m === 'POST' && u.endsWith('/apply') ? json({ cycleId: 'cy1', status: 'approved', applied: 1, pending: 1, failed: 0, results: [] }) : undefined));
    show(<IncrementsScreen />, shell(ALL));
    await openCycle();
    await userEvent.click(screen.getByRole('button', { name: 'Apply approved raises' }));
    expect(await screen.findByText('Applied: 1. Waiting for a second person: 1. Not applied: 0.')).toBeTruthy();
  });

  it('read-only state and a missing permission hide the actions', async () => {
    serveCycles();
    show(<IncrementsScreen />, shell(ALL, false));
    await openCycle();
    expect(screen.queryByRole('button', { name: 'Send to approval E-001' })).toBeNull();
    expect(screen.queryByRole('button', { name: 'Apply approved raises' })).toBeNull();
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
