// The hire form's data, its steps, the checks the screen makes before a step is left, and the bodies sent to the server (slice S1.21a Build items 2 and 3; FR-HRM-EMP-02, -04, -07, -18, FR-ADM-UXA-05).
// The checks only spare the person a round trip; the server decides everything again (formats, duplicates, limits, permissions). Pure functions, so they are tested without a screen.
import type { HireBody, HirePerson } from '../../api/employees';
import { shareProblem, toCostAllocation, type Share } from './employee-cost-model';
import { hasBank } from './employee-accounts-model';

export const STEPS = ['person', 'identifiers', 'contacts', 'employment', 'bank', 'review'] as const;
/** The steps of a hire, and the step a hire from an offer has beside them: the salary structure (G15). */
export type Step = (typeof STEPS)[number] | 'pay';

/** Everything the hire form holds; the whole object is the draft (the step is part of it, so a draft opens where the person stopped). */
export interface HireForm {
  step: number;
  personId: string; personLabel: string;
  firstName: string; middleName: string; lastName: string; nameLocal: string; fatherOrSpouseName: string; gender: string; dateOfBirth: string; maritalStatus: string; nationalityCode: string;
  idKind: string; idCountry: string; idValue: string; idExpiry: string;
  mobile: string; emailPersonal: string; addressLine: string; addressCity: string;
  companyId: string; employeeType: string; joiningDate: string; employeeNo: string; reasonCode: string; orgUnitId: string; branchId: string; title: string; managerId: string; managerLabel: string; payGroupId: string;
  locationId: string; positionId: string; gradeId: string; expectedEndDate: string; shares: Share[];
  bankUse: boolean; paymentMode: string; bankId: string; accountTitle: string; iban: string; accountNumber: string;
  duplicates: '' | 'review';
  /** The customer's own fields of the new employment and of the new person (gap part G16). */
  custom: Record<string, unknown>; personCustom: Record<string, unknown>;
}

export const emptyHire = (): HireForm => ({
  step: 0, personId: '', personLabel: '', firstName: '', middleName: '', lastName: '', nameLocal: '', fatherOrSpouseName: '', gender: '', dateOfBirth: '', maritalStatus: '', nationalityCode: '',
  idKind: '', idCountry: '', idValue: '', idExpiry: '', mobile: '', emailPersonal: '', addressLine: '', addressCity: '',
  companyId: '', employeeType: '', joiningDate: '', employeeNo: '', reasonCode: '', orgUnitId: '', branchId: '', title: '', managerId: '', managerLabel: '', payGroupId: '', locationId: '', positionId: '', gradeId: '', expectedEndDate: '', shares: [],
  bankUse: false, paymentMode: 'bank_transfer', bankId: '', accountTitle: '', iban: '', accountNumber: '', duplicates: '', custom: {}, personCustom: {},
});

/** Reads a draft's data back into a form: unknown or missing members take the empty value, so a draft written by an older screen still opens. */
export function fromDraft(data: Record<string, unknown>): HireForm {
  const form = emptyHire();
  const out = form as unknown as Record<string, unknown>;
  for (const [key, empty] of Object.entries(form)) {
    const value = data[key];
    if (Array.isArray(empty) ? Array.isArray(value) : typeof value === typeof empty) out[key] = value;
  }
  form.step = Math.min(Math.max(Math.trunc(form.step), 0), STEPS.length - 1);
  return form;
}

/** A problem is a field name and a message key of the screen. */
export type Problems = Record<string, string>;
const REQUIRED = 'emp.error.required';

const isIsoDate = (text: string) => /^\d{4}-\d{2}-\d{2}$/.test(text);

/** Checks the fields of one step; an empty result lets the person go on. `move`: an own employee, whose kind of employment stays and is not on the form. */
export function stepProblems(form: HireForm, step: Step, move = false): Problems {
  const problems: Problems = {};
  if (step === 'person' && !form.personId) {
    if (form.firstName.trim() === '') problems.firstName = REQUIRED;
    if (form.gender === '') problems.gender = REQUIRED;
    if (form.dateOfBirth === '') problems.dateOfBirth = REQUIRED;
    else if (!isIsoDate(form.dateOfBirth)) problems.dateOfBirth = 'emp.error.date';
  }
  if (step === 'identifiers' && !form.personId) {
    if (form.idValue.trim() !== '' && form.idKind === '') problems.idKind = REQUIRED;
    if (form.idKind !== '' && form.idValue.trim() === '') problems.idValue = REQUIRED;
    if (form.idKind !== '' && form.idCountry.trim() === '') problems.idCountry = REQUIRED;
    if (form.idExpiry !== '' && !isIsoDate(form.idExpiry)) problems.idExpiry = 'emp.error.date';
  }
  if (step === 'contacts' && !form.personId && form.emailPersonal.trim() !== '' && !/^[^@\s]+@[^@\s]+$/.test(form.emailPersonal.trim())) problems.emailPersonal = 'emp.error.email';
  if (step === 'employment') {
    if (form.companyId === '') problems.companyId = REQUIRED;
    if (form.employeeType === '' && !move) problems.employeeType = REQUIRED;
    if (form.orgUnitId === '') problems.orgUnitId = REQUIRED;
    if (form.branchId === '') problems.branchId = REQUIRED;
    if (form.joiningDate === '') problems.joiningDate = REQUIRED;
    else if (!isIsoDate(form.joiningDate)) problems.joiningDate = 'emp.error.date';
    if (form.expectedEndDate !== '' && form.joiningDate !== '' && form.expectedEndDate < form.joiningDate) problems.expectedEndDate = 'emp.error.endBeforeJoining';
    const share = form.shares.map(shareProblem).find((p) => p !== null);
    if (share) problems.costAllocation = share;
  }
  if (step === 'bank' && form.bankUse) {
    if (hasBank(form.paymentMode)) {
      if (form.bankId === '') problems.bankId = REQUIRED;
      if (form.iban.trim() === '' && form.accountNumber.trim() === '') problems.iban = REQUIRED;
    }
    if (form.accountTitle.trim() === '') problems.accountTitle = REQUIRED;
  }
  return problems;
}

/** The first step that has a problem, so the review step can send the person back to it. */
export function firstProblemStep(form: HireForm, steps: readonly Step[] = STEPS, more: (step: Step) => Problems = () => ({}), move = false): number {
  return steps.findIndex((s) => s !== 'review' && Object.keys({ ...stepProblems(form, s, move), ...more(s) }).length > 0);
}

const clean = (text: string): string | undefined => (text.trim() === '' ? undefined : text.trim());

export function toPerson(form: HireForm): HirePerson {
  const contacts: NonNullable<HirePerson['contacts']> = [];
  if (clean(form.mobile)) contacts.push({ kind: 'mobile', value: form.mobile.trim(), isPrimary: true });
  if (clean(form.emailPersonal)) contacts.push({ kind: 'email_personal', value: form.emailPersonal.trim(), isPrimary: !clean(form.mobile) });
  const person: HirePerson = { firstName: form.firstName.trim() };
  const optional: [keyof HirePerson, string][] = [['middleName', form.middleName], ['lastName', form.lastName], ['nameLocal', form.nameLocal], ['fatherOrSpouseName', form.fatherOrSpouseName],
    ['gender', form.gender], ['dateOfBirth', form.dateOfBirth], ['maritalStatus', form.maritalStatus], ['nationalityCode', form.nationalityCode.toUpperCase()]];
  for (const [key, value] of optional) { const v = clean(value); if (v) (person as unknown as Record<string, unknown>)[key] = v; }
  if (clean(form.idValue)) person.identifiers = [{ kind: form.idKind, countryCode: form.idCountry.trim().toUpperCase(), value: form.idValue.trim(), ...(clean(form.idExpiry) ? { expiryDate: form.idExpiry } : {}) }];
  if (contacts.length) person.contacts = contacts;
  if (clean(form.addressLine) || clean(form.addressCity)) {
    person.addresses = [{ kind: 'current', address: { ...(clean(form.addressLine) ? { line1: form.addressLine.trim() } : {}), ...(clean(form.addressCity) ? { city: form.addressCity.trim() } : {}) }, ...(form.joiningDate ? { validFrom: form.joiningDate } : {}) }];
  }
  if (form.duplicates === 'review') person.duplicates = 'review';
  if (Object.keys(form.personCustom).length) person.custom = form.personCustom;
  return person;
}

export function toHireBody(form: HireForm): HireBody {
  const assignment: NonNullable<HireBody['assignment']> = {};
  if (form.orgUnitId) assignment.orgUnitId = form.orgUnitId;
  if (form.branchId) assignment.branchId = form.branchId;
  if (clean(form.title)) assignment.title = form.title.trim();
  if (form.managerId) assignment.managerEmploymentId = form.managerId;
  if (form.payGroupId) assignment.payGroupId = form.payGroupId;
  if (form.locationId) assignment.locationId = form.locationId;
  if (form.positionId) assignment.positionId = form.positionId;
  if (form.gradeId) assignment.gradeId = form.gradeId;
  const split = toCostAllocation(form.shares);
  if (split) assignment.costAllocation = split;
  return {
    ...(form.personId ? { personId: form.personId } : { person: toPerson(form) }),
    companyId: form.companyId, employeeType: form.employeeType, joiningDate: form.joiningDate, ...(form.expectedEndDate ? { expectedEndDate: form.expectedEndDate } : {}),
    ...(Object.keys(form.custom).length ? { custom: form.custom } : {}),
    ...(clean(form.employeeNo) ? { employeeNo: form.employeeNo.trim() } : {}), ...(clean(form.reasonCode) ? { reasonCode: form.reasonCode } : {}),
    ...(Object.keys(assignment).length ? { assignment } : {}),
  };
}

/** The payment account sent after the hire, or null when the person chose none (bank details are optional at hire, slice ruling Q3). */
export function toBankBody(form: HireForm): { reason: string; changes: Record<string, unknown>[] } | null {
  if (!form.bankUse) return null;
  return {
    reason: 'hire',
    changes: [{
      action: 'add', paymentMode: form.paymentMode, ...(form.bankId ? { bankId: form.bankId } : {}), accountTitle: form.accountTitle.trim(),
      ...(clean(form.iban) ? { iban: form.iban.trim() } : {}), ...(clean(form.accountNumber) ? { accountNumber: form.accountNumber.trim() } : {}),
      splitKind: 'remainder', priority: 1, validFrom: form.joiningDate,
    }],
  };
}

/** What an unfinished hire is called in the list: the person's name when one was typed, else the employee number or a plain word. */
export function draftName(data: Record<string, unknown>): string {
  const form = fromDraft(data);
  const typed = [form.firstName, form.lastName].filter((x) => x.trim() !== '').join(' ').trim();
  return form.personLabel || typed;
}
