// The employee-relations case screens (slice S1.72e; FR-HRM-ERL-01 to -03, BR-14, FR-XM-05, -32): who sees what (an unreadable case is the page of an address that does not exist,
// an auditor gives a purpose first, a party's own list opens nothing), the actions each reader is offered, what is sent, and that nothing is kept in the browser.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter, Route, Routes } from 'react-router';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { I18nRoot } from '@erp/i18n';
import { ToastProvider } from '@erp/ui';
import en from '@erp/i18n/messages/cases.en.json';
import ur from '@erp/i18n/messages/cases.ur.json';
import { CASE_KINDS, CASE_LEVELS, CASE_ROLES, CASE_STATUSES, OUTCOME_ACTIONS, RESOLUTION_KINDS } from '../../api/cases';
import { ShellValueProvider } from '../../shell/context';
import { NotFoundPage } from '../../pages/errors';
import { COMPANY, json, posts, problem, sent, serve, shell, show } from './leave-test-kit';
import CasePage from './case-page';
import CasesScreen from './cases';
import { useCaseFormat } from './cases-parts';
import CaseTypesScreen, { CaseTypeScreen } from './case-types';
import MyCasesScreen from './my-cases';

const ID = '00000000-0000-7000-8000-0000000000c1';
const ME = 'u-hr';
const names = (e: string) => ({ en: e, ur: e });
const stages = [
  { code: 'intake', name: names('Intake'), deadlineDays: 7, deadlineBasis: 'calendar', decision: false, appeal: false },
  { code: 'inquiry', name: names('Inquiry'), deadlineDays: null, deadlineBasis: null, decision: false, appeal: false },
  { code: 'appeal', name: names('Appeal stage'), deadlineDays: null, deadlineBasis: null, decision: false, appeal: true },
];
const detail = (o: Record<string, unknown> = {}) => ({
  id: ID, caseNo: 'CASE-2026-000007', companyId: COMPANY, type: { id: 't1', code: 'conduct', versionNo: 1, name: names('Conduct') }, kind: 'disciplinary', confidentiality: 'restricted', source: 'hr', status: 'open',
  stage: { code: 'intake', name: names('Intake'), enteredAt: '2026-12-01T05:00:00Z', dueAt: '2026-12-10T19:00:00Z', overdue: false }, stages, secondStep: false, openedAt: '2026-12-01T05:00:00Z',
  outcomes: [{ code: 'warning', name: names('Written warning'), action: 'warning' }, { code: 'cleared', name: names('Cleared'), action: null }],
  parties: [{ role: 'respondent', employmentId: 'e9', employeeNo: 'E-9', name: 'Rashid Khan', anonymised: false }], summary: 'Shouting in the store room.', appealStage: 'appeal', appealedAt: null, legalHold: null, purgedAt: null,
  templates: { intake: ['case_show_cause'] }, ownerUserId: ME, proposedOutcome: null, deciderUserId: null, secondDeciderUserId: null, outcome: null, decidedAt: null, closedAt: null, closeReason: null, notesCount: 1,
  myRoles: ['owner'], viewAs: 'member:owner', rowVersion: 4, ...o,
});
const member = (userId: string, name: string, role: string, o: Record<string, unknown> = {}) => ({ id: `m-${userId}-${role}`, userId, employmentId: 'x', employeeNo: 'E', name, role, addedAt: '2026-12-01T05:00:00Z', declaredAt: '2026-12-01T06:00:00Z', removedAt: null, removedReason: null, ...o });
const team = [member(ME, 'Hira HR', 'owner'), member('u-d', 'Danish Decider', 'decider'), member('u-w', 'Waqas Waiting', 'decider', { declaredAt: null })];
const note = (o: Record<string, unknown> = {}) => ({ id: 'n1', seq: 1, kind: 'note', capturedAt: '2026-12-02T05:00:00Z', authorUserId: ME, correctsNoteId: null, text: 'Spoke with two witnesses.', purged: false, fileIds: [], hash: 'ab', ...o });

interface Served { c?: Record<string, unknown>; notes?: unknown[]; actions?: unknown[]; exports?: unknown[]; get?: (url: string) => Response | undefined }
function serveCase(o: Served = {}) {
  serve((method, url) => {
    const own = o.get?.(url);
    if (own) return own;
    if (url.startsWith('/api/doc/attachments')) return json([]);
    if (method === 'POST') return json({ id: 'x', note: { id: 'n2' }, document: null, documentError: null, legalHold: true, releasePending: false }, 201);
    if (url.includes('/members')) return json({ items: team });
    if (url.includes('/notes')) return json({ items: o.notes ?? [note()] });
    if (url.includes('/actions')) return json({ items: o.actions ?? [] });
    if (url.includes('/exports')) return json({ items: o.exports ?? [] });
    if (url.includes('/stage-log')) return json({ items: [] });
    return json(detail(o.c));
  });
}

function open(permissions: string[] = [], writable = true) {
  render(
    <MemoryRouter initialEntries={[`/cases/${ID}`]}><I18nRoot locale="en"><ToastProvider>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}><ShellValueProvider value={shell(permissions, writable)}>
        <Routes><Route path="/cases/:id" element={<CasePage />} /></Routes>
      </ShellValueProvider></QueryClientProvider>
    </ToastProvider></I18nRoot></MemoryRouter>);
}
const button = (name: string | RegExp) => screen.queryByRole('button', { name });
const tab = async (name: string) => userEvent.click(await screen.findByRole('tab', { name }));

afterEach(() => { cleanup(); vi.unstubAllGlobals(); document.title = ''; });

describe('FR-HRM-ERL-01 R-3268 finding people for a case without the right to read employee records', () => {
  const found = [{ employmentId: 'e9', userId: null, employeeNo: 'E-9', name: 'Rashid Khan', current: true }];
  const answer = (url: string) => (url.startsWith('/api/hrm/case-people') ? json({ items: url.includes('team=true') ? [{ ...found[0], userId: 'u9' }] : found })
    : url.startsWith('/api/hrm/employee-list') || url.startsWith('/api/iam/people-lookup') ? problem('errors.access.forbidden', 403) : !url.includes('case-types') ? json({ total: 0, items: [] }) : json({ items: [{ id: 't1', companyId: COMPANY, code: 'c', name: names('Conduct'), kind: 'grievance', confidentiality: 'restricted' }] }));

  it('the parties and the owner are found by whoever may open cases', async () => {
    serve((_m, url) => answer(url));
    show(<CasesScreen />, shell(['hrm.cases.create']));
    await userEvent.click(await screen.findByRole('button', { name: 'Open a case' }));
    await userEvent.type(screen.getByRole('combobox', { name: /Respondent/ }), 'rash');
    expect(await screen.findByRole('option', { name: /Rashid Khan/ })).toBeTruthy();
    await userEvent.keyboard('{Escape}');
    expect(sent.some((c) => c.url.startsWith('/api/hrm/employee-list'))).toBe(false);
  });

  it('whoever raises a matter finds a colleague in the staff directory', async () => {
    serve((_m, url) => (url.startsWith('/api/hrm/directory') ? json({ enabled: true, people: [{ employmentId: 'e7', employeeNo: null, name: 'Bilal Ahmed', title: 'Engineer' }] })
      : url.startsWith('/api/hrm/me/profile/summary') ? json({ job: null }) : url.startsWith('/api/hrm/me/') ? json({ items: [{ id: 'e1', companyId: COMPANY, employeeNo: 'E-1' }] }) : answer(url)));
    show(<MyCasesScreen />, shell(['hrm.cases.raise', 'hrm.directory.read']));
    await userEvent.click(await screen.findByRole('button', { name: /^Raise/ }));
    await userEvent.click(await screen.findByRole('button', { name: /Kind of/ }));
    await userEvent.click(await screen.findByRole('option', { name: 'Conduct' }));
    await userEvent.click(screen.getByRole('radio', { name: /else/ }));
    await userEvent.type(await screen.findByRole('combobox'), 'bil');
    expect(await screen.findByRole('option', { name: /Bilal Ahmed/ })).toBeTruthy();
  });
});

describe('BR-14 S172e who reads a case', () => {
  it('answers an unreadable case with the very page of an address that does not exist', async () => {
    serveCase({ get: () => problem('errors.data.not_found', 404) });
    open(['hrm.cases.create', 'hrm.cases.audit']);
    await screen.findByRole('heading', { level: 1, name: 'Page not found' });
    const shown = document.body.textContent;
    cleanup();
    render(<MemoryRouter><I18nRoot locale="en"><NotFoundPage /></I18nRoot></MemoryRouter>);
    expect(shown).toBe(document.body.textContent);
    expect(sent).toHaveLength(1); // nothing more is asked about it
  });

  it('asks a designated auditor why before anything is shown, and sends the purpose with every part', async () => {
    serveCase({ c: { myRoles: [], viewAs: 'auditor' }, get: (url) => (url.includes('purpose=') || url.includes('attachments') ? undefined : problem('errors.hrm.case.purpose_required', 400)) });
    open(['hrm.cases.audit']);
    expect(await screen.findByRole('heading', { name: 'Why are you looking?' })).toBeTruthy();
    expect(screen.queryByText(/CASE-2026/)).toBeNull();
    await userEvent.type(screen.getByRole('textbox', { name: /Purpose/ }), 'Yearly audit');
    await userEvent.click(screen.getByRole('button', { name: 'Continue' }));
    expect(await screen.findByText('Shouting in the store room.')).toBeTruthy();
    await screen.findByText('Spoke with two witnesses.');
    for (const c of sent.slice(1).filter((x) => x.url.startsWith('/api/hrm/cases'))) expect(c.url).toContain('purpose=Yearly%20audit');
    expect(button('Add a note')).toBeNull();
    expect(button('Propose a decision')).toBeNull();
    expect(screen.getByRole('tab', { name: 'Safekeeping and export' })).toBeTruthy();
  });

  it('lets a line manager read and nothing more', async () => {
    serveCase({ c: { myRoles: [], viewAs: 'line_manager', confidentiality: 'standard' } });
    open();
    expect(await screen.findByText(/as the line manager of the person who raised it/)).toBeTruthy();
    await screen.findByText('Spoke with two witnesses.');
    for (const name of ['Add a note', 'Change the stage', 'Correct No. 1']) expect(button(name)).toBeNull();
    expect(screen.queryByRole('tab', { name: 'Safekeeping and export' })).toBeNull();
  });

  it('never names the case in the title the browser remembers, and keeps nothing in its storage', async () => {
    serveCase();
    open();
    await screen.findByText('Shouting in the store room.');
    expect(document.title).not.toContain('CASE-2026');
    expect(document.title).toContain('Case');
    expect(window.localStorage.length + window.sessionStorage.length).toBe(0);
  });
});

describe('FR-HRM-ERL-01 S172e working on a case', () => {
  it('adds a note and corrects one by an addendum that names it', async () => {
    serveCase();
    open();
    await screen.findByText('Spoke with two witnesses.');
    await userEvent.click(screen.getByRole('button', { name: 'Correct No. 1' }));
    await userEvent.type(await screen.findByRole('textbox', { name: /Text/ }), 'It was three witnesses.');
    await userEvent.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(posts()).toHaveLength(1));
    expect(posts()[0]).toMatchObject({ url: `/api/hrm/cases/${ID}/notes`, body: { kind: 'addendum', text: 'It was three witnesses.', correctsNoteId: 'n1', fileIds: [] } });
  });

  it('shows the facts of the records, and an anonymous entry by its day only', async () => {
    serveCase({
      c: { source: 'anonymous', parties: [] },
      notes: [note({ kind: 'reply', authorUserId: null, capturedAt: '2026-12-03T00:00:00Z', text: JSON.stringify({ from: 'reporter', text: 'It happened again.' }) }),
        note({ id: 'n2', seq: 2, kind: 'decision', text: JSON.stringify({ result: 'rejected', outcome: 'warning', comment: 'Too thin.', deciders: ['u-d'] }) })],
    });
    open();
    expect(await screen.findByText('It happened again.')).toBeTruthy();
    const [first, second] = within(screen.getByRole('list', { name: 'Notes' })).getAllByRole('listitem');
    expect(first!.textContent).toContain('Anonymous reporter');
    expect(first!.textContent).not.toMatch(/\d:\d\d/); // the time is not kept, so none is shown
    expect(second!.textContent).toContain('Refused');
    expect(second!.textContent).toContain('Danish Decider');
    expect(within(second!).queryByRole('button', { name: /Make a document/ })).toBeNull(); // a refused decision never prints
    expect(button('Write to the reporter')).toBeTruthy();
    expect(button('Issue a notice')).toBeNull(); // nobody to send it to
  });

  it('N2 names the UTC day of an anonymous entry wherever the company is, and the company’s own day otherwise', () => {
    let days: string[] = [];
    function Days() { const f = useCaseFormat(); days = [f.entered('2026-12-03T00:00:00Z'), f.entered('2026-12-03T00:00:00.0000000+00:00'), f.entered('2026-12-03T01:00:00Z')]; return null; }
    render(<I18nRoot locale="en" timeZone="America/New_York"><Days /></I18nRoot>);
    expect(days).toEqual(['3 December 2026', '3 December 2026', '2 December 2026']);
  });

  it('M2 stays open whatever a note says, and writes none of it to the console', async () => {
    const said = ['error', 'warn', 'log'].map((m) => vi.spyOn(console, m as 'error').mockImplementation(() => undefined));
    const words = '{"legalHold":"secret words of the case","reason":"x"}';
    serveCase({ notes: [note({ text: words }), note({ id: 'n2', seq: 2, text: 'An ordinary note.' })] });
    open();
    expect(await screen.findByText(words)).toBeTruthy();
    expect(screen.getByText('An ordinary note.')).toBeTruthy();
    expect(JSON.stringify(said.flatMap((s) => s.mock.calls.map(String)))).not.toContain('secret words');
    said.forEach((s) => s.mockRestore());
  });

  it('proposes a decision only to a decider who declared no conflict', async () => {
    serveCase();
    open();
    await userEvent.click(await screen.findByRole('button', { name: 'Propose a decision' }));
    const dialog = await screen.findByRole('dialog');
    await userEvent.click(within(dialog).getByRole('button', { name: /Outcome/ }));
    await userEvent.click(await screen.findByRole('option', { name: 'Written warning' }));
    expect(await within(dialog).findByText(/proposes: Warning\. Nothing is done by itself/)).toBeTruthy();
    await userEvent.click(within(dialog).getByRole('button', { name: /Decider/ }));
    expect((await screen.findAllByRole('option')).map((x) => x.textContent)).toEqual(['Danish Decider']);
    await userEvent.click(screen.getByRole('option', { name: 'Danish Decider' }));
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Reasons/ }), 'Two witnesses agree.');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Send to the decider' }));
    await waitFor(() => expect(posts()).toHaveLength(1));
    expect(posts()[0]!.body).toEqual({ outcome: 'warning', reasons: 'Two witnesses agree.', deciderUserId: 'u-d', rowVersion: 4 });
  });

  it('asks for a reason only when a stage is skipped', async () => {
    serveCase();
    open();
    await userEvent.click(await screen.findByRole('button', { name: 'Change the stage' }));
    const dialog = await screen.findByRole('dialog');
    expect((within(dialog).getByRole('button', { name: 'Move' }) as HTMLButtonElement).disabled).toBe(false);
    await userEvent.click(within(dialog).getByRole('button', { name: /Move to/ }));
    await userEvent.click(await screen.findByRole('option', { name: 'Appeal stage' }));
    expect((within(dialog).getByRole('button', { name: 'Move' }) as HTMLButtonElement).disabled).toBe(true);
  });

  it('offers a closed case corrections only, and nothing at all in read-only', async () => {
    serveCase({ c: { status: 'closed', closedAt: '2026-12-05T05:00:00Z' } });
    open();
    await screen.findByText('Spoke with two witnesses.');
    for (const name of ['Add a note', 'Close the case', 'Propose a decision']) expect(button(name)).toBeNull();
    expect(button('Correct No. 1')).toBeTruthy();
    cleanup();
    serveCase();
    open([], false);
    await screen.findByText('Spoke with two witnesses.');
    expect((button('Add a note') as HTMLButtonElement).disabled).toBe(true);
    expect(button('Correct No. 1')).toBeNull();
  });

  it('keeps the words and says why when the server refuses', async () => {
    serve((method, url) => (method === 'POST' ? problem('errors.hrm.case.not_open', 400) : url.includes('/members') ? json({ items: team }) : url.includes('/notes') ? json({ items: [] }) : url.includes('attachments') ? json([]) : json(detail())));
    open();
    await userEvent.click(await screen.findByRole('button', { name: 'Add a note' }));
    await userEvent.type(await screen.findByRole('textbox', { name: /Text/ }), 'Late note');
    await userEvent.click(screen.getByRole('button', { name: 'Save' }));
    expect(await screen.findByText(/no longer open for this change/)).toBeTruthy();
    expect((screen.getByRole('textbox', { name: /Text/ }) as HTMLTextAreaElement).value).toBe('Late note');
  });
});

describe('FR-XM-32 S172e two people for the hold and the export', () => {
  const release = (by: string) => ({ at: '2026-12-01T05:00:00Z', by: ME, reason: 'Court', release: { at: '2026-12-04T05:00:00Z', by, reason: 'Over' } });
  it('never offers the person who asked to lift the hold or to decide their own export', async () => {
    serveCase({ c: { legalHold: release(ME) }, exports: [{ id: 'x1', requestedBy: ME, requestedAt: '2026-12-04T05:00:00Z', reason: 'Court order', status: 'awaiting_approval', decidedBy: null, decidedAt: null, decisionNote: null, expiresAt: null, rowCount: null, fileId: null, mine: true }] });
    open();
    await tab('Safekeeping and export');
    expect(await screen.findByText('Court order')).toBeTruthy();
    expect(button('Lift the hold')).toBeNull();
    expect(button('Keep the hold')).toBeTruthy();
    expect(button('Approve the export')).toBeNull();
    expect(screen.getByText('Waiting for another person to decide.')).toBeTruthy();
  });

  it('lets another owner decide both', async () => {
    serveCase({ c: { legalHold: release('u-other') }, exports: [{ id: 'x1', requestedBy: 'u-other', requestedAt: '2026-12-04T05:00:00Z', reason: 'Court order', status: 'awaiting_approval', decidedBy: null, decidedAt: null, decisionNote: null, expiresAt: null, rowCount: null, fileId: null, mine: false }] });
    open();
    await tab('Safekeeping and export');
    await userEvent.click(await screen.findByRole('button', { name: 'Approve the export' }));
    await userEvent.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Approve the export' }));
    await waitFor(() => expect(posts()).toHaveLength(1));
    expect(posts()[0]).toMatchObject({ url: `/api/hrm/cases/${ID}/exports/x1/decide`, body: { approve: true } });
    expect(button('Lift the hold')).toBeTruthy();
  });
});

describe('FR-HRM-ERL-01 S172e the lists', () => {
  it('opens a case only after the declaration, with the parties shown first', async () => {
    serve((method, url) => (method === 'POST' ? json({}) : url.includes('case-invitations')
      ? json({ items: [{ caseId: ID, caseNo: 'CASE-1', type: { id: 't', name: names('Conduct') }, kind: 'grievance', confidentiality: 'sensitive', roles: ['committee'], parties: detail().parties }] }) : json({ total: 0, items: [] })));
    show(<CasesScreen />, shell([]));
    expect(await screen.findByText(/Rashid Khan/)).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: 'I have no conflict of interest' }));
    await waitFor(() => expect(posts()[0]).toMatchObject({ url: `/api/hrm/cases/${ID}/declaration`, body: { noConflict: true } }));
    expect(button('Open a case')).toBeNull();
    expect(screen.queryByRole('tab', { name: 'As auditor' })).toBeNull();
  });

  it('shows a person what they raised without opening it, and warns when their manager could read it', async () => {
    serve((method, url) => {
      if (method === 'POST') return json({ id: 'r2', caseNo: 'CASE-9' }, 201);
      if (url.includes('/raisable')) return json({ items: [{ id: 't1', companyId: COMPANY, code: 'g', name: names('Grievance'), kind: 'grievance', lineManagerSees: true }] });
      if (url.includes('/me/employments')) return json({ items: [{ id: 'e1', employeeNo: 'E-1', companyId: COMPANY, status: 'active', isPrimary: true }] });
      if (url.includes('/profile/summary')) return json({ job: { manager: { employmentId: 'e-boss', employeeNo: 'E-2', name: 'Bano Boss' } } });
      return json({ items: [{ id: 'r1', caseNo: 'CASE-8', type: { id: 't1', code: 'g', name: names('Grievance') }, kind: 'grievance', status: 'open', stage: { code: 'intake', name: names('Intake') }, openedAt: '2026-12-01T05:00:00Z', closedAt: null }] });
    });
    show(<MyCasesScreen />, shell(['hrm.cases.raise']));
    expect(await screen.findByText('CASE-8')).toBeTruthy();
    expect(screen.getAllByRole('link').map((a) => a.getAttribute('href'))).toEqual(['/cases']);
    await userEvent.click(screen.getByRole('button', { name: 'Raise a grievance' }));
    const dialog = await screen.findByRole('dialog');
    await userEvent.click(await within(dialog).findByRole('button', { name: /Kind of case/ }));
    await userEvent.click(await screen.findByRole('option', { name: 'Grievance' }));
    await userEvent.click(within(dialog).getByRole('radio', { name: 'Nobody in particular' }));
    expect(within(dialog).getByText('Your line manager can read this kind of matter')).toBeTruthy();
    await userEvent.click(await within(dialog).findByRole('radio', { name: 'My line manager, Bano Boss' }));
    expect(within(dialog).queryByText('Your line manager can read this kind of matter')).toBeNull();
    await userEvent.type(within(dialog).getByRole('textbox', { name: /What happened/ }), 'Shouted at me');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Send' }));
    await waitFor(() => expect(posts()).toHaveLength(1));
    expect(posts()[0]!.body).toEqual({ typeId: 't1', summary: 'Shouted at me', employmentId: 'e1', respondentEmploymentId: 'e-boss' });
  });

  it('X2 names somebody of HR as the person it is about, and sends nothing before the person is chosen', async () => {
    serve((method, url) => {
      if (method === 'POST') return json({ id: 'r2', caseNo: 'CASE-9' }, 201);
      if (url.includes('/raisable')) return json({ items: [{ id: 't1', companyId: COMPANY, code: 'g', name: names('Grievance'), kind: 'grievance', lineManagerSees: false }] });
      if (url.includes('/me/employments')) return json({ items: [{ id: 'e1', employeeNo: 'E-1', companyId: COMPANY, status: 'active', isPrimary: true }] });
      if (url.includes('/my/cases/hr-people')) return json({ items: [{ employmentId: 'e-hr', employeeNo: 'E-5', name: 'Hina Raza' }] });
      return json({ items: [] });
    });
    show(<MyCasesScreen />, shell(['hrm.cases.raise']));
    await userEvent.click(await screen.findByRole('button', { name: 'Raise a grievance' }));
    const dialog = await screen.findByRole('dialog');
    await userEvent.click(await within(dialog).findByRole('button', { name: /Kind of case/ }));
    await userEvent.click(await screen.findByRole('option', { name: 'Grievance' }));
    await userEvent.type(within(dialog).getByRole('textbox', { name: /What happened/ }), 'My file was read aloud');
    await userEvent.click(within(dialog).getByRole('radio', { name: /Somebody in HR/ }));
    expect((within(dialog).getByRole('button', { name: 'Send' }) as HTMLButtonElement).disabled).toBe(true);
    expect(await within(dialog).findByText(/Your choice is confidential/)).toBeTruthy();
    await userEvent.click(within(dialog).getByRole('button', { name: /Who in HR/ }));
    await userEvent.click(await screen.findByRole('option', { name: /Hina Raza/ }));
    await userEvent.click(within(dialog).getByRole('button', { name: 'Send' }));
    await waitFor(() => expect(posts()).toHaveLength(1));
    expect(posts()[0]!.body).toEqual({ typeId: 't1', summary: 'My file was read aloud', employmentId: 'e1', respondentEmploymentId: 'e-hr' });
  });

  it('L3 never sends a grievance about the manager without the manager, and says when nobody is kept out', async () => {
    const other = '00000000-0000-7000-8000-0000000000b2';
    serve((method, url) => {
      if (method === 'POST') return json({ id: 'r2', caseNo: 'CASE-9' }, 201);
      if (url.includes('/raisable')) return json({ items: [{ id: 't1', companyId: COMPANY, code: 'g', name: names('Grievance'), kind: 'grievance', lineManagerSees: true }, { id: 't2', companyId: other, code: 'h', name: names('Second company'), kind: 'grievance', lineManagerSees: true }] });
      if (url.includes('/me/employments')) return json({ items: [{ id: 'e1', employeeNo: 'E-1', companyId: COMPANY, status: 'active', isPrimary: true }, { id: 'e2', employeeNo: 'E-9', companyId: other, status: 'active', isPrimary: false }] });
      if (url.includes('/profile/summary')) return json({ job: { manager: url.includes('=e1') ? { employmentId: 'e-boss', employeeNo: 'E-2', name: 'Bano Boss' } : null } });
      return json({ items: [] });
    });
    show(<MyCasesScreen />, shell(['hrm.cases.raise']));
    await userEvent.click(await screen.findByRole('button', { name: 'Raise a grievance' }));
    const dialog = await screen.findByRole('dialog');
    const choose = async (kind: string) => { await userEvent.click(await within(dialog).findByRole('button', { name: /Kind of case/ })); await userEvent.click(await screen.findByRole('option', { name: kind })); };
    const send = () => within(dialog).getByRole('button', { name: 'Send' }) as HTMLButtonElement;
    await choose('Grievance');
    await userEvent.type(within(dialog).getByRole('textbox', { name: /What happened/ }), 'Shouted at me');
    await userEvent.click(await within(dialog).findByRole('radio', { name: 'My line manager, Bano Boss' }));
    expect(send().disabled).toBe(false);
    await choose('Second company'); // the employment there has no manager: the choice is asked again
    await waitFor(() => expect(within(dialog).queryByRole('radio', { name: /My line manager/ })).toBeNull());
    expect(send().disabled).toBe(true);
    await userEvent.click(within(dialog).getByRole('radio', { name: 'Someone else' }));
    expect(within(dialog).getByText(/nobody is kept out of the case/)).toBeTruthy();
    expect(posts()).toHaveLength(0);
  });
});

describe('FR-HRM-ERL-02 S172e the kinds of case', () => {
  const type = {
    id: 't1', companyId: COMPANY, code: 'conduct', versionNo: 2, name: names('Conduct'), kind: 'disciplinary', confidentiality: 'restricted', stages, outcomes: detail().outcomes,
    routing: { intake: ['u1'], committee: [], lineManagerSees: false, secondStep: false }, templates: {}, employeeMayRaise: false, anonymousAllowed: false, status: 'active', rowVersion: 5,
    people: [{ userId: 'u1', employeeNo: 'E-1', name: 'Imran Intake', available: false }],
  };
  it('lists the kinds, and tells a person without the right plainly', async () => {
    serve(() => json({ items: [type] }));
    show(<CaseTypesScreen />, shell(['hrm.case_types.manage']));
    expect((await screen.findByRole('link', { name: 'Conduct' })).getAttribute('href')).toBe('/people/case-types/t1');
    cleanup();
    serve(() => problem('errors.access.denied', 403));
    show(<CaseTypesScreen />, shell([]));
    expect(await screen.findByText('You do not have access to this.')).toBeTruthy();
  });

  it('saves a change as a new version of the same stages, and says when a second person must approve it', async () => {
    serve((method) => (method === 'POST' ? json({ held: true, requestId: 'r' }, 202) : json(type)));
    render(
      <MemoryRouter initialEntries={['/people/case-types/t1']}><I18nRoot locale="en"><ToastProvider>
        <QueryClientProvider client={new QueryClient()}><ShellValueProvider value={shell(['hrm.case_types.manage'])}>
          <Routes><Route path="/people/case-types/:id" element={<CaseTypeScreen />} /><Route path="*" element={<span />} /></Routes>
        </ShellValueProvider></QueryClientProvider>
      </ToastProvider></I18nRoot></MemoryRouter>);
    expect(await screen.findByText('Imran Intake · E-1')).toBeTruthy();
    expect(screen.getByText('No current employment or sign-in')).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: 'Save as a new version' }));
    await userEvent.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Save as a new version' }));
    expect(await screen.findByText(/Sent for approval/)).toBeTruthy();
    expect(posts()[0]).toMatchObject({ url: '/api/hrm/case-types/t1/versions', body: { rowVersion: 5, stages, routing: type.routing } });
  });
});

describe('the texts of the case screens', () => {
  it('has the same keys and placeholders in English and Urdu, and one for every code the server sends', () => {
    expect(Object.keys(ur).sort()).toEqual(Object.keys(en).sort());
    const holes = (s: string) => (s.match(/\{[a-z]+/gi) ?? []).sort().join();
    for (const k of Object.keys(en) as (keyof typeof en)[]) expect(holes(ur[k]), k).toBe(holes(en[k]));
    const need = [
      ...CASE_KINDS.map((k) => `cas.kind.${k}`), ...CASE_LEVELS.flatMap((l) => [`cas.level.${l}`, `cas.level.${l}.help`]), ...CASE_STATUSES.map((s) => `cas.status.${s}`),
      ...CASE_ROLES.flatMap((r) => [`cas.role.${r}`, `cas.role.${r}.help`]), ...OUTCOME_ACTIONS.map((a) => `cas.action.${a}`), ...RESOLUTION_KINDS.map((k) => `cas.resolution.${k}`),
      ...['proposed', 'started', 'dismissed', 'superseded'].map((s) => `cas.action.status.${s}`), ...['note', 'proposal', 'decision', 'addendum', 'notice', 'reply', 'hearing', 'appeal'].map((k) => `cas.note.kind.${k}`),
      ...['set', 'release_requested', 'release_withdrawn', 'lifted'].map((s) => `cas.hold.step.${s}`), ...['set', 'ask', 'lift', 'keep'].flatMap((s) => [`cas.hold.${s}`, `cas.hold.${s}.body`]),
      ...['approved', 'rejected', 'returned', 'cancelled'].map((s) => `cas.result.${s}`), ...['awaiting_approval', 'approved', 'refused'].map((s) => `cas.export.status.${s}`),
      ...['row_changed', 'link_broken', 'number_gap', 'head_mismatch', 'head_unsealed'].map((s) => `cas.verify.${s}`), ...['clean', 'uploading', 'infected', 'quarantined', 'other'].map((s) => `cas.files.scan.${s}`),
      ...['stage', 'decision', 'appeal', 'withdraw', 'close'].map((s) => `cas.step.${s}`), ...['withdraw', 'close'].flatMap((s) => [`cas.${s}.body`, `cas.${s}.done`]), ...['notice', 'reply', 'hearing'].map((k) => `cas.record.body.${k}`),
      ...['note', 'notice', 'reply', 'hearing', 'reporter'].map((k) => `cas.note.add.${k}`), ...['member', 'manager', 'auditor'].flatMap((v) => [`cas.tab.${v}`, `cas.tab.${v}.help`, `cas.empty.${v}`]),
      ...['complainant', 'respondent', 'reporter'].map((p) => `cas.party.${p}`), ...['code', 'name', 'kind', 'confidentiality', 'stages', 'outcomes', 'templates', 'deadline', 'appeal'].map((p) => `cty.problem.${p}`),
    ];
    expect(need.filter((k) => !(k in en))).toEqual([]);
  });
});
