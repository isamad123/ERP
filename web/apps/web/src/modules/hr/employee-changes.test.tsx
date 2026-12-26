// Slice S1.21b screens: the timeline with old and new values and the as-of date (FR-HRM-EMP-11), the change and correction dialogs with the backdated impact (FR-HRM-EMP-03, GHR-04, FR-XM-05), the transfer wizard
// (FR-XM-30), the duplicate review queue (FR-HRM-EMP-18), the user link (FR-HRM-EMP-17) and the employee import entry (FR-HRM-EMP-07).
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { Route, Routes } from 'react-router';
import en from '@erp/i18n/messages/employeeChanges.en.json';
import ur from '@erp/i18n/messages/employeeChanges.ur.json';
import { COMPANY, json, problem, sent, serve, shell, show } from '../hrm/leave-test-kit';
import EmployeesScreen from './employees';
import DuplicatesScreen from './duplicates';
import ImportEmployeesScreen from './import-employees';

const SECOND = '00000000-0000-7000-8000-000000000002';
const CATALOGUE = {
  employeeTypes: [{ code: 'permanent', name: { en: 'Permanent' } }],
  kinds: [
    { code: 'hire', name: { en: 'Hire' }, reasons: [{ code: 'new_hire', name: { en: 'New hire' } }] },
    { code: 'promotion', name: { en: 'Promotion' }, reasons: [{ code: 'merit', name: { en: 'Merit' } }] },
    { code: 'data_correction', name: { en: 'Data correction' }, reasons: [{ code: 'entry_error', name: { en: 'Entry error' } }] },
    { code: 'rehire', name: { en: 'Rehire' }, reasons: [{ code: 'rejoining', name: { en: 'Rejoining' } }] },
  ],
};
const EVENTS = [
  { id: 'ev3', kind: 'promotion', reasonCode: 'merit', effectiveDate: '2099-01-01', status: 'approved', createdAt: '2026-11-01T08:00:00Z', changes: { assignment: { title: 'Lead Accountant' } }, replacedBy: null },
  { id: 'ev2', kind: 'promotion', reasonCode: 'merit', effectiveDate: '2026-06-01', status: 'effective', createdAt: '2026-06-01T08:00:00Z', changes: { assignment: { title: 'Senior Accountant' } }, replacedBy: null },
  { id: 'ev1', kind: 'hire', reasonCode: 'new_hire', effectiveDate: '2025-03-01', status: 'effective', createdAt: '2025-03-01T08:00:00Z', changes: { assignment: { title: 'Accountant', org_unit_id: 'u1' } }, replacedBy: null },
];
const HR = ['hrm.employments.read', 'hrm.employment_events.read', 'hrm.employment_events.create', 'hrm.employments.transfer', 'hrm.persons.read'];
const impact = (o: Record<string, unknown> = {}) => ({ backdated: false, earliestDate: '2026-12-01', answers: [], flagged: [], terminationNeedsOverride: false, summary: 'hrm.impact.not_backdated', ...o });

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

function profileServer(extra: (method: string, url: string, body: Record<string, unknown> | undefined) => Response | null = () => null, status = 'active') {
  serve((method, url, body) => {
    const own = extra(method, url, body);
    if (own) return own;
    if (url.startsWith('/api/hrm/employment-catalogue')) return json(CATALOGUE);
    if (url === '/api/hrm/employments/e1') return json({ id: 'e1', personId: 'p1', companyId: COMPANY, employeeNo: 'E-0001', userRef: null, rowVersion: 4 });
    if (url.startsWith('/api/hrm/employments/e1/as-of')) return json({ id: 'e1', companyId: COMPANY, personId: 'p1', employeeNo: 'E-0001', employeeType: 'permanent', joiningDate: '2025-03-01', status, asOf: '2026-12-01', rowVersion: 4, assignment: { orgUnitId: 'u1', title: 'Senior Accountant' } });
    if (url.startsWith('/api/hrm/employments/e1/timeline')) return json({ employmentId: 'e1', items: url.includes('kind=hire') ? [EVENTS[2]] : EVENTS });
    if (url === '/api/hrm/persons/p1') return json({ id: 'p1', personNo: 'P-1', firstName: 'Ali', lastName: 'Khan', rowVersion: 1, custom: {} });
    if (url.startsWith('/api/org/org-units')) return json({ items: [{ id: 'u1', companyId: COMPANY, code: 'FIN', nameI18n: { en: 'Finance' }, isActive: true }], next: null });
    if (url.startsWith('/api/org/branches')) return json({ items: [{ id: 'b1', companyId: COMPANY, code: 'HO', nameI18n: { en: 'Head office' }, isActive: true }], next: null });
    return json({ items: [], next: null });
  });
}
const open = (permissions: string[]) => show(<Routes><Route path="/*" element={<EmployeesScreen />} /></Routes>, shell(permissions), '/e1');
const timelineTab = async () => { await userEvent.click(await screen.findByRole('tab', { name: 'Timeline' })); return screen.findByRole('list', { name: 'Timeline' }); };
const pick = async (name: RegExp, option: string) => { await userEvent.click(screen.getByRole('button', { name })); await userEvent.click(await screen.findByRole('option', { name: option })); };

describe('FR-HRM-EMP-11 the timeline and the as-of date', () => {
  it('lists events newest first with the old and the new value, marks a future event, and filters by kind through the server', async () => {
    profileServer();
    open(HR);
    const list = await timelineTab();
    const items = within(list).getAllByRole('listitem');
    expect(items).toHaveLength(3);
    expect(within(items[0]!).getByText('Takes effect later')).toBeTruthy();
    expect(within(items[0]!).getByText('Lead Accountant')).toBeTruthy();
    expect(within(items[1]!).getByText('Accountant')).toBeTruthy(); // the value before the promotion
    expect(within(items[1]!).getByText('Senior Accountant')).toBeTruthy();
    expect(within(items[2]!).getByText('Finance')).toBeTruthy();
    await pick(/Show events of kind/, 'Hire');
    await vi.waitFor(() => expect(sent.some((c) => c.url.includes('/timeline?kind=hire'))).toBe(true));
  });

  it('the as-of date redraws the header and the employment tab from the server\'s as-of answer and says which day it shows', async () => {
    profileServer();
    open(HR);
    await screen.findByRole('heading', { name: 'Ali Khan' });
    const group = screen.getByRole('group', { name: /Show the record as of/ });
    await userEvent.type(within(group).getByRole('spinbutton', { name: /^day,/i }), '15');
    await userEvent.type(within(group).getByRole('spinbutton', { name: /^month,/i }), '06');
    await userEvent.type(within(group).getByRole('spinbutton', { name: /^year,/i }), '2026');
    await vi.waitFor(() => expect(sent.some((c) => c.url.includes('/as-of?date=2026-06-15'))).toBe(true));
    expect(await screen.findByText(/Showing the record as it was on/)).toBeTruthy();
  });

  it('shows the denied state without the right to read events, and no change buttons without the create permission', async () => {
    profileServer();
    open(['hrm.employments.read']);
    await screen.findByRole('heading', { name: 'Ali Khan' });
    expect(screen.queryByRole('tab', { name: 'Timeline' })).toBeNull();
    cleanup();
    open(['hrm.employments.read', 'hrm.employment_events.read']);
    await userEvent.click(await screen.findByRole('tab', { name: 'Timeline' }));
    await screen.findByRole('list', { name: 'Timeline' });
    expect(screen.queryByRole('button', { name: 'Change' })).toBeNull();
    expect(screen.queryByRole('button', { name: 'Transfer' })).toBeNull();
  });
});

describe('FR-HRM-EMP-03 GHR-04 changes, corrections and the impact of a past date', () => {
  const checkAnswer = (needsApproval: boolean, report = impact()) => json({ valid: true, needsApproval, status: needsApproval ? 'pending_approval' : 'effective', impact: report });

  it('checks first; a past date shows what would be recalculated and must be confirmed before the change is saved with the row version', async () => {
    const report = impact({ backdated: true, earliestDate: '2026-11-01', summary: 'hrm.impact.periods_flagged', flagged: [{ kind: 'payroll', from: '2026-11-01', to: '2026-11-30', locked: true }] });
    profileServer((m, url) => {
      if (url.endsWith('/events/check')) return checkAnswer(false, report);
      if (m === 'POST' && url.endsWith('/events')) return json({ eventId: 'ev9', status: 'effective', rowVersion: 5, impact: report }, 201);
      return null;
    });
    open(HR);
    await userEvent.click(await screen.findByRole('tab', { name: 'Timeline' }));
    await userEvent.click(await screen.findByRole('button', { name: 'Change' }));
    const dialog = await screen.findByRole('dialog', { name: 'Change this employment' });
    await pick(/Kind of change/, 'Promotion');
    await pick(/Reason/, 'Merit');
    const day = within(dialog).getByRole('group', { name: /Effective date/ });
    await userEvent.type(within(day).getByRole('spinbutton', { name: /^day,/i }), '01');
    await userEvent.type(within(day).getByRole('spinbutton', { name: /^month,/i }), '11');
    await userEvent.type(within(day).getByRole('spinbutton', { name: /^year,/i }), '2026');
    await userEvent.type(within(dialog).getByRole('textbox', { name: /^Title/ }), 'Lead Accountant');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Check the effect' }));
    expect(await within(dialog).findByText(/locked: becomes an adjustment/)).toBeTruthy();
    const save = within(dialog).getByRole('button', { name: 'Save the change' });
    expect((save as HTMLButtonElement).disabled).toBe(true); // the past date must be confirmed first
    await userEvent.click(within(dialog).getByRole('checkbox', { name: /I have read the effect/ }));
    await userEvent.click(save);
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'POST' && c.url === '/api/hrm/employments/e1/events')).toBe(true));
    expect(sent.find((c) => c.method === 'POST' && c.url === '/api/hrm/employments/e1/events')!.body).toMatchObject({ kind: 'promotion', reasonCode: 'merit', effectiveDate: '2026-11-01', rowVersion: 4, assignment: { title: 'Lead Accountant' } });
  });

  it('a kind that needs approval says it will be sent for approval', async () => {
    profileServer((_m, url) => (url.endsWith('/events/check') ? checkAnswer(true) : null));
    open(HR);
    await userEvent.click(await screen.findByRole('tab', { name: 'Timeline' }));
    await userEvent.click(await screen.findByRole('button', { name: 'Change' }));
    const dialog = await screen.findByRole('dialog', { name: 'Change this employment' });
    await pick(/Kind of change/, 'Promotion');
    await pick(/Reason/, 'Merit');
    const day = within(dialog).getByRole('group', { name: /Effective date/ });
    await userEvent.type(within(day).getByRole('spinbutton', { name: /^day,/i }), '01');
    await userEvent.type(within(day).getByRole('spinbutton', { name: /^month,/i }), '01');
    await userEvent.type(within(day).getByRole('spinbutton', { name: /^year,/i }), '2099');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Check the effect' }));
    expect(await within(dialog).findByText('This change will be sent for approval first.')).toBeTruthy();
  });

  it('FR-XM-05 "Correct" opens a correction with the original\'s values and names the event it replaces; nothing is edited in place', async () => {
    profileServer((_m, url) => (url.endsWith('/events/check') ? checkAnswer(false) : null));
    open(HR);
    await userEvent.click(await screen.findByRole('tab', { name: 'Timeline' }));
    const list = await screen.findByRole('list', { name: 'Timeline' });
    await userEvent.click(within(within(list).getAllByRole('listitem')[1]!).getByRole('button', { name: 'Correct' }));
    const dialog = await screen.findByRole('dialog', { name: 'Correct an earlier change' });
    expect((within(dialog).getByRole('textbox', { name: /^Title/ }) as HTMLInputElement).value).toBe('Senior Accountant');
    await pick(/Reason/, 'Entry error');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Check the effect' }));
    await within(dialog).findByRole('button', { name: 'Save the change' });
    const check = sent.find((c) => c.url.endsWith('/events/check'))!;
    expect(check.body).toMatchObject({ kind: 'data_correction', correctsEventId: 'ev2', effectiveDate: '2026-06-01', assignment: { title: 'Senior Accountant' } });
  });
});

describe('FR-XM-30 the transfer wizard and the rehire', () => {
  const company2 = () => { const s = shell(HR); s.me.companies.push({ id: SECOND, code: 'C2', name: { en: 'Second company' } }); return s; };
  const carry = { service: 'keep', leave: 'carry', loans: 'settle' };
  const transferCheck = (extra: Record<string, unknown> = {}) => json({ valid: true, needsApproval: false, status: 'effective', separationDate: '2026-12-31', carryOver: carry, serviceStartDate: '2025-03-01', impact: impact(), ...extra });

  it('walks the four steps, shows the company defaults, then what ends and what starts, and sends the three choices', async () => {
    profileServer((m, url) => {
      if (url.endsWith('/transfer/check')) return transferCheck();
      if (m === 'POST' && url.endsWith('/transfer')) return json({ id: 'e2', employeeNo: 'B-0007', status: 'effective' }, 201);
      if (url.startsWith('/api/org/org-units') && url.includes(SECOND)) return json({ items: [{ id: 'u2', companyId: SECOND, code: 'OPS', nameI18n: { en: 'Operations' }, isActive: true }], next: null });
      if (url.startsWith('/api/org/branches') && url.includes(SECOND)) return json({ items: [{ id: 'b2', companyId: SECOND, code: 'KHI', nameI18n: { en: 'Karachi' }, isActive: true }], next: null });
      return null;
    });
    show(<Routes><Route path="/*" element={<EmployeesScreen />} /></Routes>, company2(), '/e1');
    await userEvent.click(await screen.findByRole('tab', { name: 'Timeline' }));
    await userEvent.click(await screen.findByRole('button', { name: 'Transfer' }));
    const dialog = await screen.findByRole('dialog', { name: 'Transfer to another company' });
    await pick(/Receiving company/, 'Second company');
    const day = within(dialog).getByRole('group', { name: /First day in the new company/ });
    await userEvent.type(within(day).getByRole('spinbutton', { name: /^day,/i }), '01');
    await userEvent.type(within(day).getByRole('spinbutton', { name: /^month,/i }), '01');
    await userEvent.type(within(day).getByRole('spinbutton', { name: /^year,/i }), '2099');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Next' }));
    await pick(/Unit/, 'Operations');
    await pick(/Branch/, 'Karachi');
    await userEvent.type(within(dialog).getByRole('textbox', { name: /^Title/ }), 'Accounts lead');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Next' }));
    expect(await within(dialog).findByRole('radio', { name: 'Settle the loans outside payroll' })).toHaveProperty('checked', true); // the receiving company's default
    await userEvent.click(within(dialog).getByRole('radio', { name: 'Encash the balances' }));
    await userEvent.click(within(dialog).getByRole('button', { name: 'Next' }));
    expect(await within(dialog).findByText('What ends')).toBeTruthy();
    expect(within(dialog).getByText('What starts')).toBeTruthy();
    await userEvent.click(within(dialog).getByRole('button', { name: 'Transfer' }));
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'POST' && c.url === '/api/hrm/employments/e1/transfer')).toBe(true));
    expect(sent.find((c) => c.method === 'POST' && c.url === '/api/hrm/employments/e1/transfer')!.body).toMatchObject({ toCompanyId: SECOND, effectiveDate: '2099-01-01', carryOver: { service: 'keep', leave: 'encash', loans: 'settle' }, assignment: { title: 'Accounts lead', orgUnitId: 'u2', branchId: 'b2' }, rowVersion: 4 });
  });

  it('a transfer that leaves open items is not offered for saving and the items are listed', async () => {
    profileServer((_m, url) => (url.endsWith('/transfer/check') ? transferCheck({ impact: impact({ openItems: ['errors.hrm.transfer.open_items'] }) }) : url.includes(SECOND) ? json({ items: [{ id: 'x2', companyId: SECOND, code: 'X', nameI18n: { en: 'Only one' }, isActive: true }], next: null }) : null));
    show(<Routes><Route path="/*" element={<EmployeesScreen />} /></Routes>, company2(), '/e1');
    await userEvent.click(await screen.findByRole('tab', { name: 'Timeline' }));
    await userEvent.click(await screen.findByRole('button', { name: 'Transfer' }));
    const dialog = await screen.findByRole('dialog', { name: 'Transfer to another company' });
    await pick(/Receiving company/, 'Second company');
    const day = within(dialog).getByRole('group', { name: /First day in the new company/ });
    await userEvent.type(within(day).getByRole('spinbutton', { name: /^day,/i }), '01');
    await userEvent.type(within(day).getByRole('spinbutton', { name: /^month,/i }), '01');
    await userEvent.type(within(day).getByRole('spinbutton', { name: /^year,/i }), '2099');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Next' }));
    await pick(/Unit/, 'Only one');
    await pick(/Branch/, 'Only one');
    await userEvent.type(within(dialog).getByRole('textbox', { name: /^Title/ }), 'Lead');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Next' }));
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Next' }));
    expect(await within(dialog).findByText(/These open items stop the transfer/)).toBeTruthy();
    expect((within(dialog).getByRole('button', { name: 'Transfer' }) as HTMLButtonElement).disabled).toBe(true);
  });

  it('a former employee offers "Rehire", a current one does not', async () => {
    profileServer(undefined, 'separated');
    open([...HR, 'hrm.employments.create']);
    await userEvent.click(await screen.findByRole('tab', { name: 'Timeline' }));
    expect(await screen.findByRole('button', { name: 'Rehire' })).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Change' })).toBeNull();
  });
});

describe('FR-HRM-EMP-18 the duplicate review queue', () => {
  const pair = (o: Record<string, unknown> = {}) => ({
    id: 'd1', matchKind: 'name_and_birth_date', source: 'import', status: 'open', createdAt: '2026-12-01T05:00:00Z', rowVersion: 3,
    person: { id: 'p2', personNo: 'P-2', name: 'Ali Khan' }, other: { id: 'p1', personNo: 'P-1', name: 'Ali Khan' }, ...o,
  });
  const queue = (items: unknown[], extra: (m: string, u: string) => Response | null = () => null) => serve((m, url) => {
    const own = extra(m, url);
    if (own) return own;
    if (url.startsWith('/api/hrm/duplicates')) return json({ items, next: null });
    if (url.startsWith('/api/hrm/persons/')) return json({ id: 'p1', personNo: 'P-1', firstName: 'Ali', lastName: 'Khan', dateOfBirth: '1990-04-02', gender: 'male', rowVersion: 1 });
    return json({ items: [], next: null });
  });
  const READ = ['hrm.person_duplicate_cases.read', 'hrm.person_duplicate_cases.update', 'hrm.persons.merge'];

  it('shows the pair side by side and "Not a duplicate" sends the case\'s row version and the note', async () => {
    queue([pair()], (m, u) => (m === 'POST' && u.endsWith('/distinct') ? json({ id: 'd1', rowVersion: 4 }) : null));
    show(<DuplicatesScreen />, shell(READ));
    expect(await screen.findByText('Newer record')).toBeTruthy();
    expect(screen.getByText('Record on file')).toBeTruthy();
    expect(screen.getByText('Found by an import')).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: 'Not a duplicate' }));
    const dialog = await screen.findByRole('dialog');
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Note/ }), 'Twins');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Not a duplicate' }));
    await vi.waitFor(() => expect(sent.some((c) => c.url === '/api/hrm/duplicates/d1/distinct')).toBe(true));
    expect(sent.find((c) => c.url === '/api/hrm/duplicates/d1/distinct')!.body).toEqual({ rowVersion: 3, note: 'Twins' });
  });

  it('merge keeps the chosen record, needs a reason, and says when it was sent for approval', async () => {
    queue([pair()], (m, u) => (m === 'POST' && u.endsWith('/merge') ? json({ status: 'pending' }, 202) : null));
    show(<DuplicatesScreen />, shell(READ));
    await userEvent.click(await screen.findByRole('button', { name: 'Merge' }));
    const dialog = await screen.findByRole('dialog', { name: 'Merge the two records' });
    await userEvent.click(within(dialog).getByRole('button', { name: 'Merge' }));
    expect(await within(dialog).findByText('This is needed.')).toBeTruthy();
    await userEvent.click(within(dialog).getByRole('radio', { name: 'Ali Khan (P-2)' }));
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Reason/ }), 'Same person');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Merge' }));
    await vi.waitFor(() => expect(sent.some((c) => c.url === '/api/hrm/persons/p1/merge')).toBe(true)); // the other record (P-1) is retired into the kept one (P-2)
    expect(sent.find((c) => c.url === '/api/hrm/persons/p1/merge')!.body).toEqual({ intoPersonId: 'p2', reason: 'Same person' });
    expect(await screen.findByText('The merge was sent for approval.')).toBeTruthy();
  });

  it('does not name a person outside the reviewer\'s records and offers no decision for that pair; an empty queue says so', async () => {
    queue([pair({ other: null })]);
    show(<DuplicatesScreen />, shell(READ));
    expect(await screen.findByText('A person outside your records')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Merge' })).toBeNull();
    cleanup();
    queue([]);
    show(<DuplicatesScreen />, shell(READ));
    expect(await screen.findByText('Nothing to review')).toBeTruthy();
    cleanup();
    show(<DuplicatesScreen />, shell([]));
    expect(await screen.findByText('You may not see the duplicate review queue.')).toBeTruthy();
  });
});

describe('FR-HRM-EMP-17 the user link', () => {
  it('links a user from the employee profile with the employment\'s row version and shows the server\'s refusal in words', async () => {
    profileServer((m, url) => {
      if (m === 'PUT' && url.endsWith('/user')) return problem('errors.hrm.employment.own_user', 409);
      if (url.startsWith('/api/iam/people-lookup')) return json([{ id: 'u7', displayName: 'Sana Malik', username: 'sana' }]);
      return null;
    });
    open([...HR, 'hrm.employments.link_user']);
    await userEvent.click(await screen.findByRole('tab', { name: 'Employment' }));
    await userEvent.click(await screen.findByRole('button', { name: 'Link' }));
    const dialog = await screen.findByRole('dialog', { name: 'Link a user to this employee' });
    await userEvent.type(within(dialog).getByRole('combobox', { name: /User/ }), 'sa');
    await userEvent.click(await screen.findByRole('option', { name: /Sana Malik/ }));
    await userEvent.click(within(dialog).getByRole('button', { name: 'Link' }));
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'PUT' && c.url === '/api/hrm/employments/e1/user')).toBe(true));
    expect(sent.find((c) => c.method === 'PUT')!.body).toEqual({ userId: 'u7', rowVersion: 4 });
  });

  it('without the link permission there is no link button', async () => {
    profileServer();
    open(HR);
    await userEvent.click(await screen.findByRole('tab', { name: 'Employment' }));
    await screen.findByText('Sign-in user');
    expect(screen.queryByRole('button', { name: 'Link' })).toBeNull();
  });
});

describe('FR-HRM-EMP-07 the employee import entry', () => {
  const types = [{ code: 'hrm.employees', module: 'hrm', name: { en: 'Employees' }, permission: 'hrm.employments.create', canUpdate: false, canRun: true,
    columns: [{ name: 'first_name', field: 'person.firstName', type: 'text', required: true, label: { en: 'First name' }, lookup: null, options: null, example: 'Ali' }] }];

  it('says how duplicates and rollback work and lists the columns of the type', async () => {
    serve((_m, url) => (url.startsWith('/api/itg/imports/types') ? json(types) : json({})));
    show(<ImportEmployeesScreen />, shell(['hrm.employments.create', 'itg.imports.manage']));
    expect(await screen.findByText(/cannot be rolled back/)).toBeTruthy();
    const table = await screen.findByRole('table', { name: 'Columns of the file' });
    expect(within(table).getByText('first_name')).toBeTruthy();
    expect(within(table).getByText('First name')).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Open the import centre' })).toBeTruthy();
  });

  it('without the import centre permission it says so and offers no button', async () => {
    serve(() => json({}));
    show(<ImportEmployeesScreen />, shell(['hrm.employments.create']));
    expect(await screen.findByText('You may not use the import centre')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Open the import centre' })).toBeNull();
  });
});

describe('FR-KRN-LOC-01 the texts of part b', () => {
  it('Urdu has every English key and the same placeholders', () => {
    expect(Object.keys(ur).sort()).toEqual(Object.keys(en).sort());
    const holes = (text: string) => [...text.matchAll(/\{(\w+)[,}]/g)].map((m) => m[1]).sort();
    for (const [key, value] of Object.entries(en)) expect(holes(ur[key as keyof typeof ur])).toEqual(holes(value));
  });
});
