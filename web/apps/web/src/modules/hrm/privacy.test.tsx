// The privacy pages (slice S1.89 part b; FR-ADM-SEC-06, FR-HRM-PRV-04, FR-HRM-EMP-19, FR-XM-32): only what the server would accept is offered, an erasure is confirmed on purpose, the approver sees the plan, and
// nothing about a person reaches a title or browser storage.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter, Route, Routes } from 'react-router';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { I18nRoot } from '@erp/i18n';
import { ToastProvider } from '@erp/ui';
import { ShellValueProvider } from '../../shell/context';
import { CANCELLED, setWriteConfirmation } from '../../api/client';
import { COMPANY, json, posts, problem, sent, serve, shell } from './leave-test-kit';
import PrivacyScreen from './privacy';
import PrivacyApprovalCard from './privacy-approval-card';
import MyDataScreen from './privacy-mine';

const HR = ['hrm.privacy_requests.read', 'hrm.privacy_requests.manage', 'hrm.employments.read', 'aud.history.view', 'hrm.employee_documents.read'];
const item = (category: string, outcome: string, o: Record<string, unknown> = {}) => ({ category, action: 'erase', outcome, records: 3, reason: null, retainUntil: null, warnings: [], until: null, ...o });
const due = [item('contact', 'allowed'), item('identity', 'allowed', { action: 'anonymise', records: 1 }), item('account', 'allowed', { action: 'anonymise' }),
  item('documents', 'refused', { reason: 'privacy.refused.legal_hold', retainUntil: '2030-01-31' }), item('payroll', 'kept', { action: 'keep', reason: 'privacy.keep.payroll' }), item('cases', 'kept', { action: 'keep', records: 4, reason: 'privacy.keep.cases' }), item('time', 'kept', { action: 'keep', records: 0, reason: 'privacy.keep.time' })];
const preview = (o: Record<string, unknown> = {}) => ({ personId: 'p1', personNo: 'P-1', companyId: COMPANY, today: '2026-12-27', employments: 1, hasUser: true, items: due, withIdentity: ['account', 'audit_values'], waiting: [], ...o });
const request = (o: Record<string, unknown> = {}) => ({
  id: 'r1', companyId: COMPANY, requestNo: 'PRV-2026-000007', kind: 'erasure', personId: 'p1', employmentId: 'e1', receivedOn: '2026-12-20', reason: 'Asked by letter', categories: ['contact'],
  plan: { subjects: [{ personId: 'p1', personNo: 'P-1', items: due }] }, outcome: null, workflowInstanceId: 'w1', documentId: null, expiresOn: null, completedAt: null, status: 'approved', createdAt: '2026-12-20T05:00:00Z', createdBy: 'u-hr', ...o,
});
const history = [{ id: 'h2', occurredAt: '2026-12-21T05:00:00Z', actorKind: 'user', actorName: 'Adil Approver', action: 'update', changes: [{ field: 'status', before: 'submitted', after: 'approved' }] },
  { id: 'h1', occurredAt: '2026-12-20T05:00:00Z', actorKind: 'user', actorName: 'Hira HR', action: 'insert', changes: [{ field: 'status', after: 'submitted' }] }];
const people = { items: [{ id: 'e1', personId: 'p1', employeeNo: 'E-1', status: 'separated', person: { firstName: 'Sana', lastName: 'Khan' } }, { id: 'e0', personId: 'p1', employeeNo: 'E-0', status: 'separated', person: { firstName: 'Sana', lastName: 'Khan' } }], next: null };

function server(o: { r?: Record<string, unknown>; preview?: () => Response; trail?: unknown; post?: () => Response } = {}) {
  serve((method, url) => {
    if (url.endsWith('/privacy/preview')) return o.preview?.() ?? json(preview());
    if (method === 'POST') return o.post?.() ?? json({ id: 'r1' }, 201);
    if (url.includes('employee-list')) return json(people);
    if (url.includes('/api/aud/history')) return json(history);
    if (url.includes('/api/wf/instances')) return json(o.trail ?? { request: { status: 'running' }, history: [] });
    if (url.includes('/privacy/categories')) return json([{ module: 'hrm', code: 'contact', action: 'erase', keepReason: null, retentionOf: 'contact', tables: [], retentionMonths: null, warnings: [] }]);
    if (url.includes('/privacy-requests/')) return json(request(o.r));
    return json({ items: [request()], next: null });
  });
}
function open(path: string, permissions = HR, element?: React.ReactNode) {
  render(
    <MemoryRouter initialEntries={[path]}><I18nRoot locale="en"><ToastProvider>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}><ShellValueProvider value={shell(permissions)}>
        {element ?? <Routes><Route path="/people/privacy/*" element={<PrivacyScreen />} /><Route path="/me/data" element={<MyDataScreen />} /></Routes>}
      </ShellValueProvider></QueryClientProvider>
    </ToastProvider></I18nRoot></MemoryRouter>);
}
const button = (name: string | RegExp) => screen.queryByRole('button', { name });
const disabled = (name: string) => (screen.getByRole('button', { name }) as HTMLButtonElement).disabled;
async function choosePerson() {
  await userEvent.type(await screen.findByRole('combobox', { name: /Person/ }), 'Sana');
  const options = await screen.findAllByRole('option', { name: /Sana/ }, { timeout: 3000 });
  expect(options).toHaveLength(1); // two employments, one person
  await userEvent.click(options[0] as HTMLElement);
  return screen.findByRole('heading', { name: 'What is kept about this person' });
}

afterEach(() => { cleanup(); vi.unstubAllGlobals(); document.title = ''; });

describe('FR-ADM-SEC-06 S189b a new request', () => {
  it('shows what goes, what stays, why and until when, before anything is asked, and never counts confidential cases', async () => {
    server();
    open('/people/privacy/new');
    await choosePerson();
    const table = screen.getByRole('table', { name: 'What is kept about this person' });
    const rows = within(table).getAllByRole('row').slice(1).map((r) => r.textContent ?? '');
    expect(rows.map((r) => /Is erased|Is made anonymous|Stays for now|Always stays|Nothing is kept/.exec(r)?.[0])).toEqual(['Is erased', 'Is made anonymous', 'Is made anonymous', 'Stays for now', 'Always stays', 'Always stays', 'Nothing is kept']);
    expect(rows[3]).toMatch(/Kept until .*2030/);
    expect(rows[5]).toContain('Confidential');
    expect(rows[5]).not.toMatch(/\b4\b/);
    expect(posts().every((c) => c.url.endsWith('/preview'))).toBe(true);
  });

  it('says the same about confidential cases whether there are any or not', async () => {
    const told: (string | null)[] = [];
    for (const records of [0, 4]) {
      server({ preview: () => json(preview({ items: [item('cases', 'kept', { action: 'keep', records, reason: 'privacy.keep.cases' })] })) });
      open('/people/privacy/new');
      await choosePerson();
      told.push(screen.getByRole('table', { name: 'What is kept about this person' }).textContent);
      cleanup();
    }
    expect(told[0]).toBe(told[1]);
  });

  it('sends an erasure only with something chosen, a reason and the tick, and takes the tick back when the choice changes', async () => {
    server();
    open('/people/privacy/new');
    await choosePerson();
    await userEvent.click(screen.getByRole('button', { name: 'Ask for an erasure' }));
    const boxes = within(screen.getByRole('group', { name: 'What is to go?' })).getAllByRole('checkbox') as HTMLInputElement[];
    expect(boxes).toHaveLength(2); // the account goes with the identity, never by itself
    expect(boxes.some((b) => b.checked)).toBe(false);
    await userEvent.type(screen.getByRole('textbox', { name: /Reason/ }), 'Asked by letter');
    await userEvent.click(boxes[0] as HTMLElement);
    const sure = screen.getByRole('checkbox', { name: /I have read what goes/ }) as HTMLInputElement;
    await userEvent.click(sure);
    expect(disabled('Send the erasure for approval')).toBe(false);
    await userEvent.click(boxes[1] as HTMLElement);
    expect(sure.checked).toBe(false);
    expect(disabled('Send the erasure for approval')).toBe(true);
    await userEvent.click(sure);
    await userEvent.click(screen.getByRole('button', { name: 'Send the erasure for approval' }));
    await waitFor(() => expect(posts().find((c) => c.url === '/api/hrm/privacy-requests')).toMatchObject({ body: { kind: 'erasure', personId: 'p1', receivedOn: '2026-12-27', reason: 'Asked by letter', categories: ['contact', 'identity'] } }));
  });

  it('R-2810 R-2812 names the person beside the tick, and shows the request that was made although the answer was lost', async () => {
    let made = false;
    serve((method, url) => {
      if (url.endsWith('/privacy/preview')) return json(preview(made ? { waiting: [{ id: 'r9', kind: 'erasure', requestNo: 'PRV-9', status: 'submitted' }] } : {}));
      if (method === 'POST') { made = true; throw new TypeError('connection lost'); }
      return json(people);
    });
    open('/people/privacy/new');
    await choosePerson();
    await userEvent.click(screen.getByRole('button', { name: 'Ask for an erasure' }));
    expect(screen.getByText(/This is about: .*Sana Khan · E-/)).toBeTruthy();
    await userEvent.type(screen.getByRole('textbox', { name: /Reason/ }), 'Asked by letter');
    await userEvent.click(within(screen.getByRole('group', { name: 'What is to go?' })).getAllByRole('checkbox')[0] as HTMLElement);
    await userEvent.click(screen.getByRole('checkbox', { name: /I have read what goes/ }));
    await userEvent.click(screen.getByRole('button', { name: 'Send the erasure for approval' }));
    expect(await screen.findByRole('link', { name: 'PRV-9' })).toBeTruthy();
    expect(screen.getByText(/not known whether this was done/)).toBeTruthy();
    expect(button('Send the erasure for approval')).toBeNull();
  });

  it('R-2813 looks at a person without asking whether to save in production, and calls a change not wanted there by its name', async () => {
    const ask = vi.fn(async () => false);
    setWriteConfirmation(ask);
    try {
      server();
      open('/people/privacy/new');
      await choosePerson();
      expect(ask).not.toHaveBeenCalled();
      await userEvent.click(screen.getByRole('button', { name: 'Ask for a copy' }));
      await userEvent.type(screen.getByRole('textbox', { name: /Reason/ }), 'Asked by letter');
      await userEvent.click(screen.getByRole('button', { name: 'Send for approval' }));
      expect(await screen.findByText(/you chose not to change production/)).toBeTruthy();
      expect(ask).toHaveBeenCalledTimes(1);
      expect(CANCELLED).toBe('env.confirm.cancelled');
    } finally { setWriteConfirmation(null); }
  });

  it('offers no erasure when nothing may go, no copy for a person without a user, and no second request of a kind', async () => {
    server({ preview: () => json(preview({ hasUser: false, items: [item('contact', 'refused', { reason: 'privacy.refused.active_employment' })] })) });
    open('/people/privacy/new');
    await choosePerson();
    expect(button('Ask for an erasure')).toBeNull();
    expect(button('Ask for a copy')).toBeNull();
    expect(screen.getByText(/Nothing about this person may be erased now/)).toBeTruthy();
    expect(screen.getByText(/the person has no user/)).toBeTruthy();
    cleanup();
    server({ preview: () => json(preview({ waiting: [{ id: 'r9', kind: 'access', requestNo: 'PRV-9', status: 'submitted' }] })) });
    open('/people/privacy/new');
    await choosePerson();
    expect(button('Ask for a copy')).toBeNull();
    expect(screen.getByRole('link', { name: 'PRV-9' }).getAttribute('href')).toBe('/people/privacy/r9');
  });

  it('shows the refusal for a request about oneself and nothing to ask', async () => {
    server({ preview: () => problem('errors.hrm.privacy.own_request', 403) });
    open('/people/privacy/new');
    await userEvent.type(await screen.findByRole('combobox', { name: /Person/ }), 'Sana');
    await userEvent.click((await screen.findAllByRole('option', { name: /Sana/ }, { timeout: 3000 }))[0] as HTMLElement);
    expect(await screen.findByRole('alert')).toBeTruthy();
    expect(button('Ask for a copy')).toBeNull();
  });

  it('is not there for a reader', async () => {
    server();
    open('/people/privacy/new', ['hrm.privacy_requests.read']);
    expect(screen.getByText('Your role does not allow this.')).toBeTruthy();
    cleanup();
    open('/people/privacy', ['hrm.privacy_requests.read']);
    await screen.findByRole('link', { name: 'PRV-2026-000007' });
    expect(button('New privacy request')).toBeNull();
    expect(screen.queryByRole('tab')).toBeNull();
  });
});

describe('FR-HRM-PRV-04 FR-XM-32 S189b the case record', () => {
  it('erases only after the plan of today was shown and the number of the request was typed', async () => {
    server({ post: () => json({ id: 'r1', status: 'completed' }) });
    open('/people/privacy/r1');
    expect(await screen.findByRole('table', { name: 'What may go today' })).toBeTruthy();
    expect(posts()[0]?.body).toEqual({ personId: 'p1', categories: ['contact', 'identity', 'account'] }); // what was approved, nothing more
    await userEvent.click(screen.getByRole('button', { name: 'Erase now' }));
    const dialog = screen.getByRole('alertdialog');
    const go = within(dialog).getByRole('button', { name: 'Erase now' }) as HTMLButtonElement;
    expect(go.disabled).toBe(true);
    await userEvent.type(within(dialog).getByRole('textbox'), 'PRV-2026-00000');
    expect(go.disabled).toBe(true);
    await userEvent.type(within(dialog).getByRole('textbox'), '7');
    await userEvent.click(go);
    await waitFor(() => expect(posts().map((c) => c.url)).toContain('/api/hrm/privacy-requests/r1/complete'));
  });

  it('R-2810 never says that nothing was done when the answer was lost, and shows the record as it is now', async () => {
    let status = 'approved';
    let cut = false;
    const outcome = { subjects: [{ personId: 'p1', done: [{ category: 'contact', deleted: 5, anonymised: 0 }], refused: [] }] };
    const answer = (method: string, url: string) => {
      if (url.endsWith('/privacy/preview')) return json(preview());
      if (method === 'POST') throw new TypeError('connection lost');
      if (cut) throw new TypeError('connection lost');
      if (url.includes('employee-list')) return json(people);
      if (url.includes('/api/aud/history')) return json(history);
      return json(request({ status, ...(status === 'completed' ? { outcome, completedAt: '2026-12-27T05:00:00Z' } : {}) }));
    };
    const erase = async () => {
      await userEvent.click(await screen.findByRole('button', { name: 'Erase now' }));
      const dialog = screen.getByRole('alertdialog');
      expect(within(dialog).getByText(/This is about: .*Sana Khan · E-1/)).toBeTruthy(); // R-2812
      await userEvent.type(within(dialog).getByRole('textbox'), 'PRV-2026-000007');
      return within(dialog).getByRole('button', { name: 'Erase now' });
    };
    // The server had carried it out, only its answer was lost.
    serve(answer);
    open('/people/privacy/r1');
    let go = await erase();
    status = 'completed';
    await userEvent.click(go);
    expect(await screen.findByRole('table', { name: 'What was done' })).toBeTruthy();
    expect(screen.getByText('Done')).toBeTruthy();
    expect(await screen.findByText(/The page was read again/)).toBeTruthy();
    for (const gone of [/Nothing was done/, /What may go today/]) expect(screen.queryByText(gone)).toBeNull();
    expect(button('Erase now')).toBeNull();
    cleanup();
    // Nothing answers any more: it is not known, and the page says that it may be out of date.
    status = 'approved';
    serve(answer);
    open('/people/privacy/r1');
    go = await erase();
    cut = true;
    await userEvent.click(go);
    expect(await screen.findByText(/not known whether this was done, wholly or in part/)).toBeTruthy();
    expect(await screen.findByText(/may be out of date/)).toBeTruthy();
    expect(screen.queryByText(/Nothing was done/)).toBeNull();
  });

  it('R-2810 reads the record again when a colleague was quicker', async () => {
    let status = 'approved';
    serve((method, url) => {
      if (url.endsWith('/privacy/preview')) return json(preview());
      if (method === 'POST') { status = 'completed'; return problem('errors.hrm.privacy.not_approved', 409); }
      if (url.includes('employee-list')) return json(people);
      if (url.includes('/api/aud/history')) return json(history);
      return json(request({ status }));
    });
    open('/people/privacy/r1');
    await userEvent.click(await screen.findByRole('button', { name: 'Erase now' }));
    await userEvent.type(screen.getByRole('textbox'), 'PRV-2026-000007');
    await userEvent.click(within(screen.getByRole('alertdialog')).getByRole('button', { name: 'Erase now' }));
    await waitFor(() => expect(button('Erase now')).toBeNull());
    expect(screen.getByText('Done')).toBeTruthy();
  });

  it('says so when nothing may go any more', async () => {
    server({ preview: () => json(preview({ items: [item('contact', 'refused', { reason: 'privacy.refused.legal_hold' })] })) });
    open('/people/privacy/r1');
    await userEvent.click(await screen.findByRole('button', { name: 'Erase now' }));
    expect(screen.getByText(/Nothing of this may go today/)).toBeTruthy();
  });

  it('offers no completing where the server would refuse it', async () => {
    server({ preview: () => problem('errors.hrm.privacy.own_request', 403) });
    open('/people/privacy/r1');
    await screen.findByRole('heading', { name: 'Who did what' });
    await waitFor(() => expect(screen.queryByRole('status', { busy: true })).toBeNull());
    expect(button('Erase now')).toBeNull();
    cleanup();
    server({ r: { kind: 'access', plan: { subjects: [{ personId: 'p1', personNo: 'P-1', holdings: [{ category: 'contact', records: 2 }] }] } }, preview: () => json(preview({ hasUser: false })) });
    open('/people/privacy/r1');
    expect(await screen.findByText(/the person has no user/)).toBeTruthy();
    expect(button('Make the copy now')).toBeNull();
    cleanup();
    server();
    open('/people/privacy/r1', ['hrm.privacy_requests.read']);
    expect(await screen.findByText(/It is approved/)).toBeTruthy();
    expect(button('Erase now')).toBeNull();
    expect(posts()).toHaveLength(0); // a reader does not even ask for today's plan
  });

  it('tells who asked and who approved, and what was done and refused', async () => {
    server({ r: { status: 'completed', completedAt: '2026-12-22T05:00:00Z', outcome: { subjects: [{ personId: 'p1', done: [{ category: 'contact', deleted: 5, anonymised: 0 }], refused: [due[3]] }] } } });
    open('/people/privacy/r1');
    const steps = await screen.findAllByText(/Hira HR|Adil Approver/);
    expect(steps.map((s) => s.textContent?.replace(/[\u2066-\u2069]/g, ''))).toEqual([expect.stringContaining('Asked Hira HR'), expect.stringContaining('Approved Adil Approver')]);
    expect(within(screen.getByRole('table', { name: 'What was done' })).getAllByRole('row')[1]?.textContent).toContain('50'); // 5 erased, 0 made anonymous
    expect(screen.getByRole('heading', { name: 'Approved, but not possible on the day' })).toBeTruthy();
    expect(button('Erase now')).toBeNull();
    expect(document.title).not.toMatch(/PRV-|Sana|P-1/);
    expect(window.localStorage.length + window.sessionStorage.length).toBe(0);
  });

  const HALF = 'Gone so far, not finished';

  it('R-2886 says what is gone, what was under way and what is still to come of an erasure that stopped halfway, never that nothing was erased', async () => {
    const show = async (progress: unknown, o: Record<string, unknown> = {}) => {
      cleanup();
      server({ r: { outcome: { progress }, ...o } });
      open('/people/privacy/r1');
      const half = (await screen.findByRole('heading', { name: HALF })).closest('section') as HTMLElement;
      expect(screen.queryByText('Nothing was erased.')).toBeNull();
      expect(screen.queryByRole('heading', { name: 'What was done' })).toBeNull();
      expect(within(half).getByText(/cannot be brought back/)).toBeTruthy();
      return half;
    };
    const names = (text: string | null | undefined) => (text ?? '').replace(/[\u2066-\u2069]/g, '');

    // The step of the identity failed after the contacts had gone.
    const half = await show({ p1: { done: [{ category: 'contact', deleted: 5, anonymised: 0 }], interrupted: [], running: ['identity'] } });
    expect(within(within(half).getByRole('table', { name: HALF })).getAllByRole('row')).toHaveLength(2);
    const contact = within(half).getAllByRole('rowheader')[0]?.textContent ?? '';
    const [cut, rest] = [names(within(half).getByText(/Interrupted once/).textContent), names(within(half).getByText(/Still to come/).textContent)];
    expect(cut.split(';')).toHaveLength(1);
    expect(rest.split(';')).toHaveLength(1);
    expect(cut + rest).not.toContain(contact);

    // The process was lost before the first step reported back: nothing is counted, and every announced step is named.
    const lost = await show({ p1: { done: [], interrupted: [], running: ['contact', 'identity', 'account'] } });
    expect(within(lost).queryByRole('table')).toBeNull();
    expect(names(within(lost).getByText(/Interrupted once/).textContent).split(';')).toHaveLength(3);
    expect(within(lost).queryByText(/Still to come/)).toBeNull();

    // A run over several people: what is still to come for somebody is named.
    const two = { subjects: [{ personId: 'p1', personNo: 'P-1', items: due }, { personId: 'p2', personNo: 'P-2', items: due }] };
    const run = await show({ p1: { done: [{ category: 'contact', deleted: 1, anonymised: 0 }], interrupted: [], running: [] } }, { kind: 'retention', personId: null, plan: two });
    expect(names(within(run).getByText(/Still to come/).textContent).split(';')).toHaveLength(3);
  });

  it('R-2886 names an interrupted step in the finished record, also when nothing else was counted', async () => {
    const one = (done: unknown[]) => ({ status: 'completed', completedAt: '2026-12-22T05:00:00Z', outcome: { subjects: [{ personId: 'p1', done, interrupted: ['contact'], refused: [] }] } });
    server({ r: one([{ category: 'contact', deleted: 2, anonymised: 0 }]) });
    open('/people/privacy/r1');
    expect(await screen.findByRole('table', { name: 'What was done' })).toBeTruthy();
    expect(screen.getByText(/Interrupted once.*than was counted/)).toBeTruthy();
    cleanup();
    server({ r: one([]) });
    open('/people/privacy/r1');
    expect(await screen.findByText(/Interrupted once/)).toBeTruthy();
    expect(screen.queryByText('Nothing was erased.')).toBeNull();
  });

  it('lets the one who asked withdraw, and shows why it was sent back', async () => {
    server({ r: { status: 'submitted' }, trail: { request: { status: 'returned' }, history: [{ id: 'x', event: 'returned', details: { reason: 'Letter missing' } }] }, post: () => json({}) });
    open('/people/privacy/r1');
    expect(await screen.findByText('Letter missing')).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: 'Withdraw the request' }));
    await userEvent.type(screen.getByRole('textbox', { name: /Why do you withdraw/ }), 'New letter');
    await userEvent.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Withdraw the request' }));
    await waitFor(() => expect(posts()[0]).toMatchObject({ url: '/api/wf/instances/w1/withdraw', body: { reason: 'New letter' } }));
    cleanup();
    server({ r: { status: 'submitted', createdBy: 'u-other' } });
    open('/people/privacy/r1');
    await screen.findByText(/It waits for a second person/);
    expect(button('Withdraw the request')).toBeNull();
    expect(sent.some((c) => c.url.includes('/api/wf/'))).toBe(false);
  });

  it('adds up a retention run over its people', async () => {
    const one = (n: number) => ({ personId: `p${n}`, personNo: `P-${n}`, items: [item('contact', 'allowed', { records: n }), item('payroll', 'kept')] });
    server({ r: { kind: 'retention', personId: null, employmentId: null, plan: { subjects: [one(1), one(2), one(3)] } } });
    open('/people/privacy/r1');
    const row = within(await screen.findByRole('table', { name: 'The plan' })).getAllByRole('row');
    expect(row).toHaveLength(2);
    expect(within(row[1] as HTMLElement).getAllByRole('cell').map((c) => c.textContent).slice(0, 2)).toEqual(['3', '6']);
    expect(screen.getByRole('button', { name: 'Erase now' })).toBeTruthy(); // the number still has to be typed
    expect(posts()).toHaveLength(0);
    expect(screen.getByText(/The plan below is the one of the day this run was made/)).toBeTruthy(); // R-2816
  });

  it('BR-14 R-2811 tells nobody that there is a case: the copy, the approval card and the identity read the same with and without one', async () => {
    const copy = (holdings: unknown[]) => ({ kind: 'access', plan: { subjects: [{ personId: 'p1', personNo: 'P-1', holdings }] } });
    const contact = { category: 'contact', records: 2 };
    const card = <PrivacyApprovalCard documentType="hrm.privacy_request" documentId="r1" companyId={COMPANY} instanceId="w1" requesterUserId="u-other" />;
    const told: (string | null)[] = [];
    // Without a case, with one as the server answers today, and with the line but no number.
    for (const holdings of [[contact], [{ category: 'cases', records: 4 }, contact], [contact, { category: 'cases' }]]) {
      for (const element of [undefined, card]) {
        server({ r: copy(holdings) });
        open('/people/privacy/r1', HR, element);
        told.push((await screen.findByRole('table', { name: 'Where the data is kept' })).textContent);
        cleanup();
      }
    }
    expect(new Set(told).size).toBe(1);
    expect(told[0]).toContain('Confidential');

    // The whole line, marks and classes included, not only its words; a day over, a day to come and none (today's plan and the stored one).
    const lines: string[] = [];
    for (const retainUntil of ['2026-05-22', '2031-05-22', null]) for (const [reason, until] of [['privacy.refused.kept_records_retention', 'payroll'], ['privacy.refused.retention_not_set', 'time'], ['privacy.refused.case_open', 'cases'], ['privacy.refused.case_open', null], ['privacy.refused.retention_not_set', 'cases']]) {
      const items = [item('contact', 'allowed'), item('identity', 'refused', { action: 'anonymise', records: 1, reason, until, retainUntil, warnings: ['privacy.warning.retention_unvalidated'] }), item('cases', 'kept', { action: 'keep', records: until === 'cases' ? 2 : 0, reason: 'privacy.keep.cases' })];
      server({ r: { plan: { subjects: [{ personId: 'p1', personNo: 'P-1', items }] } } });
      open('/people/privacy/r1', HR, card);
      lines.push((await screen.findByRole('table', { name: 'The plan' })).innerHTML);
      cleanup();
      server({ preview: () => json(preview({ items })) });
      open('/people/privacy/r1');
      lines.push((await screen.findByRole('table', { name: 'What may go today' })).innerHTML.replace('What may go today', 'The plan'));
      cleanup();
      server({ r: { status: 'completed', outcome: { subjects: [{ personId: 'p1', done: [], refused: [items[1]] }] } } });
      open('/people/privacy/r1');
      await screen.findByRole('heading', { name: 'Approved, but not possible on the day' });
      expect(document.body.textContent).toContain('Records that must stay linked to the person are still kept');
      expect(document.body.textContent).not.toMatch(/employee-relations case that/);
      cleanup();
    }
    expect(new Set(lines).size).toBe(1);
    expect(lines[0]).toContain('Records that must stay linked to the person are still kept');
    expect(lines[0]).not.toMatch(/Kept until|2026|2031/);
  });

  it('shows the approver the plan and that approving is the last stop', async () => {
    server({ r: { status: 'submitted' } });
    open('/', HR, <PrivacyApprovalCard documentType="hrm.erasure_approval" documentId="r1" companyId={COMPANY} instanceId="w1" requesterUserId="u-other" />);
    expect(await screen.findByRole('table', { name: 'The plan' })).toBeTruthy();
    expect(await screen.findByText(/This is about: .*Sana Khan · E-1/)).toBeTruthy(); // R-2812
    expect(screen.getByText('An erasure cannot be undone.')).toBeTruthy();
    expect(screen.getByText(/carried out by itself in the next nightly run/)).toBeTruthy();
  });
});

describe('FR-HRM-EMP-19 S189b my data', () => {
  const own = (o: Record<string, unknown> = {}) => ({ id: 'r1', requestNo: 'PRV-1', receivedOn: '2026-12-20', status: 'completed', completedAt: '2026-12-21T05:00:00Z', expiresOn: '2027-01-20', files: [{ id: 'f1', kind: 'summary' }, { id: 'f2', kind: 'data' }], ...o });
  it('offers the two files of a copy, and a new request only while none is on its way', async () => {
    serve((method) => (method === 'GET' ? json({ items: [own()] }) : json({ id: 'r2' }, 201)));
    open('/me/data', ['hrm.privacy_requests.request_own']);
    expect(await screen.findByRole('button', { name: 'My data (file) PRV-1' })).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: 'Ask for my copy' }));
    await userEvent.type(screen.getByRole('textbox', { name: /Reason/ }), 'For my records');
    await userEvent.click(screen.getByRole('button', { name: 'Send for approval' }));
    await waitFor(() => expect(posts()[0]).toMatchObject({ url: '/api/hrm/me/data-export', body: { reason: 'For my records', language: 'en' } }));
    cleanup();
    serve(() => json({ items: [own({ status: 'submitted', files: [], expiresOn: null })] }));
    open('/me/data', ['hrm.privacy_requests.request_own']);
    expect(await screen.findByText(/HR is working on it/)).toBeTruthy();
    expect(button('Ask for my copy')).toBeNull();
  });
});
