// The hire form's rules (slice S1.21a; FR-HRM-EMP-02, -04, -07, -18, FR-ADM-UXA-05): what each step needs, the bodies sent to the server, and how a draft is read back.
import { describe, expect, it } from 'vitest';
import { draftName, emptyHire, firstProblemStep, fromDraft, stepProblems, STEPS, toBankBody, toHireBody, type HireForm } from './employee-hire-model';

const filled = (patch: Partial<HireForm> = {}): HireForm => ({
  ...emptyHire(), firstName: 'Ali', lastName: 'Khan', nameLocal: 'علی خان', gender: 'male', dateOfBirth: '1990-04-02', idKind: 'cnic', idCountry: 'PK', idValue: '35202-1234567-1', mobile: '0300 1234567',
  companyId: 'c1', employeeType: 'permanent', joiningDate: '2026-12-01', orgUnitId: 'u1', branchId: 'b1', title: 'Officer', ...patch,
});

describe('FR-HRM-EMP-02 each step needs its own fields before the person goes on', () => {
  it('the person step needs a first name, gender and birth date, or an existing person', () => {
    expect(stepProblems(emptyHire(), 'person')).toEqual({ firstName: 'emp.error.required', gender: 'emp.error.required', dateOfBirth: 'emp.error.required' });
    expect(stepProblems(filled(), 'person')).toEqual({});
    expect(stepProblems({ ...emptyHire(), personId: 'p1', personLabel: 'Sana' }, 'person')).toEqual({});
  });

  it('a number needs its kind and a kind needs its number; both may be left out', () => {
    expect(stepProblems(filled({ idKind: '' }), 'identifiers')).toEqual({ idKind: 'emp.error.required' });
    expect(stepProblems(filled({ idValue: '' }), 'identifiers')).toEqual({ idValue: 'emp.error.required' });
    expect(stepProblems(filled({ idKind: '', idValue: '' }), 'identifiers')).toEqual({});
  });

  it('the employment step needs company, type, unit, branch and joining date', () => {
    expect(Object.keys(stepProblems(emptyHire(), 'employment')).sort()).toEqual(['branchId', 'companyId', 'employeeType', 'joiningDate', 'orgUnitId']);
    expect(stepProblems(filled(), 'employment')).toEqual({});
  });

  it('the bank step is optional; once chosen a bank transfer needs a bank, a title and an IBAN or number', () => {
    expect(stepProblems(emptyHire(), 'bank')).toEqual({});
    expect(Object.keys(stepProblems(filled({ bankUse: true }), 'bank')).sort()).toEqual(['accountTitle', 'bankId', 'iban']);
    expect(stepProblems(filled({ bankUse: true, paymentMode: 'cash', accountTitle: 'Ali' }), 'bank')).toEqual({});
  });

  it('finds the first step with a problem so the review can send the person back', () => {
    expect(firstProblemStep(filled())).toBe(-1);
    expect(STEPS[firstProblemStep(filled({ joiningDate: '' }))]).toBe('employment');
  });
});

describe('FR-HRM-EMP-18 the hire body', () => {
  it('sends a new person with its identifier, contacts and address, and the first assignment', () => {
    const body = toHireBody(filled({ addressLine: 'House 5', addressCity: 'Lahore', managerId: 'm1' }));
    expect(body.personId).toBeUndefined();
    expect(body.person).toMatchObject({ firstName: 'Ali', lastName: 'Khan', nameLocal: 'علی خان', gender: 'male', dateOfBirth: '1990-04-02' });
    expect(body.person?.identifiers).toEqual([{ kind: 'cnic', countryCode: 'PK', value: '35202-1234567-1' }]);
    expect(body.person?.contacts).toEqual([{ kind: 'mobile', value: '0300 1234567', isPrimary: true }]);
    expect(body.person?.addresses?.[0]).toMatchObject({ kind: 'current', address: { line1: 'House 5', city: 'Lahore' }, validFrom: '2026-12-01' });
    expect(body).toMatchObject({ companyId: 'c1', employeeType: 'permanent', joiningDate: '2026-12-01', assignment: { orgUnitId: 'u1', branchId: 'b1', title: 'Officer', managerEmploymentId: 'm1' } });
  });

  it('an existing person is named by id and none of the person fields are sent (a rehire)', () => {
    const body = toHireBody(filled({ personId: 'p1', personLabel: 'Sana Malik' }));
    expect(body.personId).toBe('p1');
    expect(body.person).toBeUndefined();
  });

  it('"different person" sends the pair to the review queue', () => {
    expect(toHireBody(filled({ duplicates: 'review' })).person?.duplicates).toBe('review');
    expect(toHireBody(filled()).person?.duplicates).toBeUndefined();
  });

  it('bank details are sent after the hire as one added account that starts on the joining date, or not at all', () => {
    expect(toBankBody(filled())).toBeNull();
    expect(toBankBody(filled({ bankUse: true, bankId: 'k1', accountTitle: 'Ali Khan', iban: 'PK36SCBL0000001123456702' }))).toEqual({
      reason: 'hire', changes: [{ action: 'add', paymentMode: 'bank_transfer', bankId: 'k1', accountTitle: 'Ali Khan', iban: 'PK36SCBL0000001123456702', splitKind: 'remainder', priority: 1, validFrom: '2026-12-01' }],
    });
  });
});

describe('FR-ADM-UXA-05 drafts', () => {
  it('a draft opens at the step where the person stopped, whatever an older screen left out', () => {
    const form = fromDraft({ ...filled({ step: 3 }), surprise: 1, firstName: 7 });
    expect(form.step).toBe(3);
    expect(form.firstName).toBe(''); // a value of the wrong type is dropped
    expect(form.companyId).toBe('c1');
    expect(fromDraft({ step: 99 }).step).toBe(STEPS.length - 1);
    expect(fromDraft({}).step).toBe(0);
  });

  it('an unfinished hire is named by the person chosen or typed', () => {
    expect(draftName({ ...filled() })).toBe('Ali Khan');
    expect(draftName({ ...emptyHire(), personLabel: 'Sana Malik' })).toBe('Sana Malik');
    expect(draftName({})).toBe('');
  });
});
