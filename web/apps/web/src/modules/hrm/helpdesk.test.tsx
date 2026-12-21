// The helpdesk screens (slice S1.72c instalment 4; FR-HRM-ERL-05, -08): an employee's own requests and the new-request dialog, the denied state, the agents' queue, and the texts in both languages.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import en from '@erp/i18n/messages/helpdesk.en.json';
import ur from '@erp/i18n/messages/helpdesk.ur.json';
import { COMPANY, json, sent, serve, shell, show } from './leave-test-kit';
import HelpdeskScreen from './helpdesk';
import HelpdeskQueueScreen from './helpdesk-queue';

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

describe('helpdesk texts', () => {
  it('has the same keys and placeholders in English and Urdu', () => {
    expect(Object.keys(ur).sort()).toEqual(Object.keys(en).sort());
    const holes = (s: string) => (s.match(/\{[a-z]+/g) ?? []).sort().join();
    for (const k of Object.keys(en) as Array<keyof typeof en>) expect(holes(ur[k])).toBe(holes(en[k]));
  });
});
