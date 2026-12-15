// Pre-boarding and leave restrictions (slice S1.73b; FR-HRM-ONB-02, ONB-10, FR-HRM-LVE-09): the new hire's own tasks with what each asks for and whether it is done, the buddy, the buddy's own
// list with counts only, the denied state, and the restrictions list and its end action.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import enR from '@erp/i18n/messages/leaveRestrictions.en.json';
import urR from '@erp/i18n/messages/leaveRestrictions.ur.json';
import en from '@erp/i18n/messages/checklists.en.json';
import ur from '@erp/i18n/messages/checklists.ur.json';
import { json, sent, serve, shell, show } from './leave-test-kit';
import PreboardingScreen from './preboarding';
import LeaveRestrictionsScreen from './leave-restrictions';

const item = (o: Record<string, unknown> = {}) => ({
  id: 'i1', title: { en: 'Hand in your degree' }, dueDate: '2026-12-20', status: 'pending', overdue: false, actionKind: 'document', actionRef: 'degree', actionDone: false, rowVersion: 4, ...o,
});
const page = (items: unknown[], buddy: unknown = null) => ({
  employments: [{ employmentId: 'e1', employeeNo: 'E-9', status: 'pre_joining', joiningDate: '2026-12-28', daysToJoining: 10, checklistId: 'c1', buddy, progress: { total: items.length, closed: 0 }, items }],
});
const WORK = ['hrm.checklist_items.read', 'hrm.checklist_items.update'];

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('FR-HRM-ONB-02 FR-HRM-ONB-10 the pre-boarding page', () => {
  it('shows the days to go, the buddy and each task with what it asks for; a task whose paper is missing cannot be marked done from here', async () => {
    serve((_m, url) => (url.endsWith('/api/hrm/me/preboarding')
      ? json(page([item(), item({ id: 'i2', title: { en: 'Give your bank details' }, actionKind: 'bank_details', actionRef: null, actionDone: true }), item({ id: 'i3', title: { en: 'Coffee with your buddy' }, actionKind: 'check_in', actionRef: null, actionDone: null })], { employeeNo: 'E-2', name: 'Sana Khan', since: '2026-12-10' }))
      : json({ items: [] })));
    show(<PreboardingScreen />, shell(WORK));
    expect(await screen.findByText('10 days to your first day')).toBeTruthy();
    expect(screen.getByText('Your buddy is Sana Khan (E-2).')).toBeTruthy();
    const degree = screen.getByRole('listitem', { name: 'Hand in your degree' });
    expect(within(degree).getByText(/Hand in a paper — not done yet/)).toBeTruthy();
    expect(within(degree).queryByRole('button', { name: 'Mark done' })).toBeNull(); // the server refuses it anyway; the page does not offer it
    expect(within(degree).getByRole('button', { name: 'Go and do it' })).toBeTruthy();
    const bank = screen.getByRole('listitem', { name: 'Give your bank details' });
    expect(within(bank).getByRole('button', { name: 'Mark done' })).toBeTruthy(); // done in fact: it can be closed
    const coffee = screen.getByRole('listitem', { name: 'Coffee with your buddy' });
    expect(within(coffee).getByRole('button', { name: 'Mark done' })).toBeTruthy(); // a check-in is held between people, nothing is checked
    await userEvent.click(within(bank).getByRole('button', { name: 'Mark done' }));
    await vi.waitFor(() => expect(sent.some((c) => c.url.endsWith('/api/hrm/checklist-tasks/i2/done'))).toBe(true));
    expect(sent.find((c) => c.url.endsWith('/i2/done'))!.body).toEqual({ rowVersion: 4 });
  });

  it('starts the form of a survey item and lists the new colleagues a buddy looks after with counts only', async () => {
    serve((_m, url) => {
      if (url.endsWith('/api/hrm/me/preboarding')) return json(page([item({ id: 'i4', title: { en: 'Tell us how week one went' }, actionKind: 'survey', actionRef: 'settling' })]));
      if (url.endsWith('/api/hrm/my/buddy-of')) return json({ items: [{ employmentId: 'e7', employeeNo: 'E-7', name: 'Omar Ali', joiningDate: '2026-12-30', status: 'pre_joining', openItems: 3, overdueItems: 1, nextDue: '2026-12-31' }] });
      if (url.endsWith('/start-form')) return json({ responseId: 'r1', started: true });
      return json({});
    });
    show(<PreboardingScreen />, shell([...WORK, 'hrm.onboarding_buddies.read_own']));
    expect(await screen.findByText('3 open tasks, 1 overdue')).toBeTruthy();
    expect(screen.getByText('Omar Ali')).toBeTruthy();
    await userEvent.click(await screen.findByRole('button', { name: 'Open the form' }));
    await vi.waitFor(() => expect(sent.some((c) => c.url.endsWith('/api/hrm/checklist-tasks/i4/start-form'))).toBe(true));
  });

  it('shows the denied state and has every text in both languages', async () => {
    serve(() => json({}));
    show(<PreboardingScreen />, shell([]));
    expect(await screen.findByText('You do not have access to checklist tasks.')).toBeTruthy();
    expect(Object.keys(ur).filter((k) => k.startsWith('ck.pre.') || k.startsWith('ck.action.')).sort()).toEqual(Object.keys(en).filter((k) => k.startsWith('ck.pre.') || k.startsWith('ck.action.')).sort());
    expect(Object.keys(urR).sort()).toEqual(Object.keys(enR).sort());
  });
});

describe('FR-HRM-LVE-09 the leave restrictions screen', () => {
  const row = (o: Record<string, unknown> = {}) => ({
    id: 'r1', companyId: 'co1', code: 'YEAR_END', nameI18n: { en: 'Year-end close' }, kind: 'blackout', fromDate: '2026-12-20', toDate: '2026-12-31', appliesRule: { conditions: [] }, leaveTypes: ['annual'],
    maxPeople: null, reason: 'TEST', isActive: true, rowVersion: 3, ...o,
  });
  const CAN = ['hrm.leave_restrictions.read', 'hrm.leave_restrictions.create', 'hrm.leave_restrictions.update'];

  it('lists restrictions and ends one with its own version', async () => {
    serve((method, url) => (url.includes('/api/hrm/leave-restrictions') && method === 'GET' ? json({ items: [row(), row({ id: 'r2', code: 'TEAM', kind: 'max_concurrent', maxPeople: 2, leaveTypes: [] })] }) : json(row({ isActive: false }))));
    show(<LeaveRestrictionsScreen />, shell(CAN));
    expect((await screen.findAllByText('Year-end close')).length).toBeGreaterThan(0);
    expect(screen.getByText('All types')).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: 'End or bring back restriction YEAR_END' }));
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'PUT' && c.url.endsWith('/api/hrm/leave-restrictions/r1'))).toBe(true));
    const body = sent.find((c) => c.method === 'PUT')!.body as Record<string, unknown>;
    expect(body).toMatchObject({ isActive: false, rowVersion: 3, kind: 'blackout', leaveTypes: ['annual'] });
  });

  it('shows the denied state', async () => {
    serve(() => json({ items: [] }));
    show(<LeaveRestrictionsScreen />, shell([]));
    expect(await screen.findByText('You do not have access to leave restrictions.')).toBeTruthy();
  });
});
