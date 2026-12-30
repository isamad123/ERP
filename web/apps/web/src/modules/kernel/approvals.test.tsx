// The approval inbox (slice S1.12d Build items 20 to 22; FR-KRN-WFL-08, FR-HRM-SSP-02, FR-KRN-IAM-14, FR-XM-32; spec 13
// STA-06): only the actions the server lists are offered; a task without any shows no decision button; a decision is
// reported once the server has answered; bulk approval previews the count and reports one result per task; a change
// that cannot be approved shows no approve button, and the person's own change none at all.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter, Route, Routes } from 'react-router';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { I18nRoot, serverTextsReady } from '@erp/i18n';
import { ToastProvider } from '@erp/ui';
import { accessFacts } from '../../navigation/screens';
import { ShellValueProvider, type ShellValue } from '../../shell/context';
import type { InboxItem, PendingChanges, TaskDetail } from '../../api/workflow';
import ApprovalsScreen from './approvals';
import GIFTS from '../../../../../../tests/WebAnswers/pending-gifts.json';
import TOGETHER from '../../../../../../tests/WebAnswers/approve-together.json';

const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

const COMPANY = '00000000-0000-7000-8000-000000000001';

function item(taskId: string, title: string, bulkApproval: boolean, extra: Partial<InboxItem> = {}): InboxItem {
  return {
    taskId, instanceId: `i-${taskId}`, documentType: 'test.expense', documentId: `d-${taskId}`, companyId: COMPANY, title: { en: title }, link: `/test/expenses/d-${taskId}`,
    stepKey: 'one', stepName: { en: 'Manager' }, requesterUserId: 'u-req', requesterName: 'Amna Requester', receivedAt: '2026-11-20T05:00:00Z', dueAt: null, queue: false,
    roleId: null, waitingForInformation: false, module: 'test', actingForUserId: null, actingForName: null, overdue: false, escalationLevel: 0, bulkApproval, ...extra,
  };
}

function detail(actions: string[]): TaskDetail {
  return {
    task: { id: 't1', stepKey: 'one', stepName: { en: 'Manager' }, status: 'pending', dueAt: null, infoRequestedAt: null, claimedAt: null, escalationLevel: 0 },
    request: { id: 'i-t1', documentType: 'test.expense', documentId: 'd-t1', companyId: COMPANY, status: 'running', requesterUserId: 'u-req', startedAt: '2026-11-20T05:00:00Z', title: { en: 'Expense claim of 1250' }, link: '/test/expenses/d-t1' },
    history: [{ id: 'h1', taskId: null, event: 'started', actorId: 'u-req', actingForUserId: null, at: '2026-11-20T05:00:00Z', details: {}, actorName: 'Amna Requester', actingForName: null }],
    context: {
      module: 'test', documentTypeName: { en: 'Expense claim' }, requesterName: 'Amna Requester', actingForName: 'Sara Khan', queue: false, bulkApproval: true,
      fields: [{ name: 'amount', type: 'money', label: { en: 'Amount' }, value: '1250.5000', displayName: null, displayNames: null }],
      actions: actions as TaskDetail['context']['actions'], reasonRequired: ['reject', 'return', 'reassign'],
    },
  };
}

function shell(writable = true, permissions: string[] = ['wf.workflow_tasks.read', 'wf.workflow_tasks.update', 'iam.maker_checker.approve']): ShellValue {
  const grants = permissions.map((code) => ({ code, companies: null }));
  return {
    me: { userId: 'u-me', displayName: 'Me', language: 'en', timeZone: 'Asia/Karachi', defaultCompanyId: COMPANY, companies: [{ id: COMPANY, code: 'C1', name: { en: 'First company' } }],
      permissions: grants, mfa: { required: false, methods: [], enrolBy: null }, numbers: { digits: 'western', grouping: 'international' } },
    capabilities: { modules: [], features: [], flags: [], state: 'active', nextState: null, nextStateOn: null, warnings: [] },
    facts: accessFacts([], grants, 'active'),
    can: (code: string) => permissions.includes(code),
    writable,
    activeCompany: null,
    setActiveCompany: () => undefined,
  };
}

interface Server { inbox?: InboxItem[]; task?: TaskDetail; changes?: PendingChanges; posted: { url: string; body: unknown }[]; bulkEnabled?: boolean; refuse?: string[]; seesChanges?: boolean; together?: () => Response }

function serve(server: Server) {
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    const path = url.split('?')[0];
    if (init?.method === 'POST') {
      server.posted.push({ url: path ?? url, body: init.body ? JSON.parse(String(init.body)) : null });
      if (path?.endsWith('/approve-together')) return server.together?.() ?? json(TOGETHER);
      if (path?.endsWith('/bulk-check')) {
        const ids = ((init.body ? JSON.parse(String(init.body)) : {}) as { taskIds: string[] }).taskIds;
        const items = ids.map((taskId) => (server.refuse?.includes(taskId) ? { taskId, outcome: 'refused', error: 'errors.workflow.task_not_found' } : { taskId, outcome: 'eligible', error: null }));
        return json({ eligible: items.filter((i) => i.outcome === 'eligible').length, refused: items.filter((i) => i.outcome === 'refused').length, items });
      }
      if (path?.endsWith('/bulk-approve')) {
        return json({ done: 1, refused: 1, results: [{ taskId: 't1', outcome: 'approved', status: 'approved', error: null }, { taskId: 't2', outcome: 'refused', status: null, error: 'errors.workflow.task_not_pending' }] });
      }
      return json({ instanceId: 'i-t1', status: 'running', openTaskIds: ['t9'] });
    }
    if (path === '/api/wf/inbox/counts') return json({ seesChanges: server.seesChanges ?? false, total: server.inbox?.length ?? 0, overdue: 0, documentTypes: [{ documentType: 'test.expense', module: 'test', name: { en: 'Expense claim' }, count: server.inbox?.length ?? 0, overdue: 0 }], changeApprovals: server.changes?.toDecide.length ?? 0 });
    if (path === '/api/wf/inbox/summary') return json({ total: server.inbox?.length ?? 0, overdue: 0, escalated: 0, delegated: 0, bulkEnabled: server.bulkEnabled ?? true, documentTypes: [], ages: [{ bucket: '0_1', count: server.inbox?.length ?? 0 }, { bucket: '2_3', count: 0 }, { bucket: '4_7', count: 0 }, { bucket: '8_plus', count: 0 }] });
    if (path === '/api/wf/inbox') return json(server.inbox ?? []);
    if (path?.startsWith('/api/wf/tasks/')) return server.task ? json(server.task) : json({ status: 404, title: 'errors.workflow.task_not_found' }, 404);
    if (path === '/api/hrm/policy-versions/v2/changes') return json({ against: 1, changes: [{ path: 'days', before: '20', after: '25' }], more: false });
    if (path === '/api/iam/maker-checker-requests/pending') return json(server.changes ?? { toDecide: [], mine: [] });
    return json({ status: 404, title: 'errors.data.not_found' }, 404);
  }));
}

function show(path: string, value = shell()) {
  render(
    <MemoryRouter initialEntries={[path]}>
      <I18nRoot locale="en">
        <ToastProvider>
          <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
            <ShellValueProvider value={value}>
              <Routes><Route path="/approvals/*" element={<ApprovalsScreen />} /></Routes>
            </ShellValueProvider>
          </QueryClientProvider>
        </ToastProvider>
      </I18nRoot>
    </MemoryRouter>,
  );
}

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe('FR-KRN-WFL-08 FR-XM-32 approval inbox', () => {
  it('offers exactly the actions the server allows, and reports a decision only after the server answered', async () => {
    const server: Server = { inbox: [item('t1', 'Expense claim of 1250', true)], task: detail(['approve', 'reject', 'ask']), posted: [] };
    serve(server);
    show('/approvals/tasks/t1');
    const panel = await screen.findByRole('complementary', { name: 'Request details' });
    const decide = await within(panel).findByRole('group', { name: 'Your decision' });
    // S1.79b (redesign brief): reject comes last, away from approve.
    expect(within(decide).getAllByRole('button').map((b) => b.textContent)).toEqual(['Approve', 'Ask for information', 'Reject']);
    expect(within(panel).getByText('1,250.5000')).toBeTruthy(); // the exact decimal text
    expect(within(panel).getAllByText(/For .Sara Khan./).length).toBeGreaterThan(0);

    await userEvent.click(within(decide).getByRole('button', { name: 'Reject' }));
    const dialog = await screen.findByRole('dialog');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Reject' }));
    expect(await within(dialog).findByText('Give a reason.')).toBeTruthy(); // nothing sent without the reason
    expect(server.posted).toEqual([]);
    await userEvent.type(within(dialog).getByRole('textbox'), 'Missing receipt');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Reject' }));
    await waitFor(() => expect(server.posted).toEqual([{ url: '/api/wf/tasks/t1/reject', body: { comment: 'Missing receipt' } }]));
    expect(await screen.findByText('Rejected. Expense claim of 1250 is closed.')).toBeTruthy();
  });

  it('R-2693 says in words what the request keeps back, and its link opens the page that has it', async () => {
    const task = detail(['approve']);
    task.request.link = '/payroll/runs/d-t1';
    task.context.leftOut = [{ en: 'Total net pay', ur: 'کل خالص تنخواہ' }, { en: 'Change of total net pay (percent)' }];
    serve({ inbox: [item('t1', 'Payroll run approval', false)], task, posted: [] });
    show('/approvals/tasks/t1');
    const panel = await screen.findByRole('complementary', { name: 'Request details' });
    expect(await within(panel).findByText(/^Not shown here: Total net pay, Change of total net pay \(percent\)\. .*Open the document before you decide\.$/)).toBeTruthy();
    expect(within(panel).getByRole('link', { name: 'Open the document' }).getAttribute('href')).toBe('/payroll/runs/d-t1');
  });

  it('shows no decision button when the server allows none, nor in read-only', async () => {
    serve({ inbox: [item('t1', 'Expense claim of 1250', false)], task: detail([]), posted: [] });
    show('/approvals/tasks/t1');
    const panel = await screen.findByRole('complementary', { name: 'Request details' });
    expect(await within(panel).findByText('There is nothing for you to decide on this request now.')).toBeTruthy();
    expect(within(panel).queryByRole('button', { name: 'Approve' })).toBeNull();
  });

  it('hides decisions while the licence is read-only', async () => {
    serve({ inbox: [item('t1', 'Expense claim of 1250', true)], task: detail(['approve', 'reject']), posted: [] });
    show('/approvals/tasks/t1', shell(false));
    const panel = await screen.findByRole('complementary', { name: 'Request details' });
    expect(await within(panel).findByText('The licence is read-only: requests can be read but not decided.')).toBeTruthy();
    expect(within(panel).queryByRole('button', { name: 'Approve' })).toBeNull();
  });

  it('previews a bulk approval and lists one result per task', async () => {
    const server: Server = { inbox: [item('t1', 'Claim A', true), item('t2', 'Claim B', true), item('t3', 'Claim C', false)], posted: [] };
    serve(server);
    show('/approvals');
    await screen.findByText('Claim A');
    await userEvent.click(screen.getByRole('checkbox', { name: /Select all/i }));
    await userEvent.click(await screen.findByRole('button', { name: 'Approve selected' }));
    const dialog = await screen.findByRole('dialog', { name: 'Approve several requests' });
    expect(within(dialog).getByText(/2 requests will be approved/)).toBeTruthy();
    expect(within(dialog).getByText('Claim C')).toBeTruthy(); // decided on its own
    await userEvent.click(within(dialog).getByRole('button', { name: 'Approve 2 requests' }));
    await waitFor(() => expect(server.posted).toEqual([
      { url: '/api/wf/tasks/bulk-check', body: { taskIds: ['t1', 't2'] } },
      { url: '/api/wf/tasks/bulk-approve', body: { taskIds: ['t1', 't2'], comment: null, confirmedCount: 2 } },
    ]));
    expect(await within(dialog).findByText('Approved: 1. Not approved: 1.')).toBeTruthy();
    expect(within(dialog).getByText('This task has already been decided.')).toBeTruthy();
  });

  it('names a request the server refuses in the check and confirms only the number it would approve', async () => {
    const server: Server = { inbox: [item('t1', 'Claim A', true), item('t2', 'My own claim', true)], posted: [], refuse: ['t2'] };
    serve(server);
    show('/approvals');
    await screen.findByText('Claim A');
    await userEvent.click(screen.getByRole('checkbox', { name: /Select all/i }));
    await userEvent.click(await screen.findByRole('button', { name: 'Approve selected' }));
    const dialog = await screen.findByRole('dialog', { name: 'Approve several requests' });
    expect(await within(dialog).findByText(/1 request will be approved/)).toBeTruthy();
    expect(within(dialog).getByText('My own claim')).toBeTruthy(); // refused by name, left as it is
    await userEvent.click(within(dialog).getByRole('button', { name: 'Approve 1 request' }));
    await waitFor(() => expect(server.posted.at(-1)).toEqual({ url: '/api/wf/tasks/bulk-approve', body: { taskIds: ['t1'], comment: null, confirmedCount: 1 } }));
  });

  it('offers no bulk approval while the organisation has it switched off', async () => {
    serve({ inbox: [item('t1', 'Claim A', true)], posted: [], bulkEnabled: false });
    show('/approvals');
    await screen.findByText('Claim A');
    expect(screen.queryByRole('checkbox', { name: /Select all/i })).toBeNull();
  });
});

describe('FR-KRN-IAM-14 approvals of changes', () => {
  const change = (id: string, canApprove: boolean, problem: string | null) => ({
    id, kind: 'cfg.setting.change', requestedBy: 'u-other', requestedByName: 'Bilal Admin', requestedAt: '2026-11-20T05:00:00Z', expiresAt: '2026-11-27T05:00:00Z',
    reason: 'month end', subject: { en: 'Approval test' }, canApprove, approveProblem: problem,
    details: [{ label: 'changes.detail.newValue', type: 'text' as const, text: '42', date: null, names: null, items: null }],
  });

  it('offers approve only where approving would pass, and no decision on the person\'s own change', async () => {
    serve({ changes: { toDecide: [change('c1', true, null), change('c2', false, 'errors.access.company_not_covered')], mine: [change('c3', false, 'errors.maker_checker.own_request')] }, posted: [] });
    show('/approvals/changes');
    const first = await screen.findAllByRole('listitem', { name: /Change the setting .Approval test./ });
    expect(first).toHaveLength(3);
    const [approvable, refused, mine] = first as [HTMLElement, HTMLElement, HTMLElement];
    expect(within(approvable).getByRole('button', { name: 'Approve' })).toBeTruthy();
    expect(within(refused).queryByRole('button', { name: 'Approve' })).toBeNull();
    expect(within(refused).getByRole('button', { name: 'Reject' })).toBeTruthy();
    expect(within(mine).queryAllByRole('button')).toEqual([]);
    expect(within(mine).getByText('Waiting for a second person')).toBeTruthy();
    expect(within(approvable).getByText('42')).toBeTruthy();
  });

  it('R-3612: a change that waits as long as its pay period is open shows no last day to decide', async () => {
    serve({ changes: { toDecide: [change('c1', true, null), { ...change('c2', true, null), kind: 'hrm.pay_inputs.enter', expiresAt: null as unknown as string }], mine: [] }, posted: [] });
    show('/approvals/changes');
    const cards = await screen.findAllByRole('listitem');
    expect(cards.map((c) => /Can be decided until/.test(c.textContent ?? ''))).toEqual([true, false]);
  });

  it('shows a module\'s own labels and values in words (S1.20d: HR payment accounts)', async () => {
    await serverTextsReady;
    const held = {
      ...change('c9', true, null), kind: 'hrm.employee_bank_accounts.change',
      details: [
        { label: 'hrm.bank_account.detail.payment_mode', type: 'key' as const, text: 'hrm.bank_account.mode.bank_transfer', date: null, names: null, items: null },
        { label: 'hrm.bank_account.detail.same_account', type: 'key' as const, text: 'hrm.bank_account.detail.person_not_shown', date: null, names: null, items: null },
      ],
    };
    serve({ changes: { toDecide: [held], mine: [] }, posted: [] });
    show('/approvals/changes');
    const [card] = await screen.findAllByRole('listitem');
    expect(within(card as HTMLElement).getByText('Paid by')).toBeTruthy();
    expect(within(card as HTMLElement).getByText('Bank transfer')).toBeTruthy();
    expect(within(card as HTMLElement).getByText('Same account as')).toBeTruthy();
    expect(within(card as HTMLElement).queryByText('hrm.bank_account.mode.bank_transfer')).toBeNull();
  });

  // What the server answers with three roles and one setting waiting, and to approving the three together (integration test G28_R3455_only_gifts_of_one_kind...).
  const waiting = GIFTS as unknown as PendingChanges;

  it('G28 FR-KRN-IAM-14 several roles are approved in one step: every one is shown, nothing is chosen beforehand, and each has its own answer', async () => {
    await serverTextsReady;
    const server: Server = { changes: waiting, posted: [] };
    serve(server);
    show('/approvals/changes');
    await userEvent.click(await screen.findByRole('button', { name: 'Approve several roles of people' }));
    expect(screen.queryByRole('button', { name: 'Approve several group members' })).toBeNull(); // nothing of that kind waits
    const dialog = await screen.findByRole('dialog', { name: 'Approve several roles of people' });
    const cards = within(dialog).getAllByRole('listitem', { name: /^Give a role to/ });
    expect(cards).toHaveLength(3); // the setting that waits is not among them
    for (const card of cards) {
      for (const fact of ['Role', 'Company', 'From']) expect(within(card).getByText(fact)).toBeTruthy();
      expect(within(card).getByText(/^Asked by/)).toBeTruthy();
      expect(within(card).getByText(/^Their reason/)).toBeTruthy();
      expect((within(card).getByRole('checkbox') as HTMLInputElement).checked).toBe(false);
    }
    expect((within(dialog).getByRole('button', { name: 'Approve' }) as HTMLButtonElement).disabled).toBe(true);
    await userEvent.click(within(cards[1] as HTMLElement).getByRole('checkbox'));
    expect(within(dialog).getByRole('button', { name: 'Approve 1 request' })).toBeTruthy();
    await userEvent.click(within(dialog).getByRole('checkbox', { name: 'Choose all 3' }));
    await userEvent.type(within(dialog).getByRole('textbox'), 'payroll team');
    await userEvent.dblClick(within(dialog).getByRole('button', { name: 'Approve 3 requests' }));
    expect(await within(dialog).findByText(/^Approved: 1\. Not approved: 2\./)).toBeTruthy();
    const ids = waiting.toDecide.filter((c) => c.kind === 'iam.role.assign').map((c) => c.id);
    expect(server.posted).toEqual([{ url: '/api/iam/maker-checker-requests/approve-together', body: { ids, confirmedCount: 3, reason: 'payroll team' } }]);
    expect(within(dialog).getAllByText('Approved')).toHaveLength(1);
    expect(within(dialog).getAllByText('Not approved')).toHaveLength(2);
    expect(within(dialog).getAllByText(/^Rule:/)).toHaveLength(2); // segregation of duties, named
    expect(within(dialog).queryByText(/errors\./)).toBeNull();
  });

  it('G28 no clear answer to the step is said as not known, and somebody who only reads gets no button', async () => {
    const server: Server = { changes: waiting, posted: [], together: () => { throw new TypeError('network'); } };
    serve(server);
    show('/approvals/changes');
    await userEvent.click(await screen.findByRole('button', { name: 'Approve several roles of people' }));
    const dialog = await screen.findByRole('dialog', { name: 'Approve several roles of people' });
    await userEvent.click(within(dialog).getByRole('checkbox', { name: 'Choose all 3' }));
    await userEvent.click(within(dialog).getByRole('button', { name: 'Approve 3 requests' }));
    expect(await within(dialog).findByText(/The server gave no clear answer/)).toBeTruthy();
    expect(within(dialog).queryByText(/^Approved:/)).toBeNull();
    cleanup();
    serve(server);
    show('/approvals/changes', shell(false));
    await screen.findAllByRole('listitem', { name: /^Give a role to/ });
    expect(screen.queryByRole('button', { name: 'Approve several roles of people' })).toBeNull();
  });

  it('G28 a request to untick the authenticator box says for whom and why it is asked', async () => {
    const held = { ...change('c4', true, null), kind: 'iam.user.authenticator_off', details: [
      { label: 'changes.detail.tickedFor', type: 'key' as const, text: 'changes.detail.tickedForEverybody', date: null, names: null, items: null },
      { label: 'changes.detail.tickedFor', type: 'names' as const, text: null, date: null, names: { en: 'HR Admin' }, items: null }] };
    serve({ changes: { toDecide: [held], mine: [] }, posted: [] });
    show('/approvals/changes');
    const card = await screen.findByRole('listitem', { name: /Stop asking .Approval test. for an authenticator app/ });
    expect(within(card).getByText('Your settings ask it of everybody')).toBeTruthy();
    expect(within(card).getByText(/HR Admin/)).toBeTruthy();
  });

  it('S1.86 FR-KRN-IAM-14 FR-HRM-PAY-06 somebody who approves one kind of change only, a salary for example, finds the list; nobody else sees the tab', async () => {
    const approver = ['wf.workflow_tasks.read', 'hrm.pay.change.approve'];
    serve({ changes: { toDecide: [change('c1', true, null)], mine: [] }, posted: [], seesChanges: true });
    show('/approvals', shell(true, approver));
    await userEvent.click(await screen.findByRole('tab', { name: /Approvals of changes/ }));
    expect(await screen.findAllByRole('listitem')).toHaveLength(1);
    cleanup();
    serve({ posted: [] });
    show('/approvals', shell(true, approver));
    expect(await screen.findByText('Nothing is waiting for you')).toBeTruthy();
    expect(screen.queryByRole('tab')).toBeNull();
  });

  it('shows the second person what a held activation changes, as the first one saw it (FR-ADM-NAV-07, review S1.74d2 L9)', async () => {
    serve({ changes: { toDecide: [{ ...change('c5', true, null), kind: 'hrm.policy.version_activation', versionId: 'v2' }, change('c6', true, null)], mine: [] }, posted: [] });
    show('/approvals/changes');
    const table = await screen.findByRole('table', { name: 'What this changes' });
    expect(within(table).getAllByRole('row')[1]?.textContent).toBe('days2025');
    expect(screen.getAllByRole('table')).toHaveLength(1);
  });
});
