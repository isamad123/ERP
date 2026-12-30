// The separation screens of S1.25b (FR-HRM-ONB-03, -06, -12, -13, -14, FR-XM-29, FR-XM-32): the employee's Resign page (form, status, withdraw, resign again), HR's list, detail with the clearance, the exit data,
// the withdrawal of an accepted separation and the letters, the alumni list, the probation reviews with their proposal, the denied and error states, an Urdu render, the model and the texts.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter, Route, Routes } from 'react-router';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { I18nRoot, loadLocale } from '@erp/i18n';
import { ToastProvider } from '@erp/ui';
import en from '@erp/i18n/messages/separations.en.json';
import ur from '@erp/i18n/messages/separations.ur.json';
import { ShellValueProvider } from '../../shell/context';
import { json, problem, sent, serve, shell, show } from './leave-test-kit';
import ResignScreen from './resign';
import SeparationsScreen from './separations';
import AlumniScreen from './alumni';
import REVIEWS from '../../../../../../tests/WebAnswers/probation-reviews.json';
import SIGN_IN from '../../../../../../tests/WebAnswers/leaver-sign-in.json';
import ProbationsScreen from './probations';
import ProbationApprovalCard from './probations-approval-card';
import { checkProposal, checkRecord, groupItems, itemTitle, probationQuery, canAskReverse, pagesOf } from './separations-model';
import type { OpenItem } from '../../api/separations';

const separation = (o: Record<string, unknown> = {}) => ({
  id: 's1', companyId: 'co1', employmentId: 'e1', employeeNo: 'E-1', employeeName: 'Ayesha Khan', kind: 'resignation', status: 'submitted', submittedOn: '2026-12-01', noticePeriodDays: 30, requestedLastDay: '2026-12-15',
  lastWorkingDay: '2026-12-31', noticeShortfallDays: 16, shortfallWaivedReason: null, exitReasonCode: null, isRehireEligible: null, rehireNote: null, reasonNote: null, workflowInstanceId: 'wf1', acceptedAt: null, completedAt: null,
  mine: true, reversePending: false, rowVersion: 4, ...o,
});
const probation = (o: Record<string, unknown> = {}) => ({
  id: 'p1', companyId: 'co1', employmentId: 'e1', employeeNo: 'E-1', employeeName: 'Bilal Ahmed', startDate: '2026-06-01', endDate: '2026-12-01', extendedTo: null, due: '2026-12-01', status: 'in_progress', decisionDate: null,
  proposedOutcome: null, proposedExtensionTo: null, proposalComments: null, proposedAt: null, workflowInstanceId: null, waiting: false, rowVersion: 7, ...o,
});
const item = (o: Partial<OpenItem> = {}): OpenItem => ({ source: 'clearance', key: 'k1', titleKey: 'hrm.separation.open.clearance_item', title: { en: 'Return the laptop', ur: 'لیپ ٹاپ واپس کریں' }, detail: 'IT-1', link: '/people/onboarding', blocking: true, dueDate: '2026-12-20', ...o });
const catalogue = { kinds: ['resignation', 'termination', 'end_of_contract', 'retirement', 'death', 'absconding', 'other'], exitReasons: [{ code: 'better_offer', label: { en: 'Better offer', ur: 'بہتر پیشکش' } }, { code: 'relocation', label: { en: 'Relocation' } }] };

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

const typeDate = async (label: RegExp, value: string) => {
  const group = screen.getAllByRole('group', { name: label })[0] as HTMLElement;
  const [month, day, year] = within(group).getAllByRole('spinbutton') as HTMLElement[];
  await userEvent.type(month!, value.slice(0, 2));
  await userEvent.type(day!, value.slice(2, 4));
  await userEvent.type(year!, value.slice(4));
};

describe('FR-HRM-ONB-14 Resign: the employee\'s own page', () => {
  const SUBMIT = ['hrm.separations.submit'];
  const rig = (state: { mine: unknown }, post?: Response) => serve((method, url) => {
    if (url.endsWith('/api/hrm/separation-catalogue')) return json(catalogue);
    if (url.endsWith('/api/hrm/my/separation')) return json({ separation: state.mine });
    if (url.endsWith('/api/hrm/separations') && method === 'POST') { if (post) return post; state.mine = separation(); return json(state.mine, 202); }
    if (url.includes('/api/wf/instances/') && url.endsWith('/withdraw')) { state.mine = separation({ status: 'withdrawn' }); return json({}); }
    return json({});
  });

  it('FR-HRM-ONB-03 shows the form with the notice explained, sends the day, reason and note, then the status page with the days short of the notice', async () => {
    rig({ mine: null });
    show(<ResignScreen />, shell(SUBMIT));
    expect(await screen.findByText(/Your notice period is set by your company's policy/)).toBeTruthy();
    await typeDate(/^Last working day you ask for/, '12152026');
    await userEvent.click(screen.getByRole('button', { name: /Reason for leaving/ }));
    await userEvent.click(await screen.findByRole('option', { name: 'Better offer' }));
    await userEvent.type(screen.getByRole('textbox', { name: /Note for HR/ }), 'Moving cities');
    await userEvent.click(screen.getByRole('button', { name: 'Submit my resignation' }));
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'POST' && c.url.endsWith('/api/hrm/separations'))).toBe(true));
    expect(sent.find((c) => c.method === 'POST')!.body).toEqual({ requestedLastDay: '2026-12-15', exitReasonCode: 'better_offer', note: 'Moving cities' });
    expect(await screen.findByText('You asked to leave 16 days before your notice ends.')).toBeTruthy();
    expect(screen.getByText('Your resignation waits for acceptance.')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Submit my resignation' })).toBeNull();
  });

  it('FR-HRM-ONB-14 shows each status in words, withdrawable only while it waits and with no form unless it was rejected or withdrawn', async () => {
    const cases: [string, string, boolean, boolean][] = [
      ['submitted', 'Your resignation waits for acceptance.', true, false], ['accepted', 'Your resignation was accepted. You are on notice.', false, false],
      ['rejected', 'Your resignation was not accepted.', false, true], ['withdrawn', 'You withdrew your resignation.', false, true], ['completed', 'Your employment has ended.', false, false],
    ];
    for (const [status, words, withdraw, form] of cases) {
      rig({ mine: separation({ status, noticeShortfallDays: 0 }) });
      show(<ResignScreen />, shell(SUBMIT));
      expect(await screen.findByText(words), status).toBeTruthy();
      expect(!!screen.queryByRole('button', { name: 'Withdraw my resignation' }), `${status} withdraw`).toBe(withdraw);
      expect(!!screen.queryByRole('button', { name: 'Submit my resignation' }), `${status} form`).toBe(form);
      expect(screen.queryByText(/You asked to leave/)).toBeNull();
      cleanup();
    }
  });

  it('R-1748 never calls an accepted exit the company recorded a resignation, and shows no reason or note the server left out', async () => {
    rig({ mine: separation({ kind: 'termination', status: 'accepted', noticeShortfallDays: null }) });
    show(<ResignScreen />, shell(SUBMIT));
    expect(await screen.findByText('The company has recorded your leaving. You are on notice.')).toBeTruthy();
    expect(screen.getByRole('heading', { name: 'Your leaving' })).toBeTruthy();
    expect(screen.queryByText(/Your resignation/)).toBeNull();
    expect(screen.queryByText('Exit reason')).toBeNull();
    expect(screen.queryByRole('button', { name: 'Submit my resignation' })).toBeNull();
  });

  it('FR-HRM-ONB-14 withdraws a waiting resignation through the kernel endpoint, only with a reason, and then offers the form again', async () => {
    rig({ mine: separation() });
    show(<ResignScreen />, shell(SUBMIT));
    await userEvent.click(await screen.findByRole('button', { name: 'Withdraw my resignation' }));
    const confirm = await screen.findByRole('button', { name: 'Withdraw the resignation' });
    expect((confirm as HTMLButtonElement).disabled).toBe(true);
    await userEvent.type(screen.getByRole('textbox', { name: /Why you withdraw it/ }), 'Changed my mind');
    await userEvent.click(confirm);
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'POST' && c.url.endsWith('/api/wf/instances/wf1/withdraw'))).toBe(true));
    expect(sent.find((c) => c.url.endsWith('/withdraw'))!.body).toEqual({ reason: 'Changed my mind' });
    expect(await screen.findByText('You withdrew your resignation.')).toBeTruthy();
    expect(await screen.findByRole('button', { name: 'Submit my resignation' })).toBeTruthy();
    expect(screen.getByRole('heading', { name: 'Resign again' })).toBeTruthy();
  });

  it('shows a refusal of the server in words and keeps the form, and the denied and load-error states', async () => {
    rig({ mine: null }, problem('errors.hrm.separations.no_notice_policy'));
    show(<ResignScreen />, shell(SUBMIT));
    await userEvent.click(await screen.findByRole('button', { name: 'Submit my resignation' }));
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'POST')).toBe(true));
    expect(await screen.findByRole('button', { name: 'Submit my resignation' })).toBeTruthy();
    expect(document.body.textContent).toMatch(/notice|Something went wrong/i);
    cleanup();
    show(<ResignScreen />, shell([]));
    expect(await screen.findByText('You do not have access to this page.')).toBeTruthy();
    cleanup();
    serve(() => problem('errors.generic.server', 500));
    show(<ResignScreen />, shell(SUBMIT));
    expect(await screen.findByText('This page could not be loaded.')).toBeTruthy();
  });

  it('FR-HRM-ONB-03 shows the words of a refusal that names a field the form does not have (no current employment)', async () => {
    rig({ mine: null }, problem('errors.validation', 400, { employmentId: ['errors.hrm.separations.employment_required'] }));
    show(<ResignScreen />, shell(SUBMIT));
    await userEvent.click(await screen.findByRole('button', { name: 'Submit my resignation' }));
    expect(await screen.findByText(/no current employment|Something went wrong/i)).toBeTruthy();
  });

  it('keeps the submit button away while the licence is read-only', async () => {
    rig({ mine: null });
    show(<ResignScreen />, shell(SUBMIT, false));
    expect((await screen.findByRole('button', { name: 'Submit my resignation' }) as HTMLButtonElement).disabled).toBe(true);
  });
});

describe('FR-HRM-ONB-03 Separations: HR\'s list, record and detail', () => {
  const READ = ['hrm.separations.read'];
  const HR = [...READ, 'hrm.separations.record', 'hrm.separations.exit_data', 'hrm.separations.reverse', 'hrm.employee_letters.create'];
  const state = { detail: { separation: separation({ status: 'accepted', isRehireEligible: null, noticeShortfallDays: 16 }), openItems: null as unknown, letters: [] as unknown[] } };
  const hr = () => {
    state.detail = {
      separation: separation({ status: 'accepted', noticeShortfallDays: 16 }),
      openItems: { employmentId: 'e1', separationId: 's1', lastWorkingDay: '2026-12-31', complete: false, items: [item(), item({ key: 'k2', title: null, detail: 'LN-1', source: 'loans', titleKey: 'hrm.separation.open.loan', link: '/payroll/loans', blocking: true, dueDate: null }), item({ key: 'k3', source: 'approval', title: { en: 'Pending leave approval' }, blocking: false, link: '/approvals', dueDate: null })] },
      letters: [{ letterType: 'experience', label: { en: 'Experience letter', ur: 'تجربے کا خط' }, draftLetterId: null }, { letterType: 'relieving', label: { en: 'Relieving letter' }, draftLetterId: 'l9' }],
    };
    serve((method, url) => {
      if (url.endsWith('/api/hrm/separation-catalogue')) return json(catalogue);
      if (url.includes('/api/hrm/employee-list?')) return json({ items: [{ id: 'e1', employeeNo: 'E-1', status: 'active', companyId: 'co1' }, { id: 'e9', employeeNo: 'E-9', status: 'active', companyId: 'co1' }] });
      if (url.endsWith('/exit-data') && method === 'PUT') return json(separation({ status: 'accepted', rowVersion: 5 }));
      if (url.endsWith('/reverse') && method === 'POST') { state.detail.separation = separation({ status: 'accepted', reversePending: true }); return json({}, 202); }
      if (url.includes('/letters/') && method === 'POST') { state.detail.letters = [{ ...(state.detail.letters[0] as object), draftLetterId: 'l1' }, state.detail.letters[1]]; return json({ letterId: 'l1', status: 'draft' }, 201); }
      if (url.includes('/api/hrm/separations/s1')) return json(state.detail);
      if (url.includes('/api/hrm/separations') && method === 'GET') return json({ items: [separation(), separation({ id: 's2', employeeNo: 'E-2', employeeName: 'Omar', kind: 'termination', status: 'completed' })], total: 2 });
      if (url.endsWith('/api/hrm/separations') && method === 'POST') return json(separation(), 201);
      return json({});
    });
  };
  const detail = (permissions: string[]) => show(<Routes><Route path="/people/separations/*" element={<SeparationsScreen />} /></Routes>, shell(permissions), '/people/separations/s1');

  it('lists separations with their status and last day and sends the filters and the search to the server', async () => {
    hr();
    show(<SeparationsScreen />, shell(READ));
    const table = await screen.findByRole('region', { name: 'Separations' });
    expect(within(table).getAllByRole('row')).toHaveLength(3);
    expect(within(table).getByText('Waiting for acceptance')).toBeTruthy();
    expect(within(table).getByText('Termination')).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: /Status/ }));
    await userEvent.click(await screen.findByRole('option', { name: 'Completed' }));
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'GET' && c.url.includes('status=completed'))).toBe(true));
    await userEvent.click(screen.getByRole('button', { name: /Kind/ }));
    await userEvent.click(await screen.findByRole('option', { name: 'Retirement' }));
    await vi.waitFor(() => expect(sent.some((c) => c.url.includes('kind=retirement') && c.url.includes('status=completed'))).toBe(true));
    await userEvent.type(screen.getByRole('textbox', { name: 'Employee number' }), 'E-2');
    await vi.waitFor(() => expect(sent.some((c) => c.url.includes('search=E-2'))).toBe(true));
  });

  it('shows the denied state, and the record button only with the record permission', async () => {
    hr();
    show(<SeparationsScreen />, shell([]));
    expect(await screen.findByText('You do not have access to this page.')).toBeTruthy();
    cleanup();
    show(<SeparationsScreen />, shell(READ));
    await screen.findByRole('region', { name: 'Separations' });
    expect(screen.queryByRole('button', { name: 'Record an exit' })).toBeNull();
  });

  it('FR-HRM-ONB-06 records an exit for the employee chosen in the search: a last day is needed for a termination, and the body goes to the server', async () => {
    hr();
    show(<SeparationsScreen />, shell(HR));
    await userEvent.click(await screen.findByRole('button', { name: 'Record an exit' }));
    expect((await screen.findByRole('button', { name: 'Record the exit' }) as HTMLButtonElement).disabled).toBe(true);
    await userEvent.type(screen.getByRole('combobox', { name: /^Employee/ }), 'E-9');
    await userEvent.click(await screen.findByRole('option', { name: 'E-9' }, { timeout: 3000 }));
    expect(sent.some((c) => c.url.includes('/api/hrm/employee-list?') && c.url.includes('search=E-9'))).toBe(true);
    await userEvent.click(screen.getByRole('button', { name: 'Record the exit' }));
    await vi.waitFor(() => expect(screen.getAllByText(/Needed for every exit except a resignation/)).toHaveLength(2)); // the help and the error
    expect(sent.some((c) => c.method === 'POST')).toBe(false);
    await typeDate(/^Last working day/, '12312026');
    await userEvent.type(screen.getByRole('textbox', { name: /^Note/ }), 'Contract ended');
    await userEvent.click(screen.getByRole('button', { name: 'Record the exit' }));
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'POST' && c.url.endsWith('/api/hrm/separations'))).toBe(true));
    expect(sent.find((c) => c.method === 'POST')!.body).toEqual({ employmentId: 'e9', kind: 'termination', lastWorkingDay: '2026-12-31', note: 'Contract ended' });
  });

  it('FR-XM-29 shows the clearance grouped by owner with blocking and due, in the item\'s own words or the server text of its key', async () => {
    hr();
    detail(HR);
    const region = await screen.findByRole('region', { name: 'Open items of the leaver' });
    const clearance = within(region).getByRole('region', { name: 'Clearance tasks' });
    expect(within(clearance).getByText('Return the laptop')).toBeTruthy();
    expect(within(clearance).getByText('Blocks the final settlement')).toBeTruthy();
    expect(within(region).getByRole('region', { name: 'Approvals and requests' })).toBeTruthy();
    const loans = within(region).getByRole('region', { name: 'Loans and advances' });
    expect(within(loans).getByText(/LN-1/)).toBeTruthy();
    expect(within(clearance).getByRole('link', { name: 'Go to it' }).getAttribute('href')).toBe('/people/onboarding');
    const order = within(region).getAllByRole('heading', { level: 3 }).map((h) => h.textContent);
    expect(order).toEqual(['Clearance tasks', 'Approvals and requests', 'Loans and advances']);
    expect(screen.queryByText('Nothing is open. The final settlement can go ahead.')).toBeNull();
  });

  it('FR-XM-29 says nothing is open when the leaver is clear, and hides the clearance from a person who may not see it', async () => {
    hr();
    state.detail.openItems = { employmentId: 'e1', separationId: 's1', lastWorkingDay: null, complete: true, items: [] };
    detail(HR);
    expect(await screen.findByText('Nothing is open. The final settlement can go ahead.')).toBeTruthy();
    cleanup();
    state.detail.openItems = null;
    detail(READ);
    expect(await screen.findByText('The open items are not shown to you.')).toBeTruthy();
  });

  it('FR-HRM-ONB-13 saves the exit data with the rehire flag, the note, the waiver reason for a shortfall and the version seen', async () => {
    hr();
    detail(HR);
    await userEvent.click(await screen.findByRole('button', { name: /Exit reason/ }));
    await userEvent.click(await screen.findByRole('option', { name: 'Relocation' }));
    await userEvent.click(screen.getByRole('button', { name: /Eligible to be hired again/ }));
    await userEvent.click(await screen.findByRole('option', { name: 'Yes' }));
    await userEvent.type(screen.getByRole('textbox', { name: /Rehire note/ }), 'Good performer');
    await userEvent.type(screen.getByRole('textbox', { name: /Reason for waiving the notice shortfall/ }), 'Family emergency');
    await userEvent.click(screen.getByRole('button', { name: 'Save the exit data' }));
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'PUT' && c.url.endsWith('/api/hrm/separations/s1/exit-data'))).toBe(true));
    expect(sent.find((c) => c.method === 'PUT')!.body).toEqual({ exitReasonCode: 'relocation', isRehireEligible: true, rehireNote: 'Good performer', waiveShortfallReason: 'Family emergency', rowVersion: 4 });
  });

  it('FR-HRM-ONB-13 shows no exit data form without the permission, and a refused save as permission denied', async () => {
    hr();
    detail(READ);
    await screen.findByRole('region', { name: 'Facts' });
    expect(screen.queryByRole('region', { name: 'Exit data' })).toBeNull();
    cleanup();
    serve((_m, url) => {
      if (url.endsWith('/exit-data')) return problem('errors.forbidden', 403);
      if (url.endsWith('/separation-catalogue')) return json(catalogue);
      return json(state.detail);
    });
    detail(HR);
    await userEvent.click(await screen.findByRole('button', { name: 'Save the exit data' }));
    expect(await screen.findByText('You may not change the exit data.')).toBeTruthy();
  });

  it('FR-XM-32 asks to withdraw an accepted separation with a reason; the answer 202 says a second person must approve and the button gives way to the waiting note', async () => {
    hr();
    detail(HR);
    await userEvent.click(await screen.findByRole('button', { name: 'Withdraw this separation' }));
    const send = await screen.findByRole('button', { name: 'Ask for the withdrawal' });
    expect((send as HTMLButtonElement).disabled).toBe(true);
    await userEvent.type(screen.getByRole('textbox', { name: /Reason for the withdrawal/ }), 'Employee stays');
    await userEvent.click(send);
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'POST' && c.url.endsWith('/api/hrm/separations/s1/reverse'))).toBe(true));
    expect(sent.find((c) => c.url.endsWith('/reverse'))!.body).toEqual({ reason: 'Employee stays', rowVersion: 4 });
    expect(await screen.findByText('Withdrawal waiting for approval')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Withdraw this separation' })).toBeNull();
  });

  it('FR-HRM-ONB-06 drafts a proposed letter and links to a draft that already exists', async () => {
    hr();
    detail(HR);
    const letters = await screen.findByRole('region', { name: 'Letters' });
    expect(within(letters).getByRole('link', { name: 'Open the draft' }).getAttribute('href')).toBe('/people/letters?letter=l9');
    await userEvent.click(within(letters).getByRole('button', { name: 'Draft this letter' }));
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'POST' && c.url.endsWith('/api/hrm/separations/s1/letters/experience'))).toBe(true));
    await vi.waitFor(() => expect(within(screen.getByRole('region', { name: 'Letters' })).getAllByRole('link', { name: 'Open the draft' })).toHaveLength(2));
  });

  it('links a waiting separation to the approvals inbox and shows an error when the detail cannot be loaded', async () => {
    hr();
    state.detail.separation = separation({ status: 'submitted' });
    detail(READ);
    expect((await screen.findByRole('link', { name: 'See the approval request' })).getAttribute('href')).toBe('/approvals');
    cleanup();
    serve(() => problem('errors.generic.server', 500));
    detail(READ);
    expect(await screen.findByText('This separation could not be loaded.')).toBeTruthy();
  });
});

describe('FR-HRM-ONB-13 Alumni', () => {
  const serveAlumni = (items: unknown[]) => serve((_m, url) => (url.endsWith('/separation-catalogue') ? json(catalogue) : json({ items, total: items.length })));

  it('lists the completed exits with the exit reason and whether they may be hired again (yes, no, not recorded) and the rehire note', async () => {
    serveAlumni([
      separation({ id: 'a1', employeeNo: 'E-1', status: 'completed', exitReasonCode: 'better_offer', isRehireEligible: true, rehireNote: 'Welcome back' }),
      separation({ id: 'a2', employeeNo: 'E-2', status: 'completed', isRehireEligible: false, rehireNote: 'Conduct' }), separation({ id: 'a3', employeeNo: 'E-3', status: 'completed', isRehireEligible: null }),
    ]);
    show(<AlumniScreen />, shell(['hrm.separations.exit_data']));
    const table = await screen.findByRole('region', { name: 'Alumni' });
    const rows = within(table).getAllByRole('row');
    expect(rows).toHaveLength(4);
    expect(within(rows[1]!).getByText('Yes')).toBeTruthy();
    expect(within(rows[1]!).getByText('Better offer')).toBeTruthy();
    expect(within(rows[1]!).getByText('Welcome back')).toBeTruthy();
    expect(within(rows[2]!).getByText('No')).toBeTruthy();
    expect(within(rows[3]!).getByText('Not recorded')).toBeTruthy();
    expect(sent.some((c) => c.url.includes('/api/hrm/alumni'))).toBe(true);
  });

  it('shows the empty state, and denies a person without the exit data permission before asking the server', async () => {
    serveAlumni([]);
    show(<AlumniScreen />, shell(['hrm.separations.exit_data']));
    expect(await screen.findByText('No alumni yet')).toBeTruthy();
    cleanup();
    serveAlumni([]);
    show(<AlumniScreen />, shell(['hrm.separations.read']));
    expect(await screen.findByText('You do not have access to this page.')).toBeTruthy();
    expect(sent.some((c) => c.url.includes('/api/hrm/alumni'))).toBe(false);
  });
});

describe('FR-HRM-ONB-12 Probation reviews', () => {
  const PROPOSE = ['hrm.probation_records.read', 'hrm.probation_records.propose'];
  const rig = (items: unknown[], post?: Response) => serve((method, url) => {
    if (url.includes('/proposal') && method === 'POST') return post ?? json({}, 202);
    return json({ items, total: items.length });
  });

  it('lists open probations, hides the proposal on one that waits for HR (with a link to the inbox) and filters by waiting and by status', async () => {
    rig([probation(), probation({ id: 'p2', employeeNo: 'E-2', proposedOutcome: 'confirm', workflowInstanceId: 'wf2', waiting: true })]);
    show(<ProbationsScreen />, shell(PROPOSE));
    const table = await screen.findByRole('region', { name: 'Probation reviews' });
    expect(within(table).getAllByRole('button', { name: /Propose outcome/ })).toHaveLength(1);
    expect(within(table).getByText('Waiting for HR\'s sign-off')).toBeTruthy();
    expect(within(table).getByText('Proposed: Confirm')).toBeTruthy();
    expect(within(table).getByRole('link', { name: 'Open the approvals inbox' }).getAttribute('href')).toBe('/approvals');
    await userEvent.click(screen.getByRole('button', { name: /Show/ }));
    await userEvent.click(await screen.findByRole('option', { name: 'Waiting for HR\'s sign-off' }));
    await vi.waitFor(() => expect(sent.some((c) => c.url.includes('waiting=true'))).toBe(true));
    await userEvent.click(screen.getByRole('button', { name: /Show/ }));
    await userEvent.click(await screen.findByRole('option', { name: 'Confirmed' }));
    await vi.waitFor(() => expect(sent.some((c) => c.url.includes('status=confirmed'))).toBe(true));
  });

  it('asks for a date after the current due date to extend, and comments to not confirm, before anything is sent', async () => {
    rig([probation()]);
    show(<ProbationsScreen />, shell(PROPOSE));
    await userEvent.click(await screen.findByRole('button', { name: /Propose outcome/ }));
    await userEvent.click(await screen.findByRole('radio', { name: 'Extend' }));
    await userEvent.click(screen.getByRole('button', { name: 'Send the proposal' }));
    expect(await screen.findByText('Choose the new date.')).toBeTruthy();
    await typeDate(/^Extend to/, '11202026');
    await userEvent.click(screen.getByRole('button', { name: 'Send the proposal' }));
    expect(await screen.findByText('The new date must be after the current due date.')).toBeTruthy();
    await userEvent.click(screen.getByRole('radio', { name: 'Do not confirm' }));
    await userEvent.click(screen.getByRole('button', { name: 'Send the proposal' }));
    expect(await screen.findByText('Say why the probation is not confirmed.')).toBeTruthy();
    expect(sent.some((c) => c.method === 'POST')).toBe(false);
  });

  it('posts the extension with its date and the version seen, and the not-confirm proposal with its comments', async () => {
    rig([probation()]);
    show(<ProbationsScreen />, shell(PROPOSE));
    await userEvent.click(await screen.findByRole('button', { name: /Propose outcome/ }));
    await userEvent.click(await screen.findByRole('radio', { name: 'Extend' }));
    await typeDate(/^Extend to/, '03012027');
    await userEvent.click(screen.getByRole('button', { name: 'Send the proposal' }));
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'POST' && c.url.endsWith('/api/hrm/probations/p1/proposal'))).toBe(true));
    expect(sent.find((c) => c.method === 'POST')!.body).toEqual({ outcome: 'extend', extendTo: '2027-03-01', comments: null, rowVersion: 7, formRowVersion: null });
    cleanup();
    rig([probation()]);
    show(<ProbationsScreen />, shell(PROPOSE));
    await userEvent.click(await screen.findByRole('button', { name: /Propose outcome/ }));
    await userEvent.click(await screen.findByRole('radio', { name: 'Do not confirm' }));
    await userEvent.type(screen.getByRole('textbox', { name: /Comments/ }), 'Targets missed');
    await userEvent.click(screen.getByRole('button', { name: 'Send the proposal' }));
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'POST')).toBe(true));
    expect(sent.find((c) => c.method === 'POST')!.body).toEqual({ outcome: 'not_confirm', extendTo: null, comments: 'Targets missed', rowVersion: 7, formRowVersion: null });
  });

  it('FR-XM-32 shows a refusal of the server in the dialog (nobody proposes their own probation), keeps the dialog open and offers no proposal without the permission', async () => {
    rig([probation()], problem('errors.hrm.separations.own_separation', 403));
    show(<ProbationsScreen />, shell(PROPOSE));
    await userEvent.click(await screen.findByRole('button', { name: /Propose outcome/ }));
    await userEvent.click(await screen.findByRole('button', { name: 'Send the proposal' }));
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'POST')).toBe(true));
    expect(await screen.findByRole('button', { name: 'Send the proposal' })).toBeTruthy();
    cleanup();
    rig([probation()]);
    show(<ProbationsScreen />, shell(['hrm.probation_records.read']));
    await screen.findByRole('region', { name: 'Probation reviews' });
    expect(screen.queryByRole('button', { name: /Propose outcome/ })).toBeNull();
    cleanup();
    rig([]);
    show(<ProbationsScreen />, shell(['hrm.probation_records.read']));
    expect(await screen.findByText('No probations here')).toBeTruthy();
    cleanup();
    show(<ProbationsScreen />, shell([]));
    expect(await screen.findByText('You do not have access to this page.')).toBeTruthy();
  });
});

describe('G30 FR-HRM-ONB-12 a probation review with a form', () => {
  const PROPOSE = ['hrm.probation_records.read', 'hrm.probation_records.propose', 'hrm.form_responses.respond'];
  const form = (o: Record<string, unknown> = {}) => ({ required: true, name: { en: 'Probation form' }, responseId: null, status: 'not_started', complete: false, hrOpen: false, sentAt: null, ...o });
  const rig = (items: unknown[], start?: Response) => serve((method, url) => (url.endsWith('/review-form') && method === 'POST' ? start ?? json({ responseId: 'r9', started: true }, 201) : json({ items, total: items.length })));

  it('asks for the form first, offers the outcome once it is complete, and shows a refusal in the words of the server', async () => {
    rig([probation({ reviewForm: form() })]);
    show(<ProbationsScreen />, shell(PROPOSE));
    expect(await screen.findByText(/not begun yet/)).toBeTruthy();
    expect(screen.queryByRole('button', { name: /Propose outcome/ })).toBeNull();
    await userEvent.click(screen.getByRole('button', { name: 'Open the review form E-1' }));
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'POST' && c.url.endsWith('/api/hrm/probations/p1/review-form'))).toBe(true));
    cleanup();
    rig([probation({ reviewForm: form({ responseId: 'r9', status: 'draft', complete: true, mine: true, rowVersion: 4 }) })]);
    show(<ProbationsScreen />, shell(PROPOSE));
    await userEvent.click(await screen.findByRole('button', { name: /Propose outcome/ }));
    expect(await screen.findByText(/goes to HR with this proposal/)).toBeTruthy();
    cleanup();
    rig([probation({ reviewForm: form() })], problem('errors.hrm.separations.review_form_other'));
    show(<ProbationsScreen />, shell(PROPOSE));
    await userEvent.click(await screen.findByRole('button', { name: 'Open the review form E-1' }));
    expect(await screen.findByRole('alert')).toBeTruthy();
  });

  it('shows a sent form with the way to read it (real answer of the server)', async () => {
    rig(REVIEWS.items);
    show(<ProbationsScreen />, shell(PROPOSE));
    expect(await screen.findByText(/signed by the manager with the proposal/)).toBeTruthy();
    expect(screen.getByRole('link', { name: 'Read the form' }).getAttribute('href')).toBe(`/people/forms/responses/${REVIEWS.items[0]!.reviewForm.responseId}`);
  });

  it('R-3703 offers the outcome only to the person who writes the form, and signs the version that was read', async () => {
    const complete = { responseId: 'r9', status: 'draft', complete: true, rowVersion: 4 };
    rig([probation({ reviewForm: form({ ...complete, mine: false }) })]);
    show(<ProbationsScreen />, shell(PROPOSE));
    await screen.findByRole('button', { name: 'Open the review form E-1' });
    expect(screen.queryByRole('button', { name: /Propose outcome/ })).toBeNull();
    cleanup();
    rig([probation({ reviewForm: form({ ...complete, mine: true }) })]);
    show(<ProbationsScreen />, shell(PROPOSE));
    await userEvent.click(await screen.findByRole('button', { name: /Propose outcome/ }));
    await userEvent.click(screen.getByRole('button', { name: 'Send the proposal' }));
    await vi.waitFor(() => expect(sent.some((c) => c.url.endsWith('/proposal'))).toBe(true));
    expect(sent.find((c) => c.url.endsWith('/proposal'))!.body).toEqual({ outcome: 'confirm', extendTo: null, comments: null, rowVersion: 7, formRowVersion: 4 });
  });

  it('R-3705 never calls a proposal without a clear answer "not done": the list is read again, and the window goes by what it shows', async () => {
    let went = false;
    let tries = 0;
    const answer = (waiting: boolean) => serve((method, url) => {
      if (method === 'POST' && url.endsWith('/proposal')) { went = true; tries += 1; return tries === 1 ? new Response('gateway', { status: 502 }) : json({}, 202); }
      return json({ items: [probation(went ? { waiting, proposedOutcome: waiting ? 'confirm' : null, rowVersion: 8 } : {})], total: 1 });
    });
    const press = async () => { await userEvent.click(await screen.findByRole('button', { name: /Propose outcome/ })); await userEvent.click(screen.getByRole('button', { name: 'Send the proposal' })); };

    answer(true); // it had gone through
    show(<ProbationsScreen />, shell(PROPOSE));
    await press();
    expect(await screen.findByText(/it is not known whether this was done/)).toBeTruthy();
    expect(await screen.findByText(/there is nothing to send again/)).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Send the proposal' })).toBeNull();
    cleanup();

    [went, tries] = [false, 0];
    answer(false); // it had not: the window stays, and the second press names what stands now
    show(<ProbationsScreen />, shell(PROPOSE));
    await press();
    expect(await screen.findByText(/it is not known whether this was done/)).toBeTruthy();
    await userEvent.click(await screen.findByRole('button', { name: 'Send the proposal' }));
    await vi.waitFor(() => expect(tries).toBe(2));
    expect(sent.filter((c) => c.method === 'POST').map((c) => (c.body as { rowVersion: number }).rowVersion)).toEqual([7, 8]);
    await vi.waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
  });

  it('takes up a proposal HR sent back with what was proposed', async () => {
    rig([probation({ sentBack: true, proposedOutcome: 'not_confirm', proposalComments: 'Targets missed', workflowInstanceId: 'wf1' })]);
    show(<ProbationsScreen />, shell(PROPOSE));
    expect(await screen.findByText('HR sent it back')).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: /Propose outcome/ }));
    expect(((await screen.findByRole('textbox', { name: /Comments/ })) as HTMLTextAreaElement).value).toBe('Targets missed');
    expect((screen.getByRole('radio', { name: 'Do not confirm' }) as HTMLInputElement).checked).toBe(true);
  });

  it('leads HR from the approvals inbox to the form and says what comes first; without a form the card is empty', async () => {
    const card = <ProbationApprovalCard documentType="hrm.probation_review" documentId="p1" companyId="co1" instanceId="i1" requesterUserId={null} />;
    serve(() => json({ reviewForm: form({ responseId: 'r9', status: 'sent', complete: true, hrOpen: true }) }));
    show(card, shell(PROPOSE));
    expect(await screen.findByText(/answer HR's questions first/)).toBeTruthy();
    expect(screen.getByRole('link', { name: 'Read the form' }).getAttribute('href')).toBe('/people/forms/responses/r9');
    cleanup();
    serve(() => json({ reviewForm: null }));
    show(card, shell(PROPOSE));
    await vi.waitFor(() => expect(sent.some((c) => c.url.endsWith('/api/hrm/probations/p1/review-form'))).toBe(true));
    expect(screen.queryByRole('region', { name: 'Review form' })).toBeNull();
  });
});

describe('Urdu', () => {
  it('FR-HRM-ONB-14 renders the Resign page in Urdu, with the Urdu texts and no English left in the form', async () => {
    await loadLocale('ur');
    serve((_m, url) => (url.endsWith('/separation-catalogue') ? json(catalogue) : json({ separation: null })));
    render(
      <MemoryRouter>
        <I18nRoot locale="ur">
          <ToastProvider>
            <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
              <ShellValueProvider value={shell(['hrm.separations.submit'])}><ResignScreen /></ShellValueProvider>
            </QueryClientProvider>
          </ToastProvider>
        </I18nRoot>
      </MemoryRouter>,
    );
    expect(await screen.findByRole('button', { name: ur['sep.resign.send'] })).toBeTruthy();
    expect(screen.getByRole('heading', { name: ur['sep.resign.title'] })).toBeTruthy();
    expect(screen.queryByText('Submit my resignation')).toBeNull();
  });
});

describe('the model', () => {
  it('FR-XM-29 groups the open items by source in the fixed order and names an item in the reader\'s language, else English, else the server text, else its detail', () => {
    const groups = groupItems([item({ source: 'expenses', key: 'a' }), item({ source: 'zeta', key: 'b' }), item({ source: 'clearance', key: 'c' }), item({ source: 'loans', key: 'd' }), item({ source: 'clearance', key: 'e' })]);
    expect(groups.map((g) => [g.source, g.items.length])).toEqual([['clearance', 2], ['loans', 1], ['expenses', 1], ['zeta', 1]]);
    const server = (key: string, v?: Record<string, string | number>) => (key === 'k' ? `Loan ${v?.detail}` : null);
    expect(itemTitle(item(), 'ur', server)).toBe('لیپ ٹاپ واپس کریں');
    expect(itemTitle(item({ title: { en: 'Laptop' } }), 'ur', server)).toBe('Laptop');
    expect(itemTitle(item({ title: null, titleKey: 'k', detail: 'LN-1' }), 'en', server)).toBe('Loan LN-1');
    expect(itemTitle(item({ title: null, titleKey: 'nope', detail: 'LN-1' }), 'en', server)).toBe('LN-1');
    expect(itemTitle(item({ title: null, titleKey: 'nope', detail: null, key: 'x9' }), 'en', server)).toBe('x9');
  });

  it('FR-HRM-ONB-12 checks a probation proposal and builds the query of each filter', () => {
    expect(checkProposal({ outcome: 'confirm', extendTo: '', comments: '' }, '2026-12-01')).toEqual({});
    expect(checkProposal({ outcome: 'extend', extendTo: '', comments: '' }, '2026-12-01')).toHaveProperty('extendTo');
    expect(checkProposal({ outcome: 'extend', extendTo: '2026-12-01', comments: '' }, '2026-12-01')).toHaveProperty('extendTo');
    expect(checkProposal({ outcome: 'extend', extendTo: '2026-12-02', comments: '' }, '2026-12-01')).toEqual({});
    expect(checkProposal({ outcome: 'not_confirm', extendTo: '', comments: '  ' }, '2026-12-01')).toHaveProperty('comments');
    expect(checkProposal({ outcome: 'not_confirm', extendTo: '', comments: 'x'.repeat(1001) }, '2026-12-01')).toHaveProperty('comments');
    expect(probationQuery('open')).toEqual({});
    expect(probationQuery('waiting')).toEqual({ waiting: true });
    expect(probationQuery('confirmed')).toEqual({ status: 'confirmed' });
  });

  it('FR-HRM-ONB-03 checks the record-an-exit form, the withdrawal rule and the page count', () => {
    const draft = { employeeNo: 'E-1', kind: 'termination', lastDay: '', reason: '', note: '' };
    expect(checkRecord(draft, true)).toHaveProperty('lastDay');
    expect(checkRecord({ ...draft, kind: 'resignation' }, true)).toEqual({});
    expect(checkRecord({ ...draft, lastDay: '2026-12-31' }, false)).toHaveProperty('employeeNo');
    expect(canAskReverse({ status: 'accepted', reversePending: false })).toBe(true);
    expect(canAskReverse({ status: 'accepted', reversePending: true })).toBe(false);
    expect(canAskReverse({ status: 'submitted', reversePending: false })).toBe(false);
    expect([pagesOf(0, 25), pagesOf(25, 25), pagesOf(26, 25)]).toEqual([1, 1, 2]);
  });
});

describe('the texts', () => {
  it('are the same in English and Urdu, in Urdu script, and use the same placeholders', () => {
    expect(Object.keys(ur).sort()).toEqual(Object.keys(en).sort());
    const holes = (s: string) => {
      const names: string[] = [];
      let depth = 0;
      for (let i = 0; i < s.length; i += 1) {
        if (s[i] === '{') { if (depth === 0) names.push(/^\w+/.exec(s.slice(i + 1))?.[0] ?? ''); depth += 1; } else if (s[i] === '}') depth -= 1;
      }
      return names.sort().join(',');
    };
    for (const [key, text] of Object.entries(en)) {
      const other = (ur as Record<string, string>)[key] as string;
      expect(/[؀-ۿ]/.test(other), key).toBe(true);
      expect(holes(other), key).toBe(holes(text));
    }
  });
});

describe('G24 B100 the sign-in of a person who left, with the real answer of the server', () => {
  const page = <Routes><Route path="/people/separations/*" element={<SeparationsScreen />} /></Routes>;
  const path = `/people/separations/${SIGN_IN.separation.id}`;
  const answer = (signIn: unknown = SIGN_IN.leaverSignIn) => serve((method, url) => {
    if (method === 'POST') return json({ until: null, open: false, mayEnd: false });
    if (url.includes('/api/hrm/separation-catalogue')) return json({ kinds: [], exitReasons: [] });
    return json({ ...SIGN_IN, leaverSignIn: signIn });
  });

  it('FR-HRM-EMP-17 HR sees the last day and ends it at once, after being asked once more', async () => {
    answer();
    show(page, shell(['hrm.separations.read', 'hrm.separations.record']), path);
    const region = await screen.findByRole('region', { name: 'Sign-in after leaving' });
    const part = within(region);
    expect(region.textContent).toMatch(/tax certificates only\. Last day: .*\d{4}/);
    await userEvent.click(part.getByRole('button', { name: 'End the sign-in now' }));
    expect(sent.some((c) => c.method === 'POST')).toBe(false);
    const dialog = within(await screen.findByRole('dialog'));
    answer({ until: null, open: false, mayEnd: false });
    await userEvent.dblClick(dialog.getByRole('button', { name: 'End the sign-in now' }));
    expect(sent.filter((c) => c.method === 'POST').map((c) => c.url)).toEqual([expect.stringMatching(/\/end-sign-in$/)]);
    expect(await part.findByText('Their sign-in is closed.')).toBeTruthy();
  });

  it('offers no end to a reader and says nothing where the company gives no days', async () => {
    answer({ ...SIGN_IN.leaverSignIn, mayEnd: false });
    show(page, shell(['hrm.separations.read']), path);
    await screen.findByRole('region', { name: 'Sign-in after leaving' });
    expect(screen.queryByRole('button', { name: 'End the sign-in now' })).toBeNull();
    cleanup();
    answer(null);
    show(page, shell(['hrm.separations.read']), path);
    await screen.findByText('Offboarding checklist tasks');
    expect(screen.queryByRole('region', { name: 'Sign-in after leaving' })).toBeNull();
  });
});
