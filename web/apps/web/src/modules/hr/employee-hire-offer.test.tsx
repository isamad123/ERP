// The hire from an accepted offer on the ordinary hire page (G15, R-3528 to R-3531; FR-HRM-REC-11, FR-XM-28): filled in from the offer, the structure by its name, only what was ticked is sent, no unfinished
// hire is kept, and an own employee is moved instead of hired. And the request for the pay asked again. The person here is an HR administrator without any right over salaries.
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { serverTextsReady } from '@erp/i18n';
import type { HirePrefill } from '../../api/employee-offer';
import { COMPANY, json, posts, problem, sent, serve, shell, show } from '../hrm/leave-test-kit';
import HireScreen from './employee-hire';
import AskPayAgain from './employee-offer-pay';

beforeAll(async () => { await serverTextsReady; });
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

const HR = ['hrm.employments.read', 'hrm.employments.create', 'hrm.employments.number_override', 'hrm.offers.read', 'hrm.offers.hire', 'hrm.candidates.read', 'hrm.candidates.reveal_id', 'hrm.pay_groups.read'];
const FITS = { id: 's1', code: 'OFF', name: { en: 'Office staff' }, problem: null };
const EMPTY = { id: 's2', code: 'EMP', name: { en: 'Drivers' }, problem: 'errors.hrm.pay.compensation_structure_empty' };
const prefill = (o: Partial<HirePrefill> = {}): HirePrefill => ({
  offerId: 'o1', candidateId: 'c1', rowVersion: 7, ready: true,
  hire: { person: { firstName: 'Ayesha', lastName: 'Khan' }, contacts: [{ kind: 'email', value: 'ayesha@example.test' }, { kind: 'phone', value: '+923001234567' }], companyId: COMPANY, joiningDate: '2027-02-01', employeeType: 'permanent',
    assignment: { orgUnitId: 'u1', positionId: null, gradeId: null, locationId: null, title: 'Accounts officer', managerEmploymentId: 'e9' } },
  city: 'Lahore', nationalId: { kind: 'cnic', last4: '1234' }, profile: { education: ['BSc Accounting'], experience: ['Clerk, 3 years'] }, pay: { items: 1, structures: [EMPTY, FITS] }, own: null, ...o,
});
const HIRED = { offerId: 'o1', applicationId: 'a1', employmentId: 'e1', move: null, compensation: 'waiting_for_approval' };

function server(p: HirePrefill, hire: () => Response = () => json(HIRED, 201)) {
  serve((method, url) => {
    if (url.endsWith('/offers/o1/hire')) return method === 'GET' ? json(p) : hire();
    if (url.includes('/employee-list')) return json({ items: [{ id: 'e9', employeeNo: 'E-9', person: { firstName: 'Sana', lastName: 'Malik' } }], next: null, asOf: '2027-01-01' });
    if (url.includes('/person-catalogue')) return json({ identifierKinds: [{ code: 'cnic', country: 'PK', name: { en: 'CNIC' }, pattern: '', example: '35202-1234567-1', hasExpiry: true, status: 'x' }], maritalStatuses: [], relations: [] });
    if (url.includes('/employment-catalogue')) return json({ employeeTypes: [{ code: 'permanent', name: { en: 'Permanent' } }], kinds: [{ code: 'hire', name: { en: 'Hire' }, reasons: [] }, { code: 'promotion', name: { en: 'Promotion' }, reasons: [{ code: 'vacancy', name: { en: 'Vacancy' } }] }] });
    if (url.includes('/national-id/reveal')) return json({ kind: 'cnic', value: '3520211111234' });
    if (url.includes('/org/org-units')) return json({ items: [{ id: 'u1', code: 'FIN', nameI18n: { en: 'Finance' }, isActive: true }], next: null });
    if (url.includes('/org/branches')) return json({ items: [{ id: 'b1', code: 'LHR', nameI18n: { en: 'Lahore branch' }, isActive: true }], next: null });
    if (url.includes('/pay-groups')) return json({ items: [{ id: 'g1', code: 'M', nameI18n: { en: 'Monthly' }, isActive: true }], next: null });
    return json({ items: [], next: null });
  });
}
const next = () => userEvent.click(screen.getByRole('button', { name: 'Next' }));
const pick = async (label: RegExp, option: string) => {
  await userEvent.click(await screen.findByRole('button', { name: label }));
  await userEvent.click(await screen.findByRole('option', { name: new RegExp(option) }));
};
const date = async (label: RegExp, d: string, m: string, y: string) => {
  const group = screen.getByRole('group', { name: label });
  await userEvent.type(within(group).getByRole('spinbutton', { name: /day/i }), d);
  await userEvent.type(within(group).getByRole('spinbutton', { name: /month/i }), m);
  await userEvent.type(within(group).getByRole('spinbutton', { name: /year/i }), y);
};

describe('FR-HRM-REC-11 hire from an accepted offer', () => {
  it('FR-HRM-REC-11_G15_fills_the_ordinary_form_and_sends_only_what_was_confirmed', async () => {
    server(prefill());
    show(<HireScreen />, shell(HR), '/people/employees/new?offer=o1');
    expect(((await screen.findByLabelText(/First name/)) as HTMLInputElement).value).toBe('Ayesha');
    await pick(/Gender/, 'Female');
    await date(/Date of birth/, '12', '3', '1994');
    await next();
    // The number is fetched only when somebody asks for it.
    expect(sent.some((c) => c.url.includes('/reveal'))).toBe(false);
    await userEvent.click(await screen.findByRole('button', { name: 'Take the number over' }));
    await vi.waitFor(() => expect((screen.getByLabelText(/Number/) as HTMLInputElement).value).toBe('3520211111234'));
    await next();
    expect((screen.getByLabelText(/Mobile/) as HTMLInputElement).value).toBe('+923001234567');
    await userEvent.click(screen.getByRole('checkbox', { name: 'Education: BSc Accounting' }));
    await next();
    expect(screen.getByText('Accounts officer')).toBeTruthy();
    expect(screen.queryByLabelText(/^Title/)).toBeNull(); // the offer's title is shown, not typed again
    await pick(/Branch/, 'Lahore branch');
    await pick(/Pay group/, 'Monthly');
    await next();
    // The structures by name; the one that does not fit says why and cannot be chosen.
    expect(screen.getByText(/a payroll manager approves them/)).toBeTruthy();
    expect(screen.getByText('Drivers')).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: /Salary structure/ }));
    expect(screen.queryByRole('option', { name: /Drivers/ })).toBeNull();
    await userEvent.click(await screen.findByRole('option', { name: /Office staff/ }));
    await next();
    await next();
    await userEvent.click(screen.getByRole('button', { name: 'Hire' }));
    expect(await screen.findByText("The pay of the offer waits for a payroll manager's approval.")).toBeTruthy();
    const body = posts().find((c) => c.url.endsWith('/offers/o1/hire'))?.body as { hire: { person: Record<string, unknown>; assignment: Record<string, unknown> } };
    expect(body).toMatchObject({ structureId: 's1', reasonCode: null, rowVersion: 7 });
    expect(body).not.toHaveProperty('move');
    expect(body.hire.person).toMatchObject({ firstName: 'Ayesha', dateOfBirth: '1994-03-12', qualifications: [{ kind: 'education', title: 'BSc Accounting' }], identifiers: [{ kind: 'cnic', countryCode: 'PK', value: '3520211111234' }] });
    expect(body.hire.assignment).toMatchObject({ branchId: 'b1', payGroupId: 'g1', managerEmploymentId: 'e9' });
    // Nothing of the candidate is kept as an unfinished hire, and no list of salary structures was asked for.
    expect(sent.some((c) => c.url.includes('/cfg/drafts') || c.url.includes('/salary-structures'))).toBe(false);
  }, 30_000);

  it('FR-HRM-REC-11_G15_says_who_can_help_when_no_structure_fits_and_does_not_go_on', async () => {
    server(prefill({ pay: { items: 1, structures: [EMPTY] }, own: { employmentId: 'e5', personId: 'p5', employeeNo: 'E-5', current: true, sameCompany: true } }));
    show(<HireScreen />, shell(HR), '/people/employees/new?offer=o1');
    await pick(/Kind of change/, 'Promotion');
    await pick(/Reason of the change/, 'Vacancy');
    await pick(/Branch/, 'Lahore branch');
    await next();
    expect(await screen.findByText('No salary structure takes the pay items of this offer')).toBeTruthy();
    expect(screen.getByText(/Ask the payroll team/)).toBeTruthy();
    await next();
    expect(screen.queryByRole('button', { name: 'Record the change' })).toBeNull();
  }, 30_000);

  it('FR-XM-28_G15_an_own_employee_is_moved_and_sends_no_new_person', async () => {
    server(prefill({ own: { employmentId: 'e5', personId: 'p5', employeeNo: 'E-5', current: true, sameCompany: true } }), () => json({ ...HIRED, employmentId: 'e5', move: 'pending_approval' }, 201));
    show(<HireScreen />, shell(HR), '/people/employees/new?offer=o1');
    expect(await screen.findByText(/works here already \(number E-5\)/)).toBeTruthy();
    expect(screen.queryByLabelText(/First name/)).toBeNull();
    await pick(/Kind of change/, 'Promotion');
    await pick(/Reason of the change/, 'Vacancy');
    await pick(/Branch/, 'Lahore branch');
    await next();
    await pick(/Salary structure/, 'Office staff');
    await next();
    await userEvent.click(await screen.findByRole('button', { name: 'Record the change' }));
    expect(await screen.findByText('The change is recorded and waits for approval.')).toBeTruthy();
    const body = posts().find((c) => c.url.endsWith('/offers/o1/hire'))?.body as { hire: Record<string, unknown> };
    expect(body).toMatchObject({ move: { kind: 'promotion', reasonCode: 'vacancy' }, reasonCode: 'promotion_pay', structureId: 's1' });
    expect(Object.keys(body.hire)).toEqual(['assignment']);
  }, 30_000);

  it('FR-HRM-REC-11_G15_is_refused_without_the_right_and_for_an_offer_that_was_used', async () => {
    server(prefill({ ready: false }));
    show(<HireScreen />, shell(HR.filter((p) => p !== 'hrm.offers.hire')), '/people/employees/new?offer=o1');
    expect(await screen.findByText('You may not hire employees.')).toBeTruthy();
    expect(sent.some((c) => c.url.includes('/offers/'))).toBe(false);
    cleanup();
    show(<HireScreen />, shell(HR), '/people/employees/new?offer=o1');
    expect(await screen.findByText('This offer cannot be used for a hire now')).toBeTruthy();
  });
});

describe('FR-HRM-REC-11 the pay asked again', () => {
  it('FR-HRM-REC-11_G15_sends_the_chosen_structure_and_shows_a_refusal_in_the_servers_words', async () => {
    const close = vi.fn();
    serve((method) => (method === 'GET' ? json(prefill()) : problem('errors.hrm.offer.compensation_pending')));
    show(<AskPayAgain offerId="o1" onClose={close} />, shell(HR));
    await pick(/Salary structure/, 'Office staff');
    await userEvent.click(screen.getByRole('button', { name: 'Send the request' }));
    expect(await screen.findByText('A pay request for this hire is already waiting for approval.')).toBeTruthy();
    expect(close).not.toHaveBeenCalled();
    expect(posts()[0]?.body).toMatchObject({ structureId: 's1', rowVersion: 7, reasonCode: null });
  });
});
