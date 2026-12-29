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
import OUTSIDE from '../../../../../../tests/WebAnswers/offer-hire-outside.json';
import OWN from '../../../../../../tests/WebAnswers/offer-hire-own.json';

beforeAll(async () => { await serverTextsReady; });
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

const HR = ['hrm.employments.read', 'hrm.employments.create', 'hrm.employments.number_override', 'hrm.offers.read', 'hrm.offers.hire', 'hrm.candidates.read', 'hrm.candidates.reveal_id', 'hrm.pay_groups.read', 'hrm.positions.read', 'hrm.grades.read', 'org.locations.read'];
const FITS = { id: 's1', code: 'OFF', name: { en: 'Office staff' }, problem: null };
const EMPTY = { id: 's2', code: 'EMP', name: { en: 'Drivers' }, problem: 'errors.hrm.pay.compensation_structure_empty' };
const prefill = (o: Partial<HirePrefill> = {}): HirePrefill => ({
  offerId: 'o1', candidateId: 'c1', rowVersion: 7, ready: true,
  hire: { person: { firstName: 'Ayesha', lastName: 'Khan' }, contacts: [{ kind: 'email', value: 'ayesha@example.test' }, { kind: 'phone', value: '+923001234567' }], companyId: COMPANY, joiningDate: '2027-02-01', employeeType: 'permanent',
    assignment: { orgUnitId: 'u1', positionId: null, gradeId: null, locationId: null, title: 'Accounts officer', managerEmploymentId: 'e9' } },
  city: 'Lahore', nationalId: { kind: 'cnic', last4: '1234' }, profile: { education: ['BSc Accounting'], experience: ['Clerk, 3 years'] }, pay: { items: 1, structures: [EMPTY, FITS], later: false, laterFrom: null }, own: null, ...o,
});
const HIRED = { offerId: 'o1', applicationId: 'a1', employmentId: 'e1', move: null, compensation: 'waiting_for_approval' };

/** What the server really answers (tests/WebAnswers, R-3580), for the company of the shell. */
const real = (answer: typeof OUTSIDE | typeof OWN): HirePrefill => ({ ...answer, hire: { ...answer.hire, companyId: COMPANY } });
const STATE = { employmentId: null, compensationState: null, moveState: null, rowVersion: 7 };

function server(p: HirePrefill, hire: () => Response = () => json(HIRED, 201), state: () => Response = () => json(STATE)) {
  serve((method, url) => {
    if (url.endsWith('/offers/o1')) return state();
    if (url.includes('/hire?employmentId=')) return json({ ...p, own: OWN.own });
    if (url.endsWith('/offers/o1/hire')) return method === 'GET' ? json(p) : hire();
    if (url.includes('/employee-list')) return json({ items: [{ id: 'e9', employeeNo: 'E-9', person: { firstName: 'Sana', lastName: 'Malik' } }], next: null, asOf: '2027-01-01' });
    if (url.includes('/person-catalogue')) return json({ identifierKinds: [{ code: 'cnic', country: 'PK', name: { en: 'CNIC' }, pattern: '', example: '35202-1234567-1', hasExpiry: true, status: 'x' }], maritalStatuses: [], relations: [] });
    if (url.includes('/employment-catalogue')) return json({ employeeTypes: [{ code: 'permanent', name: { en: 'Permanent' } }], kinds: [{ code: 'hire', name: { en: 'Hire' }, reasons: [] }, { code: 'transfer', name: { en: 'Transfer' }, reasons: [{ code: 'business_need', name: { en: 'Business need' } }] }, { code: 'promotion', name: { en: 'Promotion' }, reasons: [{ code: 'vacancy', name: { en: 'Vacancy' } }] }] });
    if (url.includes('/national-id/reveal')) return json({ kind: 'cnic', value: '3520211111234' });
    if (url.includes('/org/org-units')) return json({ items: [{ id: 'u1', code: 'FIN', nameI18n: { en: 'Finance' }, isActive: true }], next: null });
    if (url.includes('/org/branches')) return json({ items: [{ id: 'b1', code: 'LHR', nameI18n: { en: 'Lahore branch' }, isActive: true }], next: null });
    if (url.includes('/pay-groups')) return json({ items: [{ id: 'g1', code: 'M', nameI18n: { en: 'Monthly' }, isActive: true }], next: null });
    if (url.includes('/hrm/positions/p1')) return json({ position: { id: 'p1' }, vacantFte: 1, items: [] });
    if (url.includes('/hrm/positions')) return json({ items: [{ id: 'p1', positionCode: 'P1', title: 'Senior desk', status: 'open' }] });
    if (url.includes('/hrm/grades')) return json({ items: [{ id: 'gr5', code: 'G5', nameI18n: { en: 'Grade five' } }] });
    if (url.includes('/org/locations')) return json({ items: [{ id: 'l1', code: 'HO', nameI18n: { en: 'Head office' } }], next: null });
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
    server(prefill({ pay: { items: 1, structures: [EMPTY], later: false, laterFrom: null }, own: { employmentId: 'e5', personId: 'p5', employeeNo: 'E-5', current: true, sameCompany: true } }));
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

  it('FR-HRM-EMP-05_G15_the_form_of_an_own_employee_with_the_real_answer_names_the_new_job_and_says_what_stays', async () => {
    server(real(OWN), () => json({ ...HIRED, move: 'pending_approval', compensation: 'waiting_for_move' }, 201));
    show(<HireScreen />, shell(HR), '/people/employees/new?offer=o1');
    expect(await screen.findByText(/works here already \(number EMP-00001\)/)).toBeTruthy();
    expect(screen.getByText(/end with the old job/)).toBeTruthy();
    await pick(/Kind of change/, 'Transfer');
    await pick(/Reason of the change/, 'Business need');
    await pick(/Branch/, 'Lahore branch');
    await pick(/Position/, 'Senior desk');
    await pick(/Grade/, 'Grade five');
    await pick(/Place of work/, 'Head office');
    await next();
    await pick(/Salary structure/, 'Structure');
    expect(screen.queryByText('A later salary change is recorded already')).toBeNull();
    await next();
    await userEvent.click(await screen.findByRole('button', { name: 'Record the change' }));
    expect(await screen.findByText(/The pay of the offer counts only together with the change/)).toBeTruthy();
    expect(posts()[0]?.body).toMatchObject({ move: { kind: 'transfer', reasonCode: 'business_need', employmentId: OWN.own.employmentId }, hire: { assignment: { branchId: 'b1', positionId: 'p1', gradeId: 'gr5', locationId: 'l1', clear: ['managerEmploymentId'] } } });
    expect(posts()[0]?.body).not.toHaveProperty('payFrom');
  }, 30_000);

  /** The outside candidate of the real answer, up to the last step, with a bank account typed. */
  const toTheEnd = async () => {
    await screen.findByLabelText(/First name/);
    await pick(/Gender/, 'Female');
    await date(/Date of birth/, '12', '3', '1994');
    await next(); await next(); await next();
    await pick(/Employee type/, 'Permanent');
    await pick(/Branch/, 'Lahore branch');
    await next();
    await pick(/Salary structure/, 'Structure');
    await next();
    await userEvent.click(screen.getByRole('checkbox', { name: /bank/i }));
    await pick(/Payment by/, 'Cash');
    await userEvent.type(screen.getByLabelText(/Account title/), 'Ayesha Khan');
    await next();
    await userEvent.click(screen.getByRole('button', { name: 'Hire' }));
  };
  const hires = () => posts().filter((c) => c.url.endsWith('/offers/o1/hire')).length;
  const banks = () => posts().filter((c) => c.url.includes('/bank-accounts')).map((c) => c.url);
  const lost = (): Response => { throw new TypeError('connection lost'); };

  it('FR-HRM-REC-11_G15_a_lost_answer_is_read_again_and_the_bank_details_still_arrive', async () => {
    server(real(OUTSIDE), lost, () => json({ ...STATE, employmentId: 'e1', compensationState: 'waiting_for_approval' }));
    show(<HireScreen />, shell(HR), '/people/employees/new?offer=o1');
    await toTheEnd();
    expect(await screen.findByText(/The answer was lost, but the offer is carried out/)).toBeTruthy();
    expect(screen.queryByText(/not accepted/)).toBeNull();
    expect([hires(), banks()]).toEqual([1, ['/api/hrm/employments/e1/bank-accounts']]);
  }, 30_000);

  it('FR-HRM-REC-11_G15_when_nothing_is_known_it_says_so_keeps_what_was_typed_and_reads_the_offer_before_it_sends_again', async () => {
    let hired = false;
    server(real(OUTSIDE), lost, () => (hired ? json({ ...STATE, employmentId: 'e1', compensationState: 'failed' }) : json(STATE)));
    show(<HireScreen />, shell(HR), '/people/employees/new?offer=o1');
    await toTheEnd();
    expect(await screen.findByText(/it is not known whether this was done/)).toBeTruthy();
    expect(screen.getByText(/nobody is hired twice/)).toBeTruthy();
    expect(screen.queryByText(/not accepted/)).toBeNull();
    expect(screen.getByText(/Ayesha Khan/)).toBeTruthy();
    hired = true; // it had arrived after all
    await userEvent.click(screen.getByRole('button', { name: 'Hire' }));
    expect(await screen.findByText(/the offer is carried out/)).toBeTruthy();
    expect([hires(), banks().length]).toEqual([1, 1]); // not sent a second time
  }, 30_000);

  it('FR-HRM-REC-11_G15_when_somebody_else_was_faster_the_bank_details_are_not_added_to_theirs_and_it_says_so', async () => {
    server(real(OUTSIDE), () => problem('errors.data.concurrency'), () => json({ ...STATE, employmentId: 'e1', compensationState: 'assigned' }));
    show(<HireScreen />, shell(HR), '/people/employees/new?offer=o1');
    await toTheEnd();
    expect(await screen.findByText('The bank details you typed were not saved. Add them on this page.')).toBeTruthy();
    expect(banks()).toEqual([]);
  }, 30_000);

  it('FR-XM-28_G15_somebody_who_applied_on_the_careers_page_and_works_here_is_named_and_moved', async () => {
    server(real(OUTSIDE), () => json({ title: 'errors.hrm.employment.already_employed', status: 409, employmentId: 'e5' }, 409));
    show(<HireScreen />, shell(HR), '/people/employees/new?offer=o1');
    // By hand, before anything is typed ...
    await userEvent.click(await screen.findByRole('button', { name: 'They work here already' }));
    expect(screen.getByRole('button', { name: 'Move this employee' }).hasAttribute('disabled')).toBe(true);
    // ... or after the refusal, which names the employment.
    await toTheEnd();
    await userEvent.click(await screen.findByRole('button', { name: 'Move this employee' }));
    expect(await screen.findByText(/works here already \(number EMP-00001\)/)).toBeTruthy();
    expect(sent.some((c) => c.url.endsWith('/hire?employmentId=e5'))).toBe(true);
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
    show(<AskPayAgain offerId="o1" state="failed" onClose={close} />, shell(HR));
    await pick(/Salary structure/, 'Office staff');
    await userEvent.click(screen.getByRole('button', { name: 'Send the request' }));
    expect(await screen.findByText('A pay request for this hire is already waiting for approval.')).toBeTruthy();
    expect(close).not.toHaveBeenCalled();
    expect(posts()[0]?.body).toMatchObject({ structureId: 's1', rowVersion: 7, reasonCode: null });
  });

  it('FR-HRM-PAY-04_G15_a_later_salary_change_is_said_first_and_the_pay_needs_a_day_after_it', async () => {
    serve((method) => (method === 'GET' ? json(prefill({ pay: { items: 1, structures: [FITS], later: true, laterFrom: '2027-03-01' } })) : json({ status: 'pending' }, 202)));
    const close = vi.fn();
    show(<AskPayAgain offerId="o1" state="later_pay" onClose={close} />, shell(HR));
    expect(await screen.findByText(/salary changes on .*2027/)).toBeTruthy();
    await pick(/Salary structure/, 'Office staff');
    expect(screen.getByRole('button', { name: 'Send the request' }).hasAttribute('disabled')).toBe(true);
    await date(/The pay of the offer starts on/, '15', '3', '2027');
    await userEvent.click(screen.getByRole('button', { name: 'Send the request' }));
    await vi.waitFor(() => expect(close).toHaveBeenCalled());
    expect(posts()[0]?.body).toMatchObject({ structureId: 's1', payFrom: '2027-03-15' });
  });

  it('FR-HRM-REC-11_G15_a_lost_answer_is_not_known_and_a_request_that_is_there_is_not_sent_twice', async () => {
    serve((method) => { if (method === 'GET') return json(prefill()); throw new TypeError('connection lost'); });
    show(<AskPayAgain offerId="o1" state="failed" onClose={vi.fn()} />, shell(HR));
    await pick(/Salary structure/, 'Office staff');
    await userEvent.click(screen.getByRole('button', { name: 'Send the request' }));
    expect(await screen.findByText(/it is not known whether this was done/)).toBeTruthy();
    expect(sent.filter((c) => c.method === 'GET').length).toBeGreaterThan(1); // read again
    cleanup();
    show(<AskPayAgain offerId="o1" state="waiting_for_approval" onClose={vi.fn()} />, shell(HR)); // what the offer says after that reading
    expect(await screen.findByText('The request for the pay is there. Nothing more is needed here.')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Send the request' })).toBeNull();
  });
});
