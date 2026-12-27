// Requests I sent (slice S1.95 item 1; FR-KRN-WFL-07; R-2901, R-2902, R-2905, R-3000, R-3001, R-3008): the list with questions first, the answer for a document of any type, several questions, refusals, an answer that is lost or comes too late, a full list, somebody else's request, read-only, Urdu.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import axe from 'axe-core';
import { loadLocale } from '@erp/i18n';
import { setWriteConfirmation } from '../../api/client';
import type { SentRequest } from '../../api/self';
import { json, lost, posts, problem, sent, serve, shell, showRouted } from '../hrm/expense-test-kit';
import SentRequestsScreen from './self-requests';

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

const question = (taskId: string, text: string | null = 'Which project is this for?', askedBy: string | null = 'u-boss') => ({ taskId, askedBy, askedAt: '2026-12-20T06:00:00Z', question: text });
const request = (id: string, extra: Partial<SentRequest> = {}): SentRequest => ({
  id, documentType: 'hrm.loan_application', companyId: 'c', title: { en: `Loan ${id}`, ur: `قرض ${id}` }, link: '/pay/loans/l1', status: 'running', startedAt: '2026-12-19T06:00:00Z', completedAt: null,
  currentTasks: [{ taskId: `t-${id}`, stepKey: 'finance', stepName: { en: 'Finance', ur: 'فنانس' }, dueAt: null, overdue: false }], questions: [], ...extra,
});
const history = [
  { id: 'h1', taskId: null, event: 'started', actorId: 'u-me', actingForUserId: null, at: '2026-12-19T06:00:00Z', details: {}, actorName: 'Mona Me', actingForName: null },
  { id: 'h2', taskId: 't-r1', event: 'info_requested', actorId: 'u-boss', actingForUserId: null, at: '2026-12-20T06:00:00Z', details: { question: 'Which project is this for?' }, actorName: 'Bilal Boss', actingForName: null },
];
const detail = (r: SentRequest, requesterUserId = 'u-me') => ({ request: { id: r.id, status: r.status, title: r.title, link: r.link, startedAt: r.startedAt, requesterUserId }, tasks: r.currentTasks.map((x) => ({ stepKey: x.stepKey, stepName: x.stepName, status: 'pending', dueAt: x.dueAt })), history });
const open = (path = '/sent-requests', writable = true, locale: 'en' | 'ur' = 'en') => showRouted('/sent-requests/*', <SentRequestsScreen />, shell(['wf.workflow_instances.read'], writable), path, locale);
async function accessible() {
  const found = (await axe.run(document.querySelector('.erp-page') ?? document.body, { rules: { 'color-contrast': { enabled: false }, region: { enabled: false } } })).violations.filter((v) => v.impact === 'serious' || v.impact === 'critical');
  expect(found.map((v) => `${v.id}: ${v.nodes[0]?.html ?? ''}`)).toEqual([]);
}

describe('FR-KRN-WFL-07 the requests I sent', () => {
  it('puts a request with a question first, says where each stands, and asks the server for the finished ones', async () => {
    serve((_m, url) => json(url.includes('status=approved') ? [request('old', { status: 'approved', currentTasks: [] })] : [request('r0'), request('r1', { questions: [question('t1')] })]));
    open();
    const list = await screen.findByRole('list', { name: 'Sent for approval' });
    const rows = within(list).getAllByRole('listitem');
    expect(rows.map((r) => within(r).getByRole('link').textContent)).toEqual(['Loan r1', 'Loan r0']);
    expect(within(rows[0]!).getByText('Question for you')).toBeTruthy();
    expect(rows[1]!.textContent).toMatch(/Waiting for: .Finance.*Waiting for a decision/);
    await accessible();
    const user = userEvent.setup();
    await user.click(screen.getByRole('button', { name: /Show/ }));
    await user.click(await screen.findByRole('option', { name: 'Approved' }));
    expect(await screen.findByRole('link', { name: 'Loan old' })).toBeTruthy();
    expect(sent.at(-1)?.url).toBe('/api/wf/my-requests?status=approved');
  });

  it('shows the question with who asked, sends the answer once and says so; the box goes and the history takes the keyboard', async () => {
    let answered = false;
    serve((method, url) => {
      if (method === 'POST') { answered = true; return json({ instanceId: 'r1', status: 'running', openTaskIds: [] }); }
      const r = request('r1', { questions: answered ? [] : [question('t1')] });
      return json(url.includes('/instances/') ? detail(r) : [r]);
    });
    open('/sent-requests/r1');
    const card = await screen.findByRole('region', { name: 'A question waits for your answer' });
    expect(within(card).getByText('Which project is this for?')).toBeTruthy();
    expect(card.textContent).toMatch(/Asked by .Bilal Boss/);
    await accessible();
    const user = userEvent.setup();
    await user.click(within(card).getByRole('button', { name: 'Send the answer' }));
    expect(within(card).getByText('Write an answer.')).toBeTruthy();
    expect(posts()).toHaveLength(0);
    await user.type(within(card).getByRole('textbox', { name: /Your answer/ }), '  The new office  ');
    await user.click(within(card).getByRole('button', { name: 'Send the answer' }));
    expect(await screen.findByText('Your answer was sent.')).toBeTruthy();
    expect(posts()).toEqual([expect.objectContaining({ method: 'POST', url: '/api/wf/instances/r1/answer', body: { answer: 'The new office' } })]);
    await waitFor(() => expect(screen.queryByRole('textbox')).toBeNull());
    expect(document.activeElement?.textContent).toBe('History');
    expect(screen.getByRole('link', { name: 'Open the request' }).getAttribute('href')).toBe('/pay/loans/l1');
    expect(sent.some((c) => c.url === '/api/wf/my-requests?openQuestion=true')).toBe(true); // R-3008: however old the request is
    expect(sent.some((c) => c.url === '/api/wf/my-requests')).toBe(false);
  });

  it('R-2902 shows every question above one box and says the answer goes to all of them; a question without a text is not hidden', async () => {
    const r = request('r1', { questions: [question('t1'), question('t2', null, null)] });
    serve((_m, url) => json(url.includes('/instances/') ? detail(r) : [r]));
    open('/sent-requests/r1');
    const card = await screen.findByRole('region', { name: 'Questions wait for your answer' });
    expect(within(card).getByText('Your answer goes to everybody who asked.')).toBeTruthy();
    expect(within(card).getByText(/The text of the question is not available/)).toBeTruthy();
    expect(within(card).getAllByRole('textbox')).toHaveLength(1);
  });

  const write = async (text: string) => {
    const user = userEvent.setup();
    await user.type(await screen.findByRole('textbox', { name: /Your answer/ }), text);
    await user.click(screen.getByRole('button', { name: 'Send the answer' }));
    return user;
  };
  const box = () => screen.queryByRole('textbox', { name: /Your answer/ }) as HTMLTextAreaElement | null;

  it('R-3000 shows the refusal together with the unsent answer when the question is gone meanwhile, until the person closes it', async () => {
    let refused = false;
    serve((method, url) => {
      if (method === 'POST') { refused = true; return problem('errors.workflow.no_question', 409); }
      const r = request('r1', refused ? { status: 'approved', currentTasks: [] } : { questions: [question('t1')] });
      return json(url.includes('/instances/') ? detail(r) : [r].filter((x) => x.questions.length > 0));
    });
    open('/sent-requests/r1');
    const user = await write('Late');
    const card = await screen.findByRole('region', { name: 'What you wrote' });
    expect(within(card).getByRole('alert').textContent).toBe('There is no question waiting for an answer.');
    expect(within(card).getByText('Late')).toBeTruthy();
    expect(screen.getByText('Approved')).toBeTruthy();
    expect(box()).toBeNull();
    await accessible();
    await user.click(within(card).getByRole('button', { name: 'Close' }));
    expect(screen.queryByText('Late')).toBeNull();
  });

  it('R-3000 R-3001 keeps the box and the text when the connection fails for the answer and for every reading after it, and says that nobody knows whether it was sent', async () => {
    let down = false;
    const r = request('r1', { questions: [question('t1')] });
    serve((method, url) => { if (method === 'POST') down = true; return down ? lost() : json(url.includes('/instances/') ? detail(r) : [r]); });
    open('/sent-requests/r1');
    const user = await write('The new office');
    expect((await screen.findByRole('alert')).textContent).toMatch(/not known whether this was done/);
    expect(await screen.findByText(/could not be read again/)).toBeTruthy();
    expect(box()?.value).toBe('The new office');
    down = false;
    await user.click(screen.getByRole('button', { name: 'Try again' }));
    await waitFor(() => expect(screen.queryByText(/could not be read again/)).toBeNull());
    expect(box()?.value).toBe('The new office');
  });

  it('R-3001 says that the answer arrived when only the server\'s reply was lost and the history now holds it', async () => {
    let answered = false;
    const mine = { id: 'h3', taskId: 't-r1', event: 'info_answered', actorId: 'u-me', actingForUserId: null, at: '2026-12-21T06:00:00Z', details: { answer: 'The new office' }, actorName: 'Mona Me', actingForName: null };
    serve((method, url) => {
      if (method === 'POST') { answered = true; return lost(); }
      const r = request('r1', { questions: answered ? [] : [question('t1')] });
      return json(url.includes('/instances/') ? { ...detail(r), history: answered ? [...history, mine] : history } : [r]);
    });
    open('/sent-requests/r1');
    await write('The new office');
    expect(await screen.findByText('Your answer was sent.')).toBeTruthy();
    expect(screen.queryByRole('region', { name: 'What you wrote' })).toBeNull();
    expect(screen.queryByRole('alert')).toBeNull();
  });

  it('R-3008 says that a full list is not everything and still shows a question about an older request', async () => {
    const many = Array.from({ length: 200 }, (_, i) => request(`n${i}`));
    serve((_m, url) => json(url.includes('openQuestion=true') ? [request('old', { questions: [question('t1')] })] : many));
    open();
    expect(await screen.findByText(/Only the newest 200 are listed/)).toBeTruthy();
    await waitFor(() => expect(within(screen.getAllByRole('listitem')[0]!).getByRole('link').textContent).toBe('Loan old'));
    expect(screen.getAllByRole('listitem')).toHaveLength(201);
  });

  it('R-3003 a change the person chose not to make in production is not told as a lost connection', async () => {
    setWriteConfirmation(() => Promise.resolve(false));
    try {
      const r = request('r1', { questions: [question('t1')] });
      serve((_m, url) => json(url.includes('/instances/') ? detail(r) : [r]));
      open('/sent-requests/r1');
      await write('Yes');
      expect((await screen.findByRole('alert')).textContent).toMatch(/you chose not to change production/);
      expect(box()?.value).toBe('Yes');
      expect(posts()).toHaveLength(0);
    } finally {
      setWriteConfirmation(null);
    }
  });

  it('offers no answer on somebody else\'s request, nor for one that does not exist', async () => {
    const r = request('r1', { questions: [question('t1')] });
    serve((_m, url) => json(url.includes('/instances/') ? detail(r, 'u-other') : []));
    open('/sent-requests/r1');
    expect(await screen.findByRole('heading', { name: 'This request is not one of yours' })).toBeTruthy();
    expect(screen.queryByText('Loan r1')).toBeNull();
    cleanup();
    serve((_m, url) => (url.includes('/instances/') ? problem('errors.workflow.request_not_found', 404) : json([])));
    open('/sent-requests/nope');
    expect(await screen.findByRole('heading', { name: 'This request is not one of yours' })).toBeTruthy();
  });

  it('is empty, fails and is read-only in words', async () => {
    serve(() => json([]));
    open();
    expect(await screen.findByText('No request of yours is waiting for a decision.')).toBeTruthy();
    cleanup();
    serve(() => problem('errors.access.forbidden', 403));
    open();
    expect(await screen.findByRole('button', { name: 'Try again' })).toBeTruthy();
    cleanup();
    const r = request('r1', { questions: [question('t1')] });
    serve((_m, url) => json(url.includes('/instances/') ? detail(r) : [r]));
    open('/sent-requests/r1', false);
    expect((await screen.findByRole('button', { name: 'Send the answer' }) as HTMLButtonElement).disabled).toBe(true);
  });

  it('reads in Urdu', async () => {
    await loadLocale('ur');
    serve((_m, url) => { const r = request('r1', { questions: [question('t1')] }); return json(url.includes('/instances/') ? detail(r) : [r]); });
    open('/sent-requests/r1', true, 'ur');
    expect(await screen.findByRole('heading', { level: 1, name: 'قرض r1' })).toBeTruthy();
    expect(await screen.findByRole('button', { name: 'جواب بھیجیں' })).toBeTruthy();
  });
});
