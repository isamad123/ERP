// Slice S1.87 (R-2427, R-2540 to R-2543): the pay group of an employee on the hire, change, correction, transfer, timeline and profile screens. Payroll pays nobody without one, so none of these screens leaves it out silently.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { Route, Routes } from 'react-router';
import { COMPANY, json, sent, serve, shell, show } from '../hrm/leave-test-kit';
import EmployeesScreen from './employees';
import { emptyHire } from './employee-hire-model';

const SECOND = '00000000-0000-7000-8000-000000000002';
const GROUPS = 'hrm.pay_groups.read';
const HR = ['hrm.employments.read', 'hrm.employment_events.read', 'hrm.employment_events.create', 'hrm.employments.transfer', 'hrm.employments.create', 'hrm.persons.read', 'hrm.persons.create'];
const WARNING = 'No pay group: payroll will not pay this employee until one is chosen.';
const group = (id: string, code: string, name: string, companyId: string, isActive = true) => ({ id, companyId, code, nameI18n: { en: name }, isActive });
const PAY_GROUPS = [group('g1', 'MON', 'Monthly staff', COMPANY), group('g2', 'WRK', 'Workers', COMPANY), group('g3', 'OLD', 'Old group', COMPANY, false), group('h1', 'KHI', 'Karachi staff', SECOND)];
const CATALOGUE = {
  employeeTypes: [{ code: 'permanent', name: { en: 'Permanent' } }],
  kinds: [
    { code: 'transfer', name: { en: 'Transfer' }, reasons: [{ code: 'business_need', name: { en: 'Business need' } }] },
    { code: 'data_correction', name: { en: 'Data correction' }, reasons: [{ code: 'entry_error', name: { en: 'Entry error' } }] },
    { code: 'hire', name: { en: 'Hire' }, reasons: [] },
  ],
};
const event = (id: string, kind: string, effectiveDate: string, assignment: Record<string, unknown>) => ({ id, kind, reasonCode: 'x', effectiveDate, status: 'effective', createdAt: `${effectiveDate}T08:00:00Z`, changes: { assignment }, replacedBy: null });
const EVENTS = [event('ev2', 'transfer', '2026-06-01', { pay_group_id: 'g2' }), event('ev1', 'hire', '2025-03-01', { title: 'Accountant', org_unit_id: 'u1', pay_group_id: 'g3' })];

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

const unit = (id: string, companyId: string, name: string) => ({ id, companyId, code: name.slice(0, 3).toUpperCase(), nameI18n: { en: name }, isActive: true });
const checked = (extra: Record<string, unknown> = {}) => json({ valid: true, needsApproval: false, status: 'effective', impact: { backdated: false, earliestDate: '2099-01-01', answers: [], flagged: [], terminationNeedsOverride: false, summary: 'hrm.impact.not_backdated' }, ...extra });

function server(assignment: Record<string, unknown>, draft?: unknown, status = 'active') {
  serve((method, url) => {
    const company = url.includes(SECOND) ? SECOND : COMPANY;
    if (url.startsWith('/api/hrm/pay-groups')) return json({ items: PAY_GROUPS.filter((g) => g.companyId === company), next: null });
    if (url.endsWith('/transfer/check')) return checked({ separationDate: '2098-12-31', carryOver: { service: 'keep', leave: 'carry', loans: 'settle' }, serviceStartDate: '2025-03-01' });
    if (url.endsWith('/check')) return checked();
    if (method === 'POST' && url === '/api/hrm/employments') return json({ person: { id: 'p10' }, employment: { id: 'e6', employeeNo: 'E-6' } }, 201);
    if (url.startsWith('/api/cfg/drafts')) return method === 'GET' ? json(draft && !sent.some((c) => c.method === 'DELETE') ? [draft] : []) : method === 'DELETE' ? new Response(null, { status: 204 }) : json(draft);
    if (url.startsWith('/api/hrm/employment-catalogue')) return json(CATALOGUE);
    if (url === '/api/hrm/employments/e1') return json({ id: 'e1', personId: 'p1', companyId: COMPANY, employeeNo: 'E-0001', userRef: null, rowVersion: 4 });
    if (url.startsWith('/api/hrm/employments/e1/as-of')) return json({ id: 'e1', companyId: COMPANY, personId: 'p1', employeeNo: 'E-0001', employeeType: 'permanent', joiningDate: '2025-03-01', status, asOf: '2026-12-01', rowVersion: 4, assignment: { orgUnitId: 'u1', title: 'Accountant', managerEmploymentId: null, ...assignment } });
    if (url.startsWith('/api/hrm/employments/e1/timeline')) return json({ employmentId: 'e1', items: EVENTS });
    if (url === '/api/hrm/persons/p1') return json({ id: 'p1', personNo: 'P-1', firstName: 'Ali', lastName: 'Khan', rowVersion: 1, custom: {} });
    if (url.startsWith('/api/org/org-units')) return json({ items: [unit(company === SECOND ? 'u2' : 'u1', company, company === SECOND ? 'Operations' : 'Finance')], next: null });
    if (url.startsWith('/api/org/branches')) return json({ items: [unit(company === SECOND ? 'b2' : 'b1', company, company === SECOND ? 'Karachi' : 'Head office')], next: null });
    return json({ items: [], next: null });
  });
}
const open = (permissions: string[], path = '/e1') => {
  const s = shell(permissions);
  s.me.companies.push({ id: SECOND, code: 'C2', name: { en: 'Second company' } });
  show(<Routes><Route path="/*" element={<EmployeesScreen />} /></Routes>, s, path);
};
const pick = async (name: RegExp, option: string) => { await userEvent.click(screen.getByRole('button', { name })); await userEvent.click(await screen.findByRole('option', { name: option })); };
const date = async (dialog: HTMLElement, name: RegExp, [d, m, y]: [string, string, string]) => {
  const day = within(dialog).getByRole('group', { name });
  await userEvent.type(within(day).getByRole('spinbutton', { name: /^day,/i }), d);
  await userEvent.type(within(day).getByRole('spinbutton', { name: /^month,/i }), m);
  await userEvent.type(within(day).getByRole('spinbutton', { name: /^year,/i }), y);
};
const bodyOf = (end: string) => sent.filter((c) => c.method === 'POST' && c.url.endsWith(end)).at(-1)!.body as { assignment: Record<string, unknown> };

describe('S1.87 FR-HRM-EMP-02 FR-HRM-PAY-01 the pay group in the hire form', () => {
  const hire = (extra: Record<string, unknown> = {}) => ({ id: 'd1', formKey: 'hrm.hire', recordId: 'r1', updatedAt: '2026-12-01T08:00:00Z',
    data: { ...emptyHire(), step: 2, firstName: 'Ali', lastName: 'Khan', gender: 'male', dateOfBirth: '1990-04-02', companyId: COMPANY, employeeType: 'permanent', joiningDate: '2026-12-01', orgUnitId: 'u1', branchId: 'b1', ...extra } });

  it('warns while none is chosen, offers the groups of the company that are in use, and hires with the chosen one', async () => {
    server({}, hire({ step: 5 }));
    open([...HR, GROUPS], '/new?draft=d1');
    await screen.findByRole('button', { name: 'Hire' });
    expect(await screen.findByText(WARNING)).toBeTruthy(); // the last look before the hire says it too
    for (let i = 0; i < 6 && !screen.queryByRole('button', { name: /^Pay group/ }) && !screen.queryByRole('button', { name: /Pay group/ }); i++) await userEvent.click(screen.getByRole('button', { name: 'Back' }));
    expect(screen.getByText(WARNING)).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: /Pay group/ }));
    expect((await screen.findAllByRole('option')).map((o) => o.textContent)).toEqual([expect.stringContaining('No pay group'), expect.stringContaining('Monthly staff'), expect.stringContaining('Workers')]);
    await userEvent.click(screen.getByRole('option', { name: 'Monthly staff' }));
    expect(screen.queryByText(WARNING)).toBeNull();
    for (let i = 0; i < 6 && !screen.queryByRole('button', { name: 'Hire' }); i++) await userEvent.click(screen.getByRole('button', { name: 'Next' }));
    expect(await screen.findByText('Monthly staff')).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: 'Hire' }));
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'POST' && c.url === '/api/hrm/employments')).toBe(true));
    expect(bodyOf('/employments').assignment).toMatchObject({ orgUnitId: 'u1', payGroupId: 'g1' });
  });

  it('a hire without one is saved without it (never refused), and a person who may not see the groups is told what follows', async () => {
    server({}, hire({ step: 5 }));
    open(HR, '/new?draft=d1');
    await userEvent.click(await screen.findByRole('button', { name: 'Hire' }));
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'POST' && c.url === '/api/hrm/employments')).toBe(true));
    expect(bodyOf('/employments').assignment).not.toHaveProperty('payGroupId');
    expect(sent.some((c) => c.url.startsWith('/api/hrm/pay-groups'))).toBe(false);
    cleanup();
    server({}, hire());
    open(HR, '/new?draft=d1');
    for (let i = 0; i < 6 && !screen.queryByText(/You may not see the pay groups/); i++) await userEvent.click(await screen.findByRole('button', { name: i % 2 ? 'Back' : 'Next' }));
    expect(screen.getByText(/You may not see the pay groups/)).toBeTruthy();
  });
});

describe('S1.87 FR-HRM-EMP-03 FR-HRM-PAY-01 the pay group in a change and a correction', () => {
  const dialogOf = async (button: string, name: string, row?: number) => {
    await userEvent.click(await screen.findByRole('tab', { name: 'Timeline' }));
    const list = await screen.findByRole('list', { name: 'Timeline' });
    await userEvent.click(row === undefined ? await screen.findByRole('button', { name: button }) : within(within(list).getAllByRole('listitem')[row]!).getByRole('button', { name: button }));
    return screen.findByRole('dialog', { name });
  };

  it('names the group of today; left alone nothing is sent, a chosen one is sent', async () => {
    server({ payGroupId: 'g1' });
    open([...HR, GROUPS]);
    const dialog = await dialogOf('Change', 'Change this employment');
    await pick(/Kind of change/, 'Transfer');
    expect(await within(dialog).findByText('Now: Monthly staff')).toBeTruthy();
    expect(within(dialog).queryByText(WARNING)).toBeNull();
    await pick(/Reason/, 'Business need');
    await date(dialog, /Effective date/, ['01', '01', '2099']);
    await userEvent.type(within(dialog).getByRole('textbox', { name: /^Title/ }), 'Lead');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Check the effect' }));
    await vi.waitFor(() => expect(sent.some((c) => c.url.endsWith('/events/check'))).toBe(true));
    expect(bodyOf('/events/check').assignment).toEqual({ title: 'Lead' });
    await pick(/Pay group/, 'Workers');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Check the effect' }));
    await vi.waitFor(() => expect(bodyOf('/events/check').assignment).toEqual({ title: 'Lead', payGroupId: 'g2' }));
  });

  it('says so when the person has no group today', async () => {
    server({ payGroupId: null });
    open([...HR, GROUPS]);
    const dialog = await dialogOf('Change', 'Change this employment');
    await pick(/Kind of change/, 'Transfer');
    expect(await within(dialog).findByText('Now: no pay group. Payroll pays nobody without one.')).toBeTruthy();
  });

  it('FR-XM-05 a correction keeps the recorded group, also one switched off since: it is shown, not sent, and cannot be taken away; another one is sent', async () => {
    server({ payGroupId: 'g2' });
    open([...HR, GROUPS]);
    const dialog = await dialogOf('Correct', 'Correct an earlier change', 1);
    await pick(/Reason/, 'Entry error');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Check the effect' }));
    await vi.waitFor(() => expect(sent.some((c) => c.url.endsWith('/events/check'))).toBe(true));
    expect(bodyOf('/events/check').assignment).toEqual({ title: 'Accountant', orgUnitId: 'u1' }); // the server keeps what is left out
    expect(within(dialog).queryByText(/^Now:/)).toBeNull();
    expect(within(dialog).queryByText(WARNING)).toBeNull();
    await userEvent.click(within(dialog).getByRole('button', { name: /Old group Pay group|Pay group/ }));
    expect((await screen.findAllByRole('option')).map((o) => o.textContent)).toEqual(['Old group', 'Monthly staff', 'Workers']);
    await userEvent.click(screen.getByRole('option', { name: 'Monthly staff' }));
    await userEvent.click(within(dialog).getByRole('button', { name: 'Check the effect' }));
    await vi.waitFor(() => expect(bodyOf('/events/check').assignment).toEqual({ title: 'Accountant', orgUnitId: 'u1', payGroupId: 'g1' }));
  });

  it('a correction of a hire without a group says so; a person who may not see the groups is not told of one that is there', async () => {
    const events = EVENTS.splice(0, 2, event('ev1', 'hire', '2025-03-01', { title: 'Accountant', org_unit_id: 'u1' }));
    try {
      server({ payGroupId: null });
      open([...HR, GROUPS]);
      expect(await within(await dialogOf('Correct', 'Correct an earlier change', 0)).findByText(WARNING)).toBeTruthy();
    } finally { EVENTS.splice(0, 1, ...events); }
    cleanup();
    server({ payGroupId: 'g2' });
    open(HR);
    expect(within(await dialogOf('Correct', 'Correct an earlier change', 1)).queryByText(/You may not see the pay groups/)).toBeNull();
  });
});

describe('S1.87 FR-XM-30 BR-01 the pay group of a transfer and a rehire', () => {
  it('a transfer offers the groups of the receiving company, drops what was chosen for another one, and the summary warns when none is chosen', async () => {
    server({ payGroupId: 'g1' });
    open([...HR, GROUPS]);
    await userEvent.click(await screen.findByRole('tab', { name: 'Timeline' }));
    await userEvent.click(await screen.findByRole('button', { name: 'Transfer' }));
    const dialog = await screen.findByRole('dialog', { name: 'Transfer to another company' });
    const next = () => userEvent.click(within(dialog).getByRole('button', { name: 'Next' }));
    await pick(/Receiving company/, 'Second company');
    await date(dialog, /First day in the new company/, ['01', '01', '2099']);
    await next();
    await pick(/Unit/, 'Operations');
    await pick(/Branch/, 'Karachi');
    await userEvent.type(within(dialog).getByRole('textbox', { name: /^Title/ }), 'Lead');
    expect(await within(dialog).findByText(WARNING)).toBeTruthy(); // the old company's group is never carried
    await userEvent.click(within(dialog).getByRole('button', { name: /Pay group/ }));
    expect((await screen.findAllByRole('option')).map((o) => o.textContent)).toEqual([expect.stringContaining('No pay group'), expect.stringContaining('Karachi staff')]);
    await userEvent.keyboard('{Escape}');
    await next();
    await within(dialog).findByRole('radio', { name: 'Settle the loans outside payroll' });
    await next();
    await within(dialog).findByText('What starts');
    expect(within(dialog).getByText(WARNING)).toBeTruthy();
    for (let i = 0; i < 3 && !within(dialog).queryByRole('button', { name: /Pay group/ }); i++) await userEvent.click(within(dialog).getByRole('button', { name: 'Back' }));
    await pick(/Pay group/, 'Karachi staff');
    await next();
    await within(dialog).findByRole('radio', { name: 'Settle the loans outside payroll' });
    await next();
    expect(await within(dialog).findByText('Karachi staff')).toBeTruthy();
    expect(bodyOf('/transfer/check').assignment).toMatchObject({ payGroupId: 'h1' });
  });

  it('a rehire starts without a group and says so', async () => {
    server({ payGroupId: 'g1' }, undefined, 'separated');
    open([...HR, GROUPS]);
    await userEvent.click(await screen.findByRole('tab', { name: 'Timeline' }));
    await userEvent.click(await screen.findByRole('button', { name: 'Rehire' }));
    const dialog = await screen.findByRole('dialog');
    for (let i = 0; i < 3 && !within(dialog).queryByRole('button', { name: /Pay group/ }) && within(dialog).queryByRole('button', { name: 'Next' }); i++) await userEvent.click(within(dialog).getByRole('button', { name: 'Next' }));
    expect(await within(dialog).findByText(WARNING)).toBeTruthy();
  });
});

describe('S1.87 FR-HRM-EMP-11 the pay group on the timeline and the profile', () => {
  it('the timeline names the group, also one switched off since; without the right it never shows an id', async () => {
    server({ payGroupId: 'g2' });
    open([...HR, GROUPS]);
    await userEvent.click(await screen.findByRole('tab', { name: 'Timeline' }));
    const list = await screen.findByRole('list', { name: 'Timeline' });
    const rows = within(list).getAllByRole('listitem');
    await vi.waitFor(() => expect(within(rows[0]!).getByText('Workers')).toBeTruthy());
    expect(within(rows[0]!).getByText('Old group')).toBeTruthy(); // the value before
    cleanup();
    open(HR);
    await userEvent.click(await screen.findByRole('tab', { name: 'Timeline' }));
    const hidden = await screen.findByRole('list', { name: 'Timeline' });
    expect(hidden.textContent).not.toMatch(/\bg[123]\b/);
  });

  it('the profile shows the group, warns when a current employee has none, and says nothing when the server left the field out', async () => {
    for (const [assignment, status, name, warned] of [[{ payGroupId: 'g1' }, 'active', 'Monthly staff', false], [{ payGroupId: null }, 'active', 'No pay group', true], [{ payGroupId: null }, 'separated', 'No pay group', false], [{}, 'active', null, false]] as const) {
      server(assignment, undefined, status);
      open([...HR, GROUPS]);
      await userEvent.click(await screen.findByRole('tab', { name: 'Employment' }));
      const panel = await screen.findByRole('tabpanel');
      if (name) expect(await within(panel).findByText(name)).toBeTruthy();
      else { await within(panel).findAllByText('Accountant'); expect(within(panel).queryByText('Pay group')).toBeNull(); }
      expect(within(panel).queryAllByText(WARNING).length > 0).toBe(warned);
      cleanup();
    }
  });
});
