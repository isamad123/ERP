// The policy publication screens (slice S1.24c; FR-HRM-DOC-06): HR's list and actions (a draft is published with its row version, a published one gets a new version or is withdrawn with a reason),
// the acceptance report, the employee's section of policies to accept (the button records the acceptance), the denied states and the texts in both languages.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import en from '@erp/i18n/messages/publications.en.json';
import ur from '@erp/i18n/messages/publications.ur.json';
import { json, sent, serve, shell, show } from './leave-test-kit';
import PublicationsScreen from './publications';
import MyLettersScreen from './my-letters';

const entry = (o: Record<string, unknown> = {}) => ({
  id: 'p1', companyId: 'c1', policyCode: 'conduct', version: 1, title: { en: 'Code of conduct', ur: 'ضابطہ اخلاق' }, status: 'draft', requiresAck: true, audienceRule: { conditions: [] }, publishedAt: null,
  withdrawnAt: null, withdrawReason: null, supersedesId: null, fileId: 'f1', audience: 0, acknowledged: 0, rowVersion: 3, ...o,
});
const HR = ['hrm.policy_publications.read', 'hrm.policy_publications.create', 'hrm.policy_publications.update', 'hrm.policy_publications.publish', 'hrm.policy_publications.withdraw'];
const REPORT = {
  publication: entry({ id: 'p2', status: 'published', audience: 10, acknowledged: 9 }), audience: 10, acknowledged: 9, pending: 1, percent: 90,
  notYet: [{ employmentId: 'e10', employeeNo: 'E-10', name: 'Sara Ahmed', unitId: 'u1', unit: { en: 'Finance' }, acknowledgedAt: null }],
  done: [{ employmentId: 'e1', employeeNo: 'E-1', name: 'Ali Khan', unitId: 'u1', unit: { en: 'Finance' }, acknowledgedAt: '2026-11-20T00:00:00Z' }],
};

function serveHr(items: unknown[]) {
  serve((method, url) => {
    if (url.includes('/report')) return json(REPORT);
    if (url.includes('/api/hrm/policy-publications') && method === 'GET') return json({ items, total: items.length });
    return json(entry({ status: 'published' }));
  });
}

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('FR-HRM-DOC-06 HR publications', () => {
  it('publishes a draft with its row version and offers a new version and withdrawal for a published one', async () => {
    serveHr([entry(), entry({ id: 'p2', status: 'published', audience: 10, acknowledged: 9, rowVersion: 8 })]);
    show(<PublicationsScreen />, shell(HR));
    const table = await screen.findByRole('region', { name: 'Policy publications' });
    expect(within(table).getAllByRole('row')).toHaveLength(3);
    await userEvent.click(within(table).getByRole('button', { name: 'Publish' }));
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'POST' && c.url.endsWith('/api/hrm/policy-publications/p1/publish'))).toBe(true));
    expect(sent.find((c) => c.url.endsWith('/p1/publish'))!.body).toEqual({ rowVersion: 3 });
    await userEvent.click(within(table).getByRole('button', { name: 'New version' }));
    await vi.waitFor(() => expect(sent.some((c) => c.url.endsWith('/api/hrm/policy-publications/p2/new-version'))).toBe(true));
  });

  it('withdraws only with a reason', async () => {
    serveHr([entry({ id: 'p2', status: 'published', audience: 10, acknowledged: 9, rowVersion: 8 })]);
    show(<PublicationsScreen />, shell(HR));
    const table = await screen.findByRole('region', { name: 'Policy publications' });
    await userEvent.click(within(table).getByRole('button', { name: 'Withdraw' }));
    const confirm = await screen.findByRole('button', { name: 'Withdraw', hidden: false });
    expect((screen.getAllByRole('button', { name: 'Withdraw' }).at(-1) as HTMLButtonElement).disabled).toBe(true);
    await userEvent.type(screen.getByRole('textbox', { name: /Reason/ }), 'Replaced by the handbook');
    await userEvent.click(screen.getAllByRole('button', { name: 'Withdraw' }).at(-1)!);
    await vi.waitFor(() => expect(sent.some((c) => c.url.endsWith('/api/hrm/policy-publications/p2/withdraw'))).toBe(true));
    expect(sent.find((c) => c.url.endsWith('/p2/withdraw'))!.body).toEqual({ reason: 'Replaced by the handbook', rowVersion: 8 });
    expect(confirm).toBeTruthy();
  });

  it('shows the report with the percent and names the person who has not accepted', async () => {
    serveHr([entry({ id: 'p2', status: 'published', audience: 10, acknowledged: 9 })]);
    show(<PublicationsScreen />, shell(HR));
    const table = await screen.findByRole('region', { name: 'Policy publications' });
    await userEvent.click(within(table).getByRole('button', { name: 'Report' }));
    expect(await screen.findByText(/90% accepted/)).toBeTruthy();
    expect(screen.getByText('E-10')).toBeTruthy();
    expect(screen.getByText('Sara Ahmed')).toBeTruthy();
  });

  it('shows the empty and denied states', async () => {
    serveHr([]);
    show(<PublicationsScreen />, shell(HR));
    expect(await screen.findByText('No policy publications')).toBeTruthy();
    cleanup();
    show(<PublicationsScreen />, shell(['hrm.policy_publications.read']));
    expect(await screen.findByText('You do not have access to policy publications.')).toBeTruthy();
  });
});

describe('FR-HRM-DOC-06 the employee section', () => {
  it('lists what reaches the employee and records the acceptance', async () => {
    serve((_method, url) => {
      if (url.includes('/policy-publications/p3/acknowledge')) return json({ id: 'p3', acknowledged: true });
      if (url.includes('/api/hrm/policy-publications/mine')) return json({ items: [{ id: 'p3', policyCode: 'conduct', version: 2, title: { en: 'Code of conduct' }, publishedAt: '2026-11-20T00:00:00Z', requiresAck: true, acknowledged: false, acknowledgedAt: null, fileId: 'f' }] });
      return json({ items: [], total: 0 });
    });
    show(<MyLettersScreen />, shell(['hrm.employee_letters.read', 'hrm.policy_acknowledgements.create']));
    const card = await screen.findByRole('region', { name: 'Code of conduct' });
    await userEvent.click(within(card).getByRole('button', { name: 'I have read and accept' }));
    await vi.waitFor(() => expect(sent.some((c) => c.url.endsWith('/api/hrm/policy-publications/p3/acknowledge'))).toBe(true));
  });

  it('shows the empty state when nothing reaches the employee', async () => {
    serve((_m, url) => (url.includes('/policy-publications/mine') ? json({ items: [] }) : json({ items: [], total: 0 })));
    show(<MyLettersScreen />, shell(['hrm.policy_acknowledgements.create']));
    expect(await screen.findByText('No policies to accept')).toBeTruthy();
  });
});

describe('texts', () => {
  it('has the same keys in both languages with Urdu text', () => {
    expect(Object.keys(ur).sort()).toEqual(Object.keys(en).sort());
    for (const key of Object.keys(en)) {
      const text = (ur as Record<string, string>)[key] as string;
      expect(text.trim().length).toBeGreaterThan(0);
      expect(text).toMatch(/[؀-ۿ]/);
    }
  });
});
