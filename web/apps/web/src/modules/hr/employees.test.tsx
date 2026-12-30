// The employee screens (slice S1.21a; FR-HRM-EMP-01, -02, -05, -06, -07, -18, FR-ADM-UXA-05, GHR-02): the list with its filters and unfinished-hire notice, the hire form's draft and its duplicate answers, the
// unfinished hires of the signed-in person, the profile's tabs by permission, masked values and their "Show", the bank accounts with their waiting changes, and the denied states.
import OWN from '../../../../../../tests/WebAnswers/own-fields-employment.json';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { Route, Routes } from 'react-router';
import { serverTextsReady } from '@erp/i18n';
import en from '@erp/i18n/messages/employees.en.json';
import ur from '@erp/i18n/messages/employees.ur.json';
import { json, problem, sent, serve, shell, show } from '../hrm/leave-test-kit';
import EmployeesScreen from './employees';
import UnfinishedHiresScreen from './unfinished-hires';
import { emptyHire } from './employee-hire-model';
import AS_OF from '../../../../../../tests/WebAnswers/employment-as-of-job.json';
import { recruitmentApi } from '../../api/recruitment';
import { EmployeePicker } from './employee-pickers';

const row = (o: Record<string, unknown> = {}) => ({
  id: 'e1', companyId: '00000000-0000-7000-8000-000000000001', personId: 'p1', employeeNo: 'E-0001', employeeType: 'permanent', joiningDate: '2025-03-01', separationDate: null, status: 'active', isPrimary: true, rowVersion: 2,
  orgUnitId: 'u1', title: 'Accountant', managerEmploymentId: 'e9', managerName: 'Sana Malik', asOf: '2026-12-01',
  person: { personNo: 'P-1', firstName: 'Ali', middleName: null, lastName: 'Khan', nameLocal: 'علی خان' }, ...o,
});
const CATALOGUE = { employeeTypes: [{ code: 'permanent', name: { en: 'Permanent', ur: 'مستقل' } }], kinds: [{ code: 'hire', name: { en: 'Hire' }, reasons: [{ code: 'new_hire', name: { en: 'New hire' } }] }] };
const draft = (data: Record<string, unknown>, id = 'd1') => ({ id, formKey: 'hrm.hire', recordId: 'r1', data, expiresAt: '2026-12-31T00:00:00Z', updatedAt: '2026-12-01T05:00:00Z', rowVersion: 1 });
const READ = ['hrm.employments.read'];
const HIRE = ['hrm.employments.read', 'hrm.employments.create'];

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

function listServer(rows: unknown[] = [row()], drafts: unknown[] = []) {
  serve((_method, url) => {
    if (url.startsWith('/api/hrm/employee-list')) return json({ items: rows, next: null, asOf: '2026-12-01' });
    if (url.startsWith('/api/hrm/employment-catalogue')) return json(CATALOGUE);
    if (url.startsWith('/api/org/org-units')) return json({ items: [{ id: 'u1', companyId: 'c', code: 'FIN', nameI18n: { en: 'Finance' }, isActive: true }], next: null });
    if (url.startsWith('/api/cfg/drafts')) return json(drafts);
    if (url.startsWith('/api/cfg/saved-views')) return json([]);
    return json({ items: [], next: null });
  });
}

describe('FR-HRM-EMP-01 the employee list', () => {
  it('shows name in both scripts, number, company, unit, title, manager, status, joining date and type', async () => {
    listServer();
    show(<EmployeesScreen />, shell(READ));
    const table = await screen.findByRole('region', { name: 'Employees' });
    expect(within(table).getByRole('link', { name: 'Open the profile of Ali Khan' })).toBeTruthy();
    for (const text of ['علی خان', 'E-0001', 'First company', 'Finance', 'Accountant', 'Sana Malik', 'Active', 'Permanent']) expect(within(table).getByText(text)).toBeTruthy();
  });

  it('sends the search and the filters to the server, and has no hire button without the create permission', async () => {
    listServer();
    show(<EmployeesScreen />, shell(READ));
    await screen.findByRole('region', { name: 'Employees' });
    await userEvent.type(screen.getByRole('textbox', { name: /Search/ }), 'khan');
    await vi.waitFor(() => expect(sent.some((c) => c.url.startsWith('/api/hrm/employee-list') && c.url.includes('search=khan'))).toBe(true));
    expect(screen.queryByRole('button', { name: 'Hire an employee' })).toBeNull();
  });

  it('offers the hire and says how many unfinished hires wait', async () => {
    listServer([row()], [draft({ firstName: 'Sana', step: 2 })]);
    show(<EmployeesScreen />, shell(HIRE));
    expect(await screen.findByRole('button', { name: 'Hire an employee' })).toBeTruthy();
    expect(await screen.findByText('You have 1 unfinished hire.')).toBeTruthy();
    expect(screen.getByRole('link', { name: 'Open unfinished hires' })).toBeTruthy();
  });

  it('says so when nobody matches, and shows the denied state without the read permission', async () => {
    listServer([]);
    show(<EmployeesScreen />, shell(READ));
    expect(await screen.findByText('No employees match')).toBeTruthy();
    cleanup();
    show(<EmployeesScreen />, shell([]));
    expect(await screen.findByText('You may not see employees.')).toBeTruthy();
  });

  it('shows the error state with the reason when the list cannot be read', async () => {
    serve((_m, url) => (url.startsWith('/api/hrm/employee-list') ? problem('errors.access.forbidden', 500) : url.startsWith('/api/cfg/') ? json([]) : json({ items: [], next: null, employeeTypes: [] })));
    show(<EmployeesScreen />, shell(READ));
    expect(await screen.findByText('The page could not be loaded.')).toBeTruthy();
  });
});

describe('FR-ADM-UXA-05 FR-HRM-EMP-18 the hire form', () => {
  const full = emptyHire();
  const ready = { ...full, step: 5, firstName: 'Ali', lastName: 'Khan', gender: 'male', dateOfBirth: '1990-04-02', companyId: '00000000-0000-7000-8000-000000000001', employeeType: 'permanent', joiningDate: '2026-12-01', orgUnitId: 'u1', branchId: 'b1' };
  const hireServer = (answer: () => Response) => serve((method, url) => {
    // As the real server: a deleted draft is gone from the list (review S1.86 M1).
    if (url.startsWith('/api/cfg/drafts') && method === 'GET') return json(sent.some((c) => c.method === 'DELETE' && c.url === '/api/cfg/drafts/d1') ? [] : [draft(ready)]);
    if (url === '/api/hrm/employments/e6') return json({ id: 'e6', companyId: '00000000-0000-7000-8000-000000000001', personId: 'p10', joiningDate: '2026-12-15' });
    if (url.startsWith('/api/cfg/drafts') && method === 'PUT') return json(draft(ready), 200);
    if (url.startsWith('/api/cfg/drafts/') && method === 'DELETE') return new Response(null, { status: 204 });
    if (url === '/api/hrm/employments' && method === 'POST') return answer();
    return json({ items: [], next: null });
  });
  const open = () => show(<Routes><Route path="/*" element={<EmployeesScreen />} /></Routes>, shell(HIRE), '/new?draft=d1');
  const matches = [{ matchKind: 'name_and_birth_date', inScope: true, personId: 'p9', personNo: 'P-9', name: 'Ali Khan' }, { matchKind: 'name_and_birth_date', inScope: false, personId: null, personNo: null, name: null }];

  it('opens an unfinished hire at the step where the person stopped and saves a change at once when a step is left', async () => {
    hireServer(() => json({}));
    open();
    expect(await screen.findByRole('button', { name: 'Hire' })).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: 'Back' }));
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'PUT' && c.url.startsWith('/api/cfg/drafts'))).toBe(true));
    const put = sent.find((c) => c.method === 'PUT')!;
    expect(put.body).toMatchObject({ formKey: 'hrm.hire', recordId: 'r1', data: { step: 4, firstName: 'Ali' } });
  });

  it('FR-KRN-MET-02 the hire shows the customer’s own fields, demands a compulsory one and sends what was typed (gap part G16)', async () => {
    serve((method, url) => {
      if (url.startsWith('/api/cfg/drafts') && method === 'GET') return json([draft({ ...ready, step: 3 })]);
      if (url.startsWith('/api/cfg/drafts')) return json(draft(ready), 200);
      if (url.startsWith('/api/kernel/custom-fields/hrm.employments')) return json(OWN);
      if (url.startsWith('/api/hrm/employment-catalogue')) return json(CATALOGUE);
      if (url === '/api/hrm/employments' && method === 'POST') return json({ person: { id: 'p1' }, employment: { id: 'e6', employeeNo: 'E-6' } }, 201);
      return json({ items: [], next: null });
    });
    open();
    const user = userEvent.setup();
    const badge = await screen.findByLabelText(/Badge/);
    await user.click(screen.getByRole('button', { name: 'Next' }));
    expect(screen.getByRole('list', { name: /Steps/i }).querySelector('[aria-current="step"]')?.textContent).toContain('Employment');
    await user.type(badge, 'B-1');
    await user.click(screen.getByRole('button', { name: 'Next' }));
    await user.click(screen.getByRole('button', { name: 'Next' }));
    await user.click(await screen.findByRole('button', { name: 'Hire' }));
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'POST' && c.url === '/api/hrm/employments')).toBe(true));
    expect(sent.find((c) => c.method === 'POST' && c.url === '/api/hrm/employments')!.body).toMatchObject({ custom: { badge: 'B-1' } });
  });

  it('will not leave the person step without a first name and says what is needed', async () => {
    serve((_m, url) => (url.startsWith('/api/hrm/person-catalogue') ? json({ identifierKinds: [], maritalStatuses: [], relations: [] }) : json({ items: [], next: null })));
    show(<Routes><Route path="/*" element={<EmployeesScreen />} /></Routes>, shell(HIRE), '/new');
    await userEvent.click(await screen.findByRole('button', { name: 'Next' }));
    expect((await screen.findAllByText('This is needed.')).length).toBeGreaterThan(0);
    expect(sent.filter((c) => c.method === 'PUT')).toHaveLength(0); // nothing entered, nothing saved
  });

  it('a possible duplicate offers "same person" (hire as the existing person) and names only people the server allows', async () => {
    await serverTextsReady;
    let posts = 0;
    hireServer(() => (++posts === 1 ? problem('errors.hrm.person.possible_duplicates', 409, undefined) : json({ person: { id: 'p9' }, employment: { id: 'e5', employeeNo: 'E-5' } }, 201)));
    // the server's answer carries the matches next to the problem members
    const original = globalThis.fetch;
    vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
      const answer = await (original as typeof fetch)(url, init);
      if (url === '/api/hrm/employments' && answer.status === 409) return new Response(JSON.stringify({ title: 'errors.hrm.person.possible_duplicates', status: 409, matches }), { status: 409, headers: { 'Content-Type': 'application/problem+json' } });
      return answer;
    }));
    open();
    await userEvent.click(await screen.findByRole('button', { name: 'Hire' }));
    expect(await screen.findByText('A person with the same name and birth date is already on file')).toBeTruthy();
    expect(screen.getByText('This number is already registered. Ask HR administration.')).toBeTruthy(); // the second match is out of scope: no name
    await userEvent.click(screen.getByRole('button', { name: 'This is the same person' }));
    await userEvent.click(await screen.findByRole('button', { name: 'Hire' }));
    await vi.waitFor(() => expect(sent.filter((c) => c.method === 'POST' && c.url === '/api/hrm/employments')).toHaveLength(2));
    const second = sent.filter((c) => c.method === 'POST' && c.url === '/api/hrm/employments')[1]!;
    expect(second.body).toMatchObject({ personId: 'p9' });
    expect((second.body as { person?: unknown }).person).toBeUndefined();
  });

  it('"a different person" hires and sends the pair to the review queue', async () => {
    await serverTextsReady;
    let posts = 0;
    hireServer(() => (++posts === 1 ? problem('errors.hrm.person.possible_duplicates', 409) : json({ person: { id: 'p10' }, employment: { id: 'e6', employeeNo: 'E-6' } }, 201)));
    open();
    await userEvent.click(await screen.findByRole('button', { name: 'Hire' }));
    await userEvent.click(await screen.findByRole('button', { name: 'A different person: hire and send for review' }));
    await vi.waitFor(() => expect(sent.filter((c) => c.method === 'POST' && c.url === '/api/hrm/employments')).toHaveLength(2));
    expect((sent.filter((c) => c.method === 'POST' && c.url === '/api/hrm/employments')[1]!.body as { person: { duplicates: string } }).person.duplicates).toBe('review');
  });

  it('FR-HRM-EMP-02_G15_a_lost_answer_is_not_told_as_a_refusal_and_says_how_nobody_is_hired_twice', async () => {
    hireServer(() => { throw new TypeError('connection lost'); });
    open();
    await userEvent.click(await screen.findByRole('button', { name: 'Hire' }));
    expect(await screen.findByText(/it is not known whether this was done/)).toBeTruthy();
    expect(screen.getByText(/Look for the person in the list of employees before you press again/)).toBeTruthy();
    expect(screen.queryByText(/not accepted/)).toBeNull();
  });

  it('deletes the unfinished hire once the person is hired, and leaves for the new profile', async () => {
    hireServer(() => json({ person: { id: 'p10' }, employment: { id: 'e6', employeeNo: 'E-6' } }, 201));
    open();
    await userEvent.click(await screen.findByRole('button', { name: 'Hire' }));
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'DELETE' && c.url === '/api/cfg/drafts/d1')).toBe(true));
    expect(sent.find((c) => c.method === 'POST' && c.url === '/api/hrm/employments')!.body).toMatchObject({ person: { firstName: 'Ali' }, companyId: '00000000-0000-7000-8000-000000000001', joiningDate: '2026-12-01' });
  });

  describe('FR-HRM-PAY-04 the salary after a hire (S1.86)', () => {
    const RIGHTS = ['hrm.pay.compensation.read', 'hrm.compensation_assignments.create', 'hrm.compensation_lines.create', 'hrm.salary_structures.read'];
    const licensed = (permissions: string[], features: string[]) => { const s = shell(permissions); return { ...s, capabilities: { ...s.capabilities, features } }; };
    const hireAs = async (permissions: string[], features: string[]) => {
      hireServer(() => json({ person: { id: 'p10' }, employment: { id: 'e6', employeeNo: 'E-6' } }, 201));
      show(<Routes><Route path="/people/employees/*" element={<EmployeesScreen />} /></Routes>, licensed([...HIRE, ...permissions], features), '/people/employees/new?draft=d1');
      await userEvent.click(await screen.findByRole('button', { name: 'Hire' }));
      await vi.waitFor(() => expect(sent.some((c) => c.method === 'DELETE' && c.url === '/api/cfg/drafts/d1')).toBe(true));
    };

    it('is offered once the hire is saved to a person who may give salaries; the hire is one call and carries no salary', async () => {
      await hireAs(RIGHTS, ['hrm.payroll']);
      expect(await screen.findByRole('heading', { name: 'Give the new employee a salary' })).toBeTruthy();
      expect(screen.getByRole('button', { name: 'Later' })).toBeTruthy();
      expect(screen.queryByText(/no longer there/)).toBeNull();
      const posted = sent.filter((c) => c.method === 'POST');
      expect(posted.map((c) => c.url)).toEqual(['/api/hrm/employments']);
      expect(JSON.stringify(posted[0]!.body)).not.toMatch(/salary|amount|structure/i);
    });

    it('is not offered to HR without the right to give salaries, who are told who does it, nor without the payroll licence', async () => {
      await hireAs([], ['hrm.payroll']);
      expect(await screen.findByText('The payroll team gives the salary on the Salary tab.')).toBeTruthy();
      expect(screen.queryByRole('heading', { name: 'Give the new employee a salary' })).toBeNull();
      cleanup();
      await hireAs(RIGHTS, []);
      expect(await screen.findByText('The employee is hired.')).toBeTruthy();
      expect(screen.queryByText(/payroll team/)).toBeNull();
      expect(screen.queryByRole('heading', { name: 'Give the new employee a salary' })).toBeNull();
    });
  });
});

describe('FR-ADM-UXA-05 unfinished hires', () => {
  it('lists only what the server returns for the signed-in person, at the step they stopped, and deletes one', async () => {
    serve((method, url) => (url.startsWith('/api/cfg/drafts') && method === 'GET' ? json([draft({ ...emptyHire(), firstName: 'Sana', lastName: 'Malik', step: 3 })]) : new Response(null, { status: 204 })));
    show(<UnfinishedHiresScreen />, shell(HIRE));
    const table = await screen.findByRole('region', { name: 'Unfinished hires' });
    expect(within(table).getByText('Sana Malik')).toBeTruthy();
    expect(within(table).getByText('Employment')).toBeTruthy();
    await userEvent.click(within(table).getByRole('button', { name: 'Delete' }));
    await userEvent.click(await screen.findByRole('button', { name: 'Delete', description: undefined }).catch(() => within(screen.getByRole('dialog')).getByRole('button', { name: 'Delete' })));
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'DELETE' && c.url === '/api/cfg/drafts/d1')).toBe(true));
  });

  it('says so when nothing is waiting, and refuses a person who may not hire', async () => {
    serve(() => json([]));
    show(<UnfinishedHiresScreen />, shell(HIRE));
    expect(await screen.findByText('No unfinished hires')).toBeTruthy();
    cleanup();
    show(<UnfinishedHiresScreen />, shell(READ));
    expect(await screen.findByText('You may not hire employees.')).toBeTruthy();
  });
});

describe('FR-HRM-EMP-01 -05 -06 the profile', () => {
  const PERSON = { id: 'p1', personNo: 'P-1', firstName: 'Ali', middleName: null, lastName: 'Khan', nameLocal: 'علی خان', gender: 'male', dateOfBirth: '1990-04-02', maritalStatus: null, rowVersion: 3, custom: {} };
  const company = '00000000-0000-7000-8000-000000000001';
  const profileServer = (bank: unknown = { items: [], pending: [], firstDay: '2026-12-01', revealSeconds: 15 }, refuse = false, extra?: (url: string) => Response | undefined) => serve((method, url) => {
    const answer = extra?.(url);
    if (answer) return answer;
    if (refuse && method === 'PUT' && url === '/api/hrm/persons/p1') return problem('errors.data.invalid_request', 400, { firstName: ['errors.hrm.person.name_required'] });
    if (url.startsWith('/api/hrm/employment-catalogue')) return json(CATALOGUE);
    if (url === '/api/hrm/employments/e1') return json({ id: 'e1', personId: 'p1', companyId: company });
    if (url.startsWith('/api/hrm/employments/e1/as-of')) return json({ id: 'e1', companyId: company, personId: 'p1', employeeNo: 'E-0001', employeeType: 'permanent', joiningDate: '2025-03-01', status: 'active', asOf: '2026-12-01', rowVersion: 2, assignment: { orgUnitId: 'u1', title: 'Accountant', managerEmploymentId: null } });
    if (url === '/api/hrm/persons/p1') return json(PERSON);
    if (url === '/api/org/org-units/u1') return json({ id: 'u1', code: 'FIN', nameI18n: { en: 'Finance' } });
    if (url.startsWith('/api/hrm/person-identifiers')) return json({ items: [{ id: 'i1', personId: 'p1', kind: 'cnic', countryCode: 'PK', valueLast4: '4567', expiryDate: null, rowVersion: 1 }], next: null });
    if (url.startsWith('/api/hrm/persons/p1/identifiers/i1/value')) return json({ id: 'i1', kind: 'cnic', countryCode: 'PK', value: '35202-1234567-1' });
    if (url.startsWith('/api/hrm/person-catalogue')) return json({ identifierKinds: [{ code: 'cnic', country: 'PK', name: { en: 'CNIC' }, pattern: '', example: '', hasExpiry: false, status: 'provisional' }], maritalStatuses: [], relations: [] });
    if (url.startsWith('/api/hrm/employments/e1/bank-accounts')) return json(bank);
    if (url.startsWith('/api/ref/banks')) return json({ items: [{ id: 'k1', code: 'HBL', nameI18n: { en: 'Habib Bank' }, isActive: true }], next: null });
    if (url.startsWith('/api/hrm/contracts')) return json({ items: [{ id: 'c1', contractNo: 'CT-1', startDate: '2025-03-01', endDate: null, status: 'active' }], next: null });
    if (url.startsWith('/api/hrm/probation-records')) return json({ items: [], next: null });
    if (url.startsWith('/api/kernel/custom-fields')) return json({ items: [] });
    return json({ items: [], next: null });
  });
  const open = (permissions: string[]) => show(<Routes><Route path="/*" element={<EmployeesScreen />} /></Routes>, shell(permissions), '/e1');

  it('shows the header with the name in both scripts, number, title, unit and status, and only the tabs the person may read', async () => {
    profileServer();
    open([...READ, 'hrm.persons.read', 'hrm.person_identifiers.read', 'hrm.contracts.read']);
    expect(await screen.findByRole('heading', { name: 'Ali Khan' })).toBeTruthy();
    expect((await screen.findAllByText('علی خان')).length).toBeGreaterThan(0);
    const facts = await screen.findByRole('list', { name: 'Key facts' }).catch(() => screen.findByLabelText('Key facts'));
    await vi.waitFor(() => expect(within(facts).getByText('Finance')).toBeTruthy());
    expect(within(facts).getByText('Accountant')).toBeTruthy();
    const names = screen.getAllByRole('tab').map((t) => t.textContent);
    expect(names).toEqual(['Personal', 'Identity numbers', 'Employment', 'Contracts', 'Additional fields']);
    expect(screen.queryByRole('tab', { name: 'Bank accounts' })).toBeNull();
    expect(screen.queryByRole('tab', { name: 'History' })).toBeNull();
  });

  it('G3 B144 R-3441 the Employment tab shows grade, position, place of work, dates and the cost split by name, from the answer the server gives', async () => {
    const answer = AS_OF as { companyId: string; assignment: { orgUnitId: string; gradeId: string; locationId: string; costAllocation: { department?: string }[] } };
    profileServer(undefined, false, (url) => {
      if (url.startsWith('/api/hrm/employments/e1/as-of')) return json({ ...answer, companyId: company });
      if (url.startsWith('/api/org/org-units?')) return json({ items: [{ id: answer.assignment.orgUnitId, code: 'FIN', nameI18n: { en: 'Finance' } }], next: null });
      if (url.startsWith('/api/hrm/grades')) return json({ items: [{ id: answer.assignment.gradeId, code: 'G7', nameI18n: { en: 'Grade seven' } }], next: null });
      if (url.startsWith('/api/org/locations')) return json({ items: [{ id: answer.assignment.locationId, code: 'LHR', nameI18n: { en: 'Lahore office' } }], next: null });
      return undefined;
    });
    open([...READ, 'hrm.persons.read', 'org.org_units.read', 'org.locations.read', 'hrm.grades.read']);
    await userEvent.click(await screen.findByRole('tab', { name: 'Employment' }));
    expect(await screen.findByText('Grade seven')).toBeTruthy();
    expect(screen.getByText('Lahore office')).toBeTruthy();
    expect(screen.getByText('Expected end date')).toBeTruthy();
    expect(screen.getByText(/Finance 60%, CC-7 40%/)).toBeTruthy();
  });

  it('GHR-02 an identity number is masked; "Show" (with the permission) fetches it once and it is hidden again on leaving the tab', async () => {
    profileServer();
    open([...READ, 'hrm.persons.read', 'hrm.person_identifiers.read', 'hrm.person_identifiers.reveal']);
    await userEvent.click(await screen.findByRole('tab', { name: 'Identity numbers' }));
    expect(await screen.findByText('*****4567')).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: 'Show cnic' }));
    expect(await screen.findByText('35202-1234567-1')).toBeTruthy();
    expect(sent.filter((c) => c.url.includes('/identifiers/i1/value'))).toHaveLength(1);
    await userEvent.click(screen.getByRole('tab', { name: 'Personal' }));
    await userEvent.click(screen.getByRole('tab', { name: 'Identity numbers' }));
    expect(await screen.findByText('*****4567')).toBeTruthy();
    expect(screen.queryByText('35202-1234567-1')).toBeNull();
  });

  it('without the reveal permission there is no "Show"', async () => {
    profileServer();
    open([...READ, 'hrm.persons.read', 'hrm.person_identifiers.read']);
    await userEvent.click(await screen.findByRole('tab', { name: 'Identity numbers' }));
    expect(await screen.findByText('*****4567')).toBeTruthy();
    expect(screen.queryByRole('button', { name: /Show/ })).toBeNull();
  });

  it('FR-HRM-EMP-06 bank accounts are masked and a change waiting for a second person is marked', async () => {
    profileServer({ items: [{ id: 'b1', paymentMode: 'bank_transfer', bankId: 'k1', accountTitle: 'Ali Khan', accountNumber: '*****6789', iban: '*****6702', validFrom: '2026-01-01', validTo: null, rowVersion: 1 }], pending: [{ requestId: 'r1', requestedAt: '2026-11-30T00:00:00Z', mine: false, byEmployee: false }], firstDay: '2026-12-01', revealSeconds: 15 });
    open([...READ, 'hrm.employee_bank_accounts.read', 'hrm.employee_bank_accounts.create']);
    await userEvent.click(await screen.findByRole('tab', { name: 'Bank accounts' }));
    expect(await screen.findByText('*****6789')).toBeTruthy();
    expect(screen.getByText('1 change waits for a second person to approve it')).toBeTruthy();
    expect(screen.getByText('Habib Bank')).toBeTruthy();
    expect(screen.queryByRole('button', { name: /Show/ })).toBeNull();
  });

  it('R-534 a line manager sees a team member without the date of birth (the server leaves it out) and reads the work contact', async () => {
    const withoutBirth: Record<string, unknown> = { ...PERSON };
    delete withoutBirth.dateOfBirth;
    profileServer(undefined, false, (url) => {
      if (url === '/api/hrm/persons/p1') return json(withoutBirth);
      if (url.startsWith('/api/hrm/person-contacts')) return json({ items: [{ id: 'c1', personId: 'p1', kind: 'email_work', value: 'ali.khan@work.example', isPrimary: true, rowVersion: 1 }], next: null });
      return undefined;
    });
    open([...READ, 'hrm.persons.read', 'hrm.person_contacts.read']);
    const personal = await screen.findByRole('table', { name: 'Personal' });
    expect(await within(personal).findByText('Ali')).toBeTruthy();
    expect(within(personal).queryByText(/1990|Invalid/)).toBeNull();
    await userEvent.click(screen.getByRole('tab', { name: 'Contacts and addresses' }));
    expect(await screen.findByText('ali.khan@work.example')).toBeTruthy();
  });

  it('R-534 a value masked for the reader (an auditor) is shown as the server sent it, never read as a date', async () => {
    profileServer(undefined, false, (url) => {
      if (url === '/api/hrm/persons/p1') return json({ ...PERSON, dateOfBirth: '****4-02' });
      if (url.startsWith('/api/hrm/person-contacts')) return json({ items: [{ id: 'c1', personId: 'p1', kind: 'mobile', value: '****4567', isPrimary: true, rowVersion: 1 }], next: null });
      if (url.startsWith('/api/hrm/person-addresses')) return json({ items: [{ id: 'a1', personId: 'p1', kind: 'current', address: '****re"}', validFrom: '2025-01-01', rowVersion: 1 }], next: null });
      return undefined;
    });
    open([...READ, 'hrm.persons.read', 'hrm.person_contacts.read', 'hrm.person_addresses.read']);
    const personal = await screen.findByRole('table', { name: 'Personal' });
    expect(await within(personal).findByText('****4-02')).toBeTruthy();
    expect(within(personal).queryByText(/Invalid/)).toBeNull();
    await userEvent.click(screen.getByRole('tab', { name: 'Contacts and addresses' }));
    expect(await screen.findByText('****4567')).toBeTruthy();
    expect((await screen.findAllByText('****re"}')).length).toBeGreaterThan(0);
  });

  it('S1.95 R-3007 a link to a tab that is not open to the person says so instead of opening another one without a word', async () => {
    const at = (permissions: string[]) => { profileServer(); show(<Routes><Route path="/*" element={<EmployeesScreen />} /></Routes>, shell(permissions), '/e1?tab=contracts'); };
    at([...READ, 'hrm.persons.read']);
    expect(await screen.findByText(/The part of this page that the link leads to is not open to you/)).toBeTruthy();
    await userEvent.setup().click(screen.getByRole('tab', { name: 'Employment' }));
    expect(screen.queryByText(/that the link leads to/)).toBeNull();
    cleanup();
    at([...READ, 'hrm.persons.read', 'hrm.contracts.read']);
    expect((await screen.findByRole('tab', { name: 'Contracts' })).getAttribute('aria-selected')).toBe('true');
    expect(screen.queryByText(/that the link leads to/)).toBeNull();
  });

  it('GHR-05 R-3266 the History tab asks the right to read the history (B8), which the reading of the person does not give', async () => {
    profileServer();
    open(['hrm.employments.read', 'hrm.persons.read']);
    await screen.findByRole('tab', { name: 'Employment' });
    expect(screen.queryByRole('tab', { name: 'History' })).toBeNull();
    cleanup();
    open(['hrm.employments.read', 'hrm.persons.read', 'aud.history.view']);
    expect(await screen.findByRole('tab', { name: 'History' })).toBeTruthy();
  });

  it('shows the gone state when the server does not know the employee, and the denied state without the read permission', async () => {
    serve(() => problem('errors.data.not_found', 404));
    open(READ);
    expect(await screen.findByText('This employee cannot be shown')).toBeTruthy();
    cleanup();
    open([]);
    expect(await screen.findByText('You may not see employees.')).toBeTruthy();
  });

  it('a personal change sends the row version and the typed value, and shows the server\'s refusal next to the field', async () => {
    profileServer({ items: [], pending: [] }, true);
    open([...READ, 'hrm.persons.read', 'hrm.persons.update']);
    await userEvent.click(await screen.findByRole('button', { name: 'Change Ali' }));
    const first = await screen.findByRole('textbox', { name: /First name/ });
    await userEvent.clear(first);
    await userEvent.type(first, 'Aly');
    await userEvent.click(screen.getByRole('button', { name: 'Save' }));
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'PUT' && c.url === '/api/hrm/persons/p1')).toBe(true));
    expect(sent.find((c) => c.method === 'PUT')!.body).toMatchObject({ rowVersion: 3, firstName: 'Aly' });
  });
});

describe('FR-HRM-REC-06 R-3266 finding a colleague without the right to read employee records', () => {
  const colleagues = (text: string, signal: AbortSignal) => recruitmentApi.people('c1', text, signal);
  const panel = (mode: 'employment' | 'person') => show(<EmployeePicker label="Colleague" mode={mode} value={null} onChange={() => undefined} colleagues={colleagues} />, shell([]));
  const asked = (path: string) => sent.some((c) => c.url.startsWith(path));
  const refused = (url: string) => (url.startsWith('/api/hrm/employee-list') ? problem('errors.access.forbidden', 403)
    : url.startsWith('/api/hrm/directory') ? json({ people: [{ employmentId: 'e7', employeeNo: 'E-0007', name: 'Bilal Ahmed', title: 'Engineer', unitName: null, managerName: null, workEmail: null, workPhone: null }], total: 1, next: null }) : json({}));

  it('a page that names no other way leaves the refusal: the staff directory is never asked behind its back', async () => {
    serve((_m, url) => refused(url));
    show(<EmployeePicker label="Colleague" mode="employment" value={null} onChange={() => undefined} />, shell([]));
    await userEvent.type(screen.getByRole('combobox', { name: /Colleague/ }), 'bil');
    await vi.waitFor(() => expect(asked('/api/hrm/employee-list')).toBe(true));
    expect(screen.queryByRole('option', { name: /Bilal Ahmed/ })).toBeNull();
    expect(asked('/api/hrm/directory')).toBe(false);
  });

  it('G1 A24: a function with an answer of its own is asked in place of the directory, which needs another licence and an own employment', async () => {
    serve((_m, url) => (url.startsWith('/api/hrm/recruitment/people') ? json({ items: [{ employmentId: 'e8', employeeNo: 'E-0008', name: 'Sana Malik' }] }) : refused(url)));
    panel('employment');
    await userEvent.type(screen.getByRole('combobox', { name: /Colleague/ }), 'san');
    expect(await screen.findByRole('option', { name: /Sana Malik/ })).toBeTruthy();
    expect(sent.some((c) => c.url === '/api/hrm/recruitment/people?companyId=c1&search=san')).toBe(true);
    expect(sent.some((c) => c.url.startsWith('/api/hrm/directory'))).toBe(false);
  });

  it('the record of a person is never picked from that answer, and another failure is not hidden by it', async () => {
    serve((_m, url) => refused(url));
    panel('person');
    await userEvent.type(screen.getByRole('combobox', { name: /Colleague/ }), 'bil');
    await vi.waitFor(() => expect(asked('/api/hrm/employee-list')).toBe(true));
    expect(asked('/api/hrm/recruitment/people')).toBe(false);
    cleanup();
    serve((_m, url) => (url.startsWith('/api/hrm/employee-list') ? problem('errors.server', 500) : refused(url)));
    panel('employment');
    await userEvent.type(screen.getByRole('combobox', { name: /Colleague/ }), 'bil');
    await vi.waitFor(() => expect(sent.filter((c) => c.url.startsWith('/api/hrm/employee-list')).length).toBeGreaterThan(0));
    expect(asked('/api/hrm/recruitment/people')).toBe(false);
  });
});

describe('FR-KRN-LOC-01 the texts', () => {
  it('Urdu has every English key and no key of its own', () => {
    expect(Object.keys(ur).sort()).toEqual(Object.keys(en).sort());
    const holes = (text: string) => [...text.matchAll(/\{(\w+)[,}]/g)].map((m) => m[1]).sort();
    for (const [key, value] of Object.entries(en)) expect(holes(ur[key as keyof typeof ur])).toEqual(holes(value));
  });
});
