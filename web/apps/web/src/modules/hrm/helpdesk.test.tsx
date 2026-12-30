// The helpdesk screens (slice S1.72c instalment 4; FR-HRM-ERL-05, -08): an employee's own requests and the new-request dialog, the denied state, the agents' queue, and the texts in both languages.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { Route, Routes } from 'react-router';
import en from '@erp/i18n/messages/helpdesk.en.json';
import ur from '@erp/i18n/messages/helpdesk.ur.json';
import { COMPANY, json, sent, serve, shell, show } from './leave-test-kit';
import HelpdeskScreen from './helpdesk';
import HelpdeskQueueScreen from './helpdesk-queue';
import TicketScreen from './helpdesk-ticket';
import { articleHtml } from './helpdesk-articles';
import RelatedTickets from './helpdesk-related';

const ticket = (o: Record<string, unknown> = {}) => ({
  id: 't1', ticketNo: 'HD-2026-000001', status: 'open', priority: 'normal', subject: 'Salary certificate', categoryId: 'c1', channel: 'web', openedAt: '2026-12-01T05:00:00Z',
  responseDueAt: '2026-12-02T05:00:00Z', resolutionDueAt: '2026-12-05T05:00:00Z', firstResponseAt: null, resolvedAt: null, closedAt: null, mergedIntoId: null, rowVersion: 1, queueId: 'q1',
  assigneeUserId: null, responseMissed: false, resolutionMissed: false, ...o,
});
const category = { id: 'c1', companyId: COMPANY, code: 'letters', name: { en: 'Letters', ur: 'خطوط' }, queueId: 'q1', responseHours: 8, resolutionHours: 40, hoursBasis: 'working', status: 'active', rowVersion: 1 };

function serveHelpdesk() {
  serve((method, url) => {
    if (url.includes('/helpdesk/my-tickets')) return json([ticket()]);
    if (url.includes('/helpdesk/categories')) return json([category]);
    if (url.includes('/helpdesk/suggestions')) return json([]);
    if (url.includes('/helpdesk/kb')) return json([]);
    if (url.includes('/helpdesk/queue-tickets')) return json({ total: 1, items: [ticket()] });
    if (url.includes('/helpdesk/queues')) return json([]);
    if (url.endsWith('/helpdesk/tickets') && method === 'POST') return json({ id: 't2', status: 'open' }, 201);
    return json({});
  });
}

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('FR-HRM-ERL-05 employee helpdesk', () => {
  it('lists the person\'s own requests with their status', async () => {
    serveHelpdesk();
    show(<HelpdeskScreen />, shell(['hrm.helpdesk.read_own']));
    expect(await screen.findByText('Salary certificate')).toBeTruthy();
    expect(screen.getByText('HD-2026-000001')).toBeTruthy();
  });

  it('sends a new request with the chosen category', async () => {
    serveHelpdesk();
    show(<HelpdeskScreen />, shell(['hrm.helpdesk.read_own']));
    await screen.findByText('Salary certificate');
    await userEvent.click(screen.getByRole('button', { name: 'New request' }));
    await userEvent.click(await screen.findByRole('button', { name: /What is it about/ }));
    await userEvent.click(await screen.findByRole('option', { name: 'Letters' }));
    await userEvent.type(await screen.findByRole('textbox', { name: /Subject/ }), 'Need a letter');
    await userEvent.type(screen.getByRole('textbox', { name: /Describe your request/ }), 'Please issue it');
    await userEvent.click(screen.getByRole('button', { name: 'Send request' }));
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'POST' && c.url.endsWith('/api/hrm/helpdesk/tickets'))).toBe(true));
    expect(sent.find((c) => c.url.endsWith('/helpdesk/tickets'))!.body).toMatchObject({ categoryId: 'c1', subject: 'Need a letter', body: 'Please issue it' });
  });

  it('shows the denied state without the permission', async () => {
    serveHelpdesk();
    show(<HelpdeskScreen />, shell([]));
    expect(await screen.findByText('You do not have access to the help desk.')).toBeTruthy();
  });
});

describe('FR-HRM-ERL-08 agents queue', () => {
  it('lists the queue for an agent', async () => {
    serveHelpdesk();
    show(<HelpdeskQueueScreen />, shell(['hrm.helpdesk.agent']));
    expect(await screen.findByText('Salary certificate')).toBeTruthy();
  });
});

const queue = { id: 'q1', companyId: COMPANY, code: 'gen', name: { en: 'General' }, status: 'active', rowVersion: 1, members: ['u-1'] };
const article = { id: 'a1', code: 'pay-day', status: 'draft', versionNo: 1, titles: { en: 'Pay day' }, helpfulYes: 0, helpfulNo: 0 };

function serveSetup() {
  serve((method, url) => {
    if (url.includes('/helpdesk/queue-tickets')) return json({ total: 1, items: [ticket(), ticket({ id: 't9', ticketNo: 'HD-2026-000009', subject: 'Second' })] });
    if (url.includes('/helpdesk/queues/q1/members/')) return json({}, method === 'DELETE' ? 200 : 201);
    if (url.includes('/helpdesk/queues')) return json([queue]);
    if (url.includes('/helpdesk/categories/c1') && method === 'PUT') return json({});
    if (url.includes('/helpdesk/categories')) return json([category]);
    if (url.includes('/helpdesk/canned')) return json(method === 'GET' ? [] : {});
    if (url.includes('/helpdesk/kb/by-code/')) return json({ ...article, language: 'en', title: 'Pay day', body: '<p>On the last day <script>x()</script></p>', languages: ['en'], keywords: null });
    if (url.includes('/helpdesk/kb')) return json(method === 'GET' ? [article] : {});
    if (url.includes('/employee-list')) return json({ items: [{ id: 'e1', employeeNo: 'E-7', personId: 'p1', person: { firstName: 'Sana', lastName: 'Iqbal' } }], next: null });
    if (url.includes('/helpdesk/tickets/t1/merge') || url.includes('/helpdesk/tickets/t1/links')) return json({});
    if (url.includes('/helpdesk/tickets/t1')) return json({ ticket: ticket(), messages: [], rating: null, links: [], kb: [] });
    return json({});
  });
}

const open = async (name: string) => userEvent.click(await screen.findByRole('tab', { name }));

describe('FR-HRM-ERL-05 helpdesk set-up (S1.96)', () => {
  it('names a queue member by their employee and removes them', async () => {
    serveSetup();
    show(<HelpdeskQueueScreen />, shell(['hrm.helpdesk.manage']));
    await open('Set-up');
    await userEvent.click(await screen.findByRole('button', { name: 'Remove Sana Iqbal · E-7' }));
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'DELETE' && c.url.endsWith('/helpdesk/queues/q1/members/u-1'))).toBe(true));
  });

  it('changes a category without asking for its code', async () => {
    serveSetup();
    show(<HelpdeskQueueScreen />, shell(['hrm.helpdesk.manage']));
    await open('Set-up');
    await userEvent.click(await screen.findByRole('button', { name: 'Change Letters' }));
    expect(screen.queryByRole('textbox', { name: /Code/ })).toBeNull();
    await userEvent.click(await screen.findByRole('button', { name: 'Save' }));
    await vi.waitFor(() => expect(sent.find((c) => c.method === 'PUT' && c.url.endsWith('/helpdesk/categories/c1'))?.body).toMatchObject({ queueId: 'q1', responseHours: 8, hoursBasis: 'working' }));
  });

  it('turns plain article text into escaped paragraphs and never runs a script on show', async () => {
    expect(articleHtml('a < b\n\nsecond')).toBe('<p>a &lt; b</p><p>second</p>');
    expect(articleHtml('<ul><li>x</li></ul>')).toBe('<ul><li>x</li></ul>');
    serveSetup();
    show(<HelpdeskQueueScreen />, shell(['hrm.kb.manage']));
    await userEvent.click(await screen.findByRole('button', { name: 'Read Pay day' }));
    expect(await screen.findByText('On the last day')).toBeTruthy();
    expect(document.querySelector('script')).toBeNull();
    expect(sent.some((c) => c.url.includes(`/kb/by-code/pay-day?companyId=${COMPANY}`))).toBe(true); // the company chosen on the page (R-2928)
    await userEvent.click(screen.getAllByRole('button', { name: 'Close' }).at(-1)!);
    await userEvent.click(screen.getByRole('button', { name: 'Publish Pay day' }));
    await vi.waitFor(() => expect(sent.some((c) => c.url.endsWith('/helpdesk/kb/a1/publish'))).toBe(true));
  });

  it('merges a ticket into one chosen from the queue', async () => {
    serveSetup();
    window.history.pushState({}, '', '/helpdesk/t1');
    show(<RelatedTickets id="t1" links={[]} live />, shell(['hrm.helpdesk.agent']));
    await userEvent.click(await screen.findByRole('button', { name: /Another open request/ }));
    await userEvent.click(await screen.findByRole('option', { name: 'HD-2026-000009: Second' }));
    await userEvent.click(screen.getByRole('button', { name: 'Merge this request into it' }));
    await vi.waitFor(() => expect(sent.find((c) => c.url.endsWith('/helpdesk/tickets/t1/merge'))?.body).toEqual({ intoId: 't9' }));
  });
});

describe('helpdesk texts', () => {
  it('has the same keys and placeholders in English and Urdu', () => {
    expect(Object.keys(ur).sort()).toEqual(Object.keys(en).sort());
    const holes = (s: string) => (s.match(/\{[a-z]+/g) ?? []).sort().join();
    for (const k of Object.keys(en) as Array<keyof typeof en>) expect(holes(ur[k])).toBe(holes(en[k]));
  });
});

describe('X2 internal notes on a request (FR-HRM-ERL-05)', () => {
  const page = (internalNotes: boolean) => {
    serve((_, url) => (url.includes('/helpdesk/tickets/t1') ? json({ ticket: ticket(), messages: [], rating: null, links: [], kb: [], internalNotes }) : url.includes('/helpdesk/canned') ? json([]) : json({})));
    show(<Routes><Route path="/helpdesk/tickets/:id" element={<TicketScreen />} /></Routes>, shell(['hrm.helpdesk.agent']), '/helpdesk/tickets/t1');
  };
  it('offers one to an agent, and none on the agent\'s own request', async () => {
    page(true);
    expect(await screen.findByRole('checkbox', { name: /nternal/ })).toBeTruthy();
    cleanup();
    page(false);
    await screen.findByRole('textbox', { name: /eply/ });
    expect(screen.queryByRole('checkbox', { name: /nternal/ })).toBeNull();
  });
});
