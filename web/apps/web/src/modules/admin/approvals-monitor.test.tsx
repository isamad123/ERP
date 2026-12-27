// The administrators' overview of approval requests (S1.99; FR-ADM-USR-03, R-3042): for whom each waits, cancelling with a reason only where the server says so, and a confidential one as title and state only (R-1209).
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import type { MonitorItem } from '../../api/workflow';
import ApprovalsMonitorScreen from './approvals-monitor';
import { COMPANY, json, shell, show } from './access-test-support';

const ADMIN = ['wf.workflow_instances.read', 'wf.workflow_instances.cancel', 'wf.workflow_tasks.reassign'];
const item = (o: Partial<MonitorItem> = {}): MonitorItem => ({
  id: 'r1', documentType: 'hrm.leave_request', companyId: COMPANY, status: 'running', startedAt: '2026-12-20T05:00:00Z', completedAt: null, title: { en: 'Leave of Ali' }, link: '/time/leave/requests/x', openTasks: 1, overdue: true, cannotAssign: false,
  typeName: { en: 'Leave request' }, requesterName: 'Ali Raza', confidential: false, canCancel: true, waitingFor: [{ person: 'Sara Khan', role: null }, { person: null, role: { en: 'HR Admin' } }], ...o,
});
const secret = item({ id: 'c1', title: { en: 'Case decision' }, typeName: { en: 'Decision type' }, requesterName: null, confidential: true, canCancel: false, waitingFor: null, startedAt: '2025-03-04T05:00:00Z', overdue: false });
let sent: { method: string; url: string; body: unknown }[] = [];
function serve(rows: () => MonitorItem[], write: () => Response | Promise<Response> = () => json({})) {
  sent = [];
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    const method = init?.method ?? 'GET';
    sent.push({ method, url, body: init?.body ? JSON.parse(String(init.body)) : null });
    if (method !== 'GET') return write();
    if (url.startsWith('/api/wf/instances/')) return json({ request: { id: 'r1', status: 'running' }, history: [] });
    return json(rows());
  }));
}
const open = (permissions = ADMIN, writable = true) => show('/', '/', <ApprovalsMonitorScreen />, shell(permissions, writable));
const row = async (name: RegExp) => (await screen.findByRole('rowheader', { name })).closest('tr') as HTMLElement;
const posts = () => sent.filter((s) => s.method === 'POST');
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('S1.99 FR-ADM-USR-03 all approval requests', () => {
  it('shows who sent it and for whom it waits, and only title and state of a confidential one', async () => {
    serve(() => [item(), secret]);
    open();
    const leave = await row(/Leave of Ali/);
    for (const text of ['Leave request', 'Ali Raza', 'Sara Khan', 'Everybody with the role HR Admin', 'Waiting for a decision', 'Late']) expect(within(leave).getByText(text)).toBeTruthy();
    const hidden = await row(/Case decision/);
    expect(within(hidden).queryByText('Decision type')).toBeNull();
    expect(hidden.textContent).not.toContain('2025');
    expect(within(hidden).getByText('Waiting for a decision')).toBeTruthy();
    expect(within(hidden).queryAllByRole('button')).toHaveLength(0);
    expect(within(hidden).queryAllByRole('link')).toHaveLength(0);
  });

  it('says before cancelling what follows, and for a task and a punch who still has something to do', async () => {
    for (const [documentType, words] of [['hrm.leave_request', /what it asks for does not happen/], ['hrm.task_review', /told to hand it in again/], ['hrm.location_exception', /counts until HR decides/]] as const) {
      serve(() => [item({ documentType })]);
      open();
      await userEvent.click(within(await row(/Leave of Ali/)).getByRole('button', { name: /^Cancel/ }));
      expect(within(screen.getByRole('alertdialog')).getByText(words)).toBeTruthy();
      cleanup();
    }
  });

  it('cancels with a reason only, and keeps the reason when the server refuses or no answer comes', async () => {
    const answers: (() => Response | Promise<Response>)[] = [() => new Response(JSON.stringify({ title: 'errors.workflow.not_running', status: 409 }), { status: 409 }), () => Promise.reject(new TypeError('cut')), () => json({})];
    serve(() => [item()], () => (answers.shift() ?? (() => json({})))());
    open();
    await userEvent.click(within(await row(/Leave of Ali/)).getByRole('button', { name: /^Cancel/ }));
    const dialog = screen.getByRole('alertdialog');
    const confirm = () => within(dialog).getByRole('button', { name: /^Cancel the request|^Cancel/ }) as HTMLButtonElement;
    expect(confirm().disabled).toBe(true);
    const reason = within(dialog).getByRole('textbox', { name: /Reason/ }) as HTMLTextAreaElement;
    await userEvent.type(reason, '   ');
    expect(confirm().disabled).toBe(true);
    await userEvent.type(reason, 'Sent twice');
    await userEvent.click(confirm());
    await waitFor(() => expect(posts()).toHaveLength(1));
    expect(posts()[0]).toEqual({ method: 'POST', url: '/api/wf/instances/r1/cancel', body: { reason: 'Sent twice' } });
    await waitFor(() => expect(confirm().disabled).toBe(false));
    await userEvent.click(confirm());
    expect(await within(dialog).findByText(/not known/)).toBeTruthy();
    expect(reason.value).toContain('Sent twice');
    await userEvent.click(confirm());
    await waitFor(() => expect(screen.queryByRole('alertdialog')).toBeNull());
  });

  it('offers no cancelling where the server says no, nor to a read-only customer; a filter that applies to open requests goes with the state', async () => {
    serve(() => [item({ canCancel: false })]);
    open(['wf.workflow_instances.read', 'wf.workflow_tasks.reassign']);
    const found = await row(/Leave of Ali/);
    expect(within(found).queryByRole('button', { name: /^Cancel/ })).toBeNull();
    await userEvent.click(screen.getByRole('button', { name: /Needs attention/ }));
    await userEvent.click(await screen.findByRole('option', { name: 'Late' }));
    await waitFor(() => expect(sent.some((s) => s.url.includes('overdue=true'))).toBe(true));
    await userEvent.click(screen.getByRole('button', { name: /^.*State/ }));
    await userEvent.click(await screen.findByRole('option', { name: 'Rejected' }));
    await waitFor(() => expect(sent.some((s) => s.url.includes('status=rejected') && !s.url.includes('overdue'))).toBe(true));
    cleanup();
    serve(() => [item()]);
    open(ADMIN, false);
    expect(within(await row(/Leave of Ali/)).queryByRole('button', { name: /^Cancel/ })).toBeNull();
  });

  it('asks nothing for somebody who is no administrator of requests', () => {
    serve(() => [item()]);
    open(['wf.workflow_instances.read']);
    expect(screen.getByText('This page is for administrators of approval requests.')).toBeTruthy();
    expect(sent).toEqual([]);
  });
});
