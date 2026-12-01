// Hand-written client of the employee screens (slice S1.21a; FR-HRM-EMP-01 to -07, -09, -10, -18, FR-ADM-UXA-05). The list, the hire, the person sections, the reveal of masked values and the form drafts
// go through these endpoints, which check permissions, data scope and field security again; the generated client serves the plain reads (person, employment, contracts, probation, sections). Texts in
// answers are server keys, shown through `useText().server(key)`.
import { employments as employmentRead, contracts as contractRead, personAddresses, personContacts, personIdentifiers, personQualifications, personRelations, persons as personRead, probationRecords } from '@erp/generated/api/hrm';
import { ApiError } from '@erp/generated/api/http';
import { ApiProblem, requestJson } from './client';

/** The generated client throws its own error type; the screens handle one kind of refusal, so it becomes an ApiProblem with the same key and field errors. */
async function viaGenerated<T>(call: Promise<T>): Promise<T> {
  try { return await call; } catch (e) {
    if (e instanceof ApiError) throw new ApiProblem(e.problem.status, e.problem.title, [], e.problem.errors ?? {}, null, e.problem.detail ?? null);
    throw e;
  }
}

export interface EmployeeRow {
  id: string; companyId: string; personId: string; employeeNo: string; employeeType: string; joiningDate: string; separationDate: string | null; status: string; isPrimary: boolean; rowVersion: number;
  orgUnitId?: string | null; branchId?: string | null; title?: string | null; managerEmploymentId?: string | null; managerName?: string | null; asOf: string;
  person?: { personNo?: string; firstName?: string; middleName?: string | null; lastName?: string | null; nameLocal?: string | null };
}
export interface EmployeePage { items: EmployeeRow[]; next: string | null; asOf: string }
export interface EmployeeQuery {
  search?: string; employeeNo?: string; companyId?: string; orgUnitId?: string; title?: string; managerEmploymentId?: string; status?: string; employeeType?: string;
  joinedFrom?: string; joinedTo?: string; asOf?: string; sort?: string; after?: string; limit?: number;
}

export interface Named { code: string; name: Record<string, string> }
export interface IdentifierKind extends Named { country: string; pattern: string; example: string; hasExpiry: boolean; status: string }
export interface PersonCatalogue { identifierKinds: IdentifierKind[]; maritalStatuses: Named[]; relations: Named[] }
export interface EmploymentCatalogue { employee_types: Named[]; kinds: { code: string; name: Record<string, string>; reasons: Named[] }[] }

export interface PersonMatch { matchKind: string; inScope: boolean; personId: string | null; personNo: string | null; name: string | null }
export interface HirePerson {
  firstName: string; middleName?: string; lastName?: string; nameLocal?: string; fatherOrSpouseName?: string; gender?: string; dateOfBirth?: string; maritalStatus?: string; nationalityCode?: string;
  identifiers?: { kind: string; countryCode?: string; value: string; expiryDate?: string }[];
  contacts?: { kind: string; value: string; isPrimary?: boolean }[];
  addresses?: { kind: string; address: Record<string, string>; validFrom?: string }[];
  duplicates?: 'distinct' | 'review';
}
export interface HireBody {
  personId?: string; person?: HirePerson; companyId: string; employeeType: string; joiningDate: string; employeeNo?: string; reasonCode?: string; notes?: string;
  assignment?: { orgUnitId?: string; branchId?: string; title?: string; managerEmploymentId?: string };
}
export interface HireResult { person?: { id: string; personNo: string }; employment?: { id: string; employeeNo: string }; id?: string; employeeNo?: string }

export interface DraftItem { id: string; formKey: string; recordId: string | null; data: Record<string, unknown>; expiresAt: string; updatedAt: string; rowVersion: number }
export const HIRE_FORM_KEY = 'hrm.hire';

export interface AssignmentView {
  orgUnitId?: string | null; branchId?: string | null; locationId?: string | null; positionId?: string | null; gradeId?: string | null; title?: string | null; payGroupId?: string | null;
  managerEmploymentId?: string | null; fte?: number | null; workSchedule?: string | null; isActing?: boolean; validFrom?: string; [key: string]: unknown;
}
export interface EmploymentAsOf { id: string; companyId: string; personId: string; employeeNo: string; employeeType: string; joiningDate: string; separationDate?: string | null; status: string; asOf: string; rowVersion: number; assignment: AssignmentView | null }

export interface BankAccountRow {
  id: string; paymentMode: string; bankId?: string | null; accountTitle?: string | null; accountNumber?: string | null; iban?: string | null; splitKind?: string; splitValue?: number | null; priority?: number; validFrom?: string; validTo?: string | null; rowVersion: number;
}
export interface BankList { items: BankAccountRow[]; pending: { requestId: string; requestedAt: string; mine: boolean }[] }
export interface StatutoryRow { id: string; scheme: string; isApplicable: boolean; exemptionReason?: string | null; registrationNo?: string | null; validFrom?: string; validTo?: string | null; rowVersion: number }

const query = (values: Record<string, string | number | boolean | undefined>) => {
  const q = Object.entries(values).filter(([, v]) => v !== undefined && v !== '' && v !== false).map(([k, v]) => `${k}=${encodeURIComponent(String(v))}`).join('&');
  return q ? `?${q}` : '';
};

export const employeesApi = {
  list: (q: EmployeeQuery, signal?: AbortSignal) => requestJson<EmployeePage>('GET', '/api/hrm/employee-list' + query({ ...q }), { signal }),
  hire: (body: HireBody) => requestJson<HireResult>('POST', '/api/hrm/employments', { body }),
  personCatalogue: (signal?: AbortSignal) => requestJson<PersonCatalogue>('GET', '/api/hrm/person-catalogue', { signal }),
  employmentCatalogue: (signal?: AbortSignal) => requestJson<EmploymentCatalogue>('GET', '/api/hrm/employment-catalogue', { signal }),

  drafts: (signal?: AbortSignal) => requestJson<DraftItem[]>('GET', `/api/cfg/drafts/?form=${HIRE_FORM_KEY}`, { signal }),
  saveDraft: (data: Record<string, unknown>, recordId?: string | null) => requestJson<DraftItem>('PUT', '/api/cfg/drafts/', { body: { formKey: HIRE_FORM_KEY, recordId: recordId ?? null, data } }),
  deleteDraft: (id: string) => requestJson<unknown>('DELETE', `/api/cfg/drafts/${id}`),

  employment: (id: string) => viaGenerated(employmentRead.get(id)),
  asOf: (id: string, date?: string, signal?: AbortSignal) => requestJson<EmploymentAsOf>('GET', `/api/hrm/employments/${id}/as-of${query({ date })}`, { signal }),
  person: (id: string) => viaGenerated(personRead.get(id)),
  contacts: (personId: string) => viaGenerated(personContacts.list({ personId, limit: 100 })),
  addresses: (personId: string) => viaGenerated(personAddresses.list({ personId, limit: 100 })),
  relations: (personId: string) => viaGenerated(personRelations.list({ personId, limit: 100 })),
  qualifications: (personId: string) => viaGenerated(personQualifications.list({ personId, limit: 100 })),
  identifiers: (personId: string) => viaGenerated(personIdentifiers.list({ personId, limit: 100 })),
  contracts: (employmentId: string) => viaGenerated(contractRead.list({ employmentId, limit: 100, sort: '-contractNo' })),
  probation: (employmentId: string) => viaGenerated(probationRecords.list({ employmentId, limit: 20 })),
  bankAccounts: (employmentId: string, signal?: AbortSignal) => requestJson<BankList>('GET', `/api/hrm/employments/${employmentId}/bank-accounts`, { signal }),
  statutory: (employmentId: string, signal?: AbortSignal) => requestJson<{ items: StatutoryRow[] }>('GET', `/api/hrm/employments/${employmentId}/statutory-registrations`, { signal }),

  /** The full value, once; the server writes it to the access log. */
  revealIdentifier: (personId: string, rowId: string) => requestJson<{ value: string | null }>('GET', `/api/hrm/persons/${personId}/identifiers/${rowId}/value`),
  revealBank: (accountId: string) => requestJson<{ accountNumber: string | null; iban: string | null }>('GET', `/api/hrm/bank-accounts/${accountId}/reveal`),
  revealStatutory: (id: string) => requestJson<{ registrationNo: string | null }>('GET', `/api/hrm/statutory-registrations/${id}/reveal`),

  addStatutory: (employmentId: string, body: Record<string, unknown>) => requestJson<unknown>('POST', `/api/hrm/employments/${employmentId}/statutory-registrations`, { body }),
  changeStatutory: (id: string, body: Record<string, unknown>) => requestJson<unknown>('PUT', `/api/hrm/statutory-registrations/${id}`, { body }),
  removeStatutory: (id: string, rowVersion: number) => requestJson<unknown>('DELETE', `/api/hrm/statutory-registrations/${id}?rowVersion=${rowVersion}`),

  updatePerson: (id: string, body: Record<string, unknown>) => requestJson<unknown>('PUT', `/api/hrm/persons/${id}`, { body }),
  addRow: (personId: string, section: Section, body: Record<string, unknown>) => requestJson<unknown>('POST', `/api/hrm/persons/${personId}/${section}`, { body }),
  changeRow: (personId: string, section: Section, rowId: string, body: Record<string, unknown>) => requestJson<unknown>('PUT', `/api/hrm/persons/${personId}/${section}/${rowId}`, { body }),
  removeRow: (personId: string, section: Section, rowId: string, rowVersion: number) => requestJson<unknown>('DELETE', `/api/hrm/persons/${personId}/${section}/${rowId}?rowVersion=${rowVersion}`),
  changeBank: (employmentId: string, body: Record<string, unknown>) => requestJson<{ status: string }>('POST', `/api/hrm/employments/${employmentId}/bank-accounts`, { body }),
};

export type Section = 'identifiers' | 'contacts' | 'addresses' | 'relations' | 'qualifications';
