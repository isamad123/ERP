// Hand-written client of the employee screens (slice S1.21a; FR-HRM-EMP-01 to -07, -09, -10, -18, FR-ADM-UXA-05). The list, the hire, the person sections, the reveal of masked values and the form drafts
// go through these endpoints, which check permissions, data scope and field security again; the generated client serves the plain reads (person, employment, contracts, probation, sections). Texts in
// answers are server keys, shown through `useText().server(key)`.
import { changeRequests as changeRequestRead, employments as employmentRead, contracts as contractRead, personAddresses, personContacts, personIdentifiers, personQualifications, personRelations, persons as personRead, probationRecords } from '@erp/generated/api/hrm';
import { ApiError } from '@erp/generated/api/http';
import { ApiProblem, problemOf, requestJson, send } from './client';

/** The generated client throws its own error type; the screens handle one kind of refusal, so it becomes an ApiProblem with the same key and field errors. */
export async function viaGenerated<T>(call: Promise<T>): Promise<T> {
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
  joinedFrom?: string; joinedTo?: string; asOf?: string; sort?: string; after?: string; limit?: number; userId?: string;
}

import type { CostShare } from '../modules/hr/employee-cost-model';
export interface Named { code: string; name: Record<string, string> }
export interface IdentifierKind extends Named { country: string; pattern: string; example: string; hasExpiry: boolean; status: string }
export interface PersonCatalogue { identifierKinds: IdentifierKind[]; maritalStatuses: Named[]; relations: Named[] }
export interface EmploymentCatalogue { employeeTypes: Named[]; kinds: { code: string; name: Record<string, string>; reasons: Named[] }[] }

export interface PersonMatch { matchKind: string; inScope: boolean; personId: string | null; personNo: string | null; name: string | null }
export interface HirePerson {
  firstName: string; middleName?: string; lastName?: string; nameLocal?: string; fatherOrSpouseName?: string; gender?: string; dateOfBirth?: string; maritalStatus?: string; nationalityCode?: string;
  identifiers?: { kind: string; countryCode?: string; value: string; expiryDate?: string }[];
  contacts?: { kind: string; value: string; isPrimary?: boolean }[];
  addresses?: { kind: string; address: Record<string, string>; validFrom?: string }[];
  duplicates?: 'distinct' | 'review';
  custom?: Record<string, unknown>;
}
export interface HireBody {
  personId?: string; person?: HirePerson; companyId: string; employeeType: string; joiningDate: string; employeeNo?: string; reasonCode?: string; notes?: string; expectedEndDate?: string;
  custom?: Record<string, unknown>;
  assignment?: { orgUnitId?: string; branchId?: string; title?: string; managerEmploymentId?: string; payGroupId?: string; locationId?: string; positionId?: string; gradeId?: string; costAllocation?: CostShare[] };
}
export interface HireResult { person?: { id: string; personNo: string }; employment?: { id: string; employeeNo: string }; id?: string; employeeNo?: string }

export interface DraftItem { id: string; formKey: string; recordId: string | null; data: Record<string, unknown>; expiresAt: string; updatedAt: string; rowVersion: number }
export const HIRE_FORM_KEY = 'hrm.hire';

export interface AssignmentView {
  orgUnitId?: string | null; branchId?: string | null; locationId?: string | null; positionId?: string | null; gradeId?: string | null; title?: string | null; payGroupId?: string | null;
  managerEmploymentId?: string | null; fte?: number | null; workSchedule?: string | null; isActing?: boolean; validFrom?: string; [key: string]: unknown;
}
export interface EmploymentAsOf { id: string; companyId: string; personId: string; employeeNo: string; employeeType: string; joiningDate: string; serviceStartDate?: string; expectedEndDate?: string | null; separationDate?: string | null; status: string; asOf: string; rowVersion: number; assignment: AssignmentView | null }

export interface BankAccountRow {
  id: string; paymentMode: string; bankId?: string | null; accountTitle?: string | null; accountNumber?: string | null; iban?: string | null; splitKind?: string; splitValue?: number | null; priority?: number; validFrom?: string; validTo?: string | null; rowVersion: number;
}
/** `firstDay` is the first day a new account may start (today in the company, or the joining date); `byEmployee` marks the person's own request (G4); `own`: they are the reader's own accounts, which they do not change here (R-3712). */
export interface BankList { items: BankAccountRow[]; pending: { requestId: string; requestedAt: string; mine: boolean; byEmployee: boolean }[]; own: boolean; firstDay: string; revealSeconds: number }
export interface StatutoryRow { id: string; scheme: string; isApplicable: boolean; exemptionReason?: string | null; registrationNo?: string | null; validFrom?: string; validTo?: string | null; rowVersion: number }

// Part b (slice S1.21b): timeline, changes, transfers, rehire, duplicates, user link.
export interface TimelineEvent {
  id: string; kind: string; reasonCode: string; effectiveDate: string; status: string; notes?: string | null; correctsEventId?: string | null; workflowInstanceId?: string | null;
  createdAt: string; createdBy?: string | null; changes?: { assignment?: Record<string, unknown>; employment?: Record<string, unknown>; impact?: ImpactReport } | null; replacedBy?: string | null;
}
export interface AffectedPeriod { kind: string; from: string; to: string; locked: boolean }
export interface ImpactAnswer { module: string; periods: AffectedPeriod[]; lastAttendanceDate?: string | null; notes: string[]; openItems?: string[] | null }
export interface ImpactReport { backdated: boolean; earliestDate: string; answers: ImpactAnswer[]; flagged: AffectedPeriod[]; terminationNeedsOverride: boolean; summary: string; openItems?: string[] | null }
export interface ChangeAssignment {
  orgUnitId?: string; branchId?: string; locationId?: string; positionId?: string; gradeId?: string; title?: string; managerEmploymentId?: string; payGroupId?: string; fte?: number; workSchedule?: string; isActing?: boolean; costAllocation?: CostShare[]; clear?: string[];
}
export interface ChangeBody { kind: string; reasonCode: string; effectiveDate: string; notes?: string; correctsEventId?: string; assignment?: ChangeAssignment; employment?: { employeeType?: string; expectedEndDate?: string; clear?: string[] }; rowVersion?: number }
export interface ChangeCheck { valid: boolean; needsApproval: boolean; status: string; impact: ImpactReport }
export interface ChangeSaved { eventId: string; status: string; rowVersion: number; impact: ImpactReport }
export interface CarryOver { service?: string; leave?: string; loans?: string }
export interface TransferBody { toCompanyId: string; effectiveDate: string; expectedEndDate?: string; employeeType?: string; notes?: string; assignment: ChangeAssignment; carryOver?: CarryOver; rowVersion?: number }
export interface TransferCheck { valid: boolean; needsApproval: boolean; status: string; separationDate: string; carryOver: Required<CarryOver>; serviceStartDate: string; impact: ImpactReport }
export interface TransferSaved { id: string; companyId?: string; employeeNo: string; status: string; separationEventId?: string; eventId?: string; carryOver?: CarryOver; instanceId?: string; impact?: ImpactReport }
export interface RehireBody { custom?: Record<string, unknown>; companyId?: string; employeeType?: string; joiningDate: string; serviceStartDate?: string; expectedEndDate?: string; reasonCode?: string; notes?: string; assignment: ChangeAssignment }
export interface DuplicatePerson { id: string; personNo: string; name: string; mergedIntoPersonId?: string | null }
export interface DuplicateCase { id: string; matchKind: string; source: string; status: string; createdAt: string; decidedAt?: string | null; decisionNote?: string | null; rowVersion: number; person: DuplicatePerson | null; other: DuplicatePerson | null }
export interface EmploymentRecord { id: string; companyId: string; personId: string; employeeNo: string; status: string; previousEmploymentId: string | null; userRef: string | null; rowVersion: number; joiningDate: string; separationDate: string | null }

/** A bulk update of one field for the people a filter finds (S1.73a; the pay group since S1.87b). */
export interface BulkBody { companyId: string; field: string; value: string; kind: string; reasonCode: string; effectiveDate: string; reason?: string; selection: { mode: 'filter'; filter: { orgUnitId?: string; withoutPayGroup?: boolean } } }

const query = (values: Record<string, string | number | boolean | undefined>) => {
  const q = Object.entries(values).filter(([, v]) => v !== undefined && v !== '' && v !== false).map(([k, v]) => `${k}=${encodeURIComponent(String(v))}`).join('&');
  return q ? `?${q}` : '';
};

export const employeesApi = {
  list: (q: EmployeeQuery, signal?: AbortSignal) => requestJson<EmployeePage>('GET', '/api/hrm/employee-list' + query({ ...q }), { signal }),
  byIds: async (ids: string[], signal?: AbortSignal): Promise<EmployeePage> => {
    let answer: EmployeePage | undefined;
    for (let at = 0; at < ids.length || !answer; at += 100) {
      const part = await requestJson<EmployeePage>('GET', `/api/hrm/employee-list?limit=100&${ids.slice(at, at + 100).map((id) => `ids=${encodeURIComponent(id)}`).join('&')}`, { signal });
      answer = answer ? { ...part, items: [...answer.items, ...part.items] } : part;
    }
    return answer;
  },
  bulkCreate: (body: BulkBody) => requestJson<{ id: string }>('POST', '/api/hrm/bulk-updates', { body }),
  bulkAction: (id: string, action: 'submit' | 'cancel' | 'apply' | 'rollback', body: { limit?: number; reasonCode?: string; effectiveDate?: string } = {}) => requestJson<{ status: string; remaining?: number }>('POST', `/api/hrm/bulk-updates/${id}/${action}`, { body }),
  changeEmploymentCustom: (id: string, custom: Record<string, unknown>, rowVersion: number) => requestJson<{ id: string; rowVersion: number }>('PUT', `/api/hrm/employments/${id}/custom`, { body: { custom, rowVersion } }),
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
  revealBank: (accountId: string, signal: AbortSignal) => requestJson<{ accountNumber: string | null; iban: string | null }>('GET', `/api/hrm/bank-accounts/${accountId}/reveal`, { signal }),
  revealStatutory: (id: string) => requestJson<{ registrationNo: string | null }>('GET', `/api/hrm/statutory-registrations/${id}/reveal`),

  addStatutory: (employmentId: string, body: Record<string, unknown>) => requestJson<unknown>('POST', `/api/hrm/employments/${employmentId}/statutory-registrations`, { body }),
  changeStatutory: (id: string, body: Record<string, unknown>) => requestJson<unknown>('PUT', `/api/hrm/statutory-registrations/${id}`, { body }),
  removeStatutory: (id: string, rowVersion: number) => requestJson<unknown>('DELETE', `/api/hrm/statutory-registrations/${id}?rowVersion=${rowVersion}`),

  /** A profile photo as a data address (the page's content policy allows images from itself and data only); null when the file may not be read. */
  photoImage: async (fileId: string, signal?: AbortSignal): Promise<string | null> => {
    const response = await send('GET', `/api/doc/attachments/${encodeURIComponent(fileId)}/content`, signal ? { signal } : {});
    if (!response.ok) return null;
    const blob = await response.blob();
    return await new Promise<string | null>((resolve) => {
      const reader = new FileReader();
      reader.onload = () => resolve(typeof reader.result === 'string' ? reader.result : null);
      reader.onerror = () => resolve(null);
      reader.readAsDataURL(blob);
    });
  },
  /** A new photo file of a person (gap part G3, B11); the person's record names it once it is saved. */
  uploadPhoto: async (personId: string, file: File): Promise<{ id: string }> => {
    const form = new FormData();
    form.append('file', file);
    form.append('ownerType', 'hrm.person_photos');
    form.append('ownerId', personId);
    const response = await send('POST', '/api/doc/attachments', { form });
    if (!response.ok) throw await problemOf(response);
    return (await response.json()) as { id: string };
  },
  changeRequest: (id: string) => viaGenerated(changeRequestRead.get(id)),

  updatePerson: (id: string, body: Record<string, unknown>) => requestJson<unknown>('PUT', `/api/hrm/persons/${id}`, { body }),
  addRow: (personId: string, section: Section, body: Record<string, unknown>) => requestJson<unknown>('POST', `/api/hrm/persons/${personId}/${section}`, { body }),
  changeRow: (personId: string, section: Section, rowId: string, body: Record<string, unknown>) => requestJson<unknown>('PUT', `/api/hrm/persons/${personId}/${section}/${rowId}`, { body }),
  removeRow: (personId: string, section: Section, rowId: string, rowVersion: number) => requestJson<unknown>('DELETE', `/api/hrm/persons/${personId}/${section}/${rowId}?rowVersion=${rowVersion}`),
  timeline: (id: string, kind?: string, signal?: AbortSignal) => requestJson<{ employmentId: string; items: TimelineEvent[] }>('GET', `/api/hrm/employments/${id}/timeline${query({ kind })}`, { signal }),
  checkChange: (id: string, body: ChangeBody) => requestJson<ChangeCheck>('POST', `/api/hrm/employments/${id}/events/check`, { body }),
  recordChange: (id: string, body: ChangeBody) => requestJson<ChangeSaved>('POST', `/api/hrm/employments/${id}/events`, { body }),
  checkTransfer: (id: string, body: TransferBody) => requestJson<TransferCheck>('POST', `/api/hrm/employments/${id}/transfer/check`, { body }),
  transfer: (id: string, body: TransferBody) => requestJson<TransferSaved>('POST', `/api/hrm/employments/${id}/transfer`, { body }),
  rehire: (id: string, body: RehireBody) => requestJson<TransferSaved>('POST', `/api/hrm/employments/${id}/rehire`, { body }),
  employmentsOfPerson: (personId: string) => viaGenerated(employmentRead.list({ personId, limit: 50, sort: 'employeeNo' })),
  linkUser: (id: string, userId: string, rowVersion: number) => requestJson<unknown>('PUT', `/api/hrm/employments/${id}/user`, { body: { userId, rowVersion } }),
  unlinkUser: (id: string, rowVersion: number) => requestJson<unknown>('DELETE', `/api/hrm/employments/${id}/user?rowVersion=${rowVersion}`),
  duplicates: (status: string, signal?: AbortSignal) => requestJson<{ items: DuplicateCase[]; next: string | null }>('GET', `/api/hrm/duplicates${query({ status, limit: 100 })}`, { signal }),
  markDistinct: (id: string, rowVersion: number, note: string) => requestJson<unknown>('POST', `/api/hrm/duplicates/${id}/distinct`, { body: { rowVersion, note: note || undefined } }),
  merge: (personId: string, intoPersonId: string, reason: string) => requestJson<{ status: string }>('POST', `/api/hrm/persons/${personId}/merge`, { body: { intoPersonId, reason } }),
  changeBank: (employmentId: string, body: { changes: Record<string, unknown>[]; reason?: string; duplicates?: string }) => requestJson<{ status: string }>('POST', `/api/hrm/employments/${employmentId}/bank-accounts`, { body }),
};

export type Section = 'identifiers' | 'contacts' | 'addresses' | 'relations' | 'qualifications';
