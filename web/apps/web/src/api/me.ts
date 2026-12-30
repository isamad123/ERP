// Hand-written client of the employee portal (slice S1.26a; FR-HRM-SSP-01, -07, -12, FR-HRM-EMP-08, GHR-09). Every answer is the signed-in person's own: the server finds the
// employment from the token, so nothing here names a person. Withdrawing a waiting change is the kernel's withdraw endpoint. Texts in answers are server keys, shown through
// `useText().server(key)`.
import { requestJson } from './client';

export type ChangeKind = 'contact' | 'emergency_contact' | 'address' | 'dependent' | 'marital_status';
export type ChangeMode = 'direct' | 'approval' | 'not_allowed';

export interface MeEmployment { id: string; employeeNo: string; companyId: string; status: string; isPrimary: boolean }
export interface Contact { id: string; kind: string; value: string; isPrimary: boolean }
export interface AddressRow { id: string; kind: string; address: Record<string, string>; validFrom: string }
export interface Relation { id: string; relation: string; fullName: string; phone: string | null; dateOfBirth: string | null; isDependent: boolean; isEmergencyContact: boolean }
export interface IdentifierRow { id: string; kind: string; countryCode: string; last4: string | null; expiryDate: string | null }
export interface Profile {
  employmentId: string; employeeNo: string; companyId: string; status: string; employeeType: string; joiningDate: string; confirmationDate: string | null; expectedEndDate: string | null;
  person: { id: string; personNo: string; firstName: string; middleName: string | null; lastName: string | null; nameLocal: string | null; gender: string; dateOfBirth: string | null; maritalStatus: string | null; nationalityCode: string | null };
  contacts: Contact[]; addresses: AddressRow[]; relations: Relation[]; identifiers: IdentifierRow[];
}
/** S1.100: the accounts in force today; numbers masked, a full one only through `revealBankAccount` (logged). */
export interface OwnAccount {
  id: string; paymentMode: string; bankId: string | null; accountTitle: string | null; accountNumber: string | null; iban: string | null; splitKind: string; splitValue: number | null; validFrom: string; validTo: string | null; rowVersion: number;
}
/** G4: the last request about one's own accounts; a number is its last four characters only. */
export interface OwnBankRequest {
  id: string; status: 'pending' | 'approved' | 'rejected' | 'expired' | 'withdrawn'; requestedAt: string; expiresAt: string; decidedAt: string | null; reason: string | null;
  changes: { action: 'add' | 'change' | 'end'; accountId: string | null; paymentMode: string | null; bankId: string | null; accountTitle: string | null; last4: string | null; splitKind: string | null; splitValue: number | null; from: string | null; validTo: string | null }[];
}
export interface OwnBank { items: OwnAccount[]; upcoming: OwnAccount[]; revealSeconds: number; firstDay: string; mayAsk: boolean; request: OwnBankRequest | null }
export interface CodeName { code: string; name: Record<string, string> }
export interface ChangeRules {
  kinds: { kind: ChangeKind; mode: ChangeMode }[]; contactKinds: string[]; addressKinds: string[]; relations: CodeName[]; maritalStatuses: CodeName[];
}
export interface ChangeRequest {
  id: string; kind: ChangeKind | 'photo'; entityId: string | null; status: 'submitted' | 'approved' | 'rejected' | 'applied' | 'cancelled'; proposed: Record<string, unknown>; summary: string;
  createdAt: string; instanceId: string | null; returned: boolean; returnReason: string | null; canResend?: boolean; rowVersion: number;
}
export interface ServiceKind { code: string; label: Record<string, string>; isLetter: boolean }
export interface ServiceRequest {
  id: string; requestNo: string; kind: string; status: 'submitted' | 'in_progress' | 'fulfilled' | 'rejected' | 'cancelled'; note: string | null; reason: string | null; letterId: string | null;
  createdAt: string; canCancel: boolean; rowVersion: number;
}
export interface Home {
  employmentId: string; employeeNo: string; firstName: string; today: string; openChangeRequests: number; openServiceRequests: number; ownBirthday: string | null; ownContractEnd: string | null;
  teamContractEnds: { employmentId: string; employeeNo: string; name: string; date: string }[];
}
export interface QueueItem { id: string; requestNo: string; kind: string; status: string; employmentId: string; employeeNo: string; note: string | null; createdAt: string; rowVersion: number }
/** G14 (R-378): a colleague's birthday, day and month only; `date` is the next time it falls. */
export interface Birthday { employmentId: string; name: string; date: string; monthDay: string; team: boolean }
export interface Birthdays { enabled: boolean; from: string; items: Birthday[] }
export interface DateDisplay { hijri: boolean; offsetDays: number; method: string }
export interface Delegation {
  id: string; fromUserId: string; toUserId: string; from: string; to: string; validFrom: string; validTo: string; documentTypes: string[]; companyIds: string[]; reason: string | null; status: string; inForce: boolean; rowVersion: number;
  /** Named on the caller's own delegations. */
  fromUserName?: string | null; toUserName?: string | null;
}
export interface MyDelegations { given: Delegation[]; received: Delegation[] }

const own = (employmentId?: string) => (employmentId ? `?employmentId=${encodeURIComponent(employmentId)}` : '');

export const meApi = {
  employments: async (signal?: AbortSignal) => (await requestJson<{ items: MeEmployment[] }>('GET', '/api/hrm/me/employments', { signal })).items,
  profile: (employmentId?: string, signal?: AbortSignal) => requestJson<Profile>('GET', '/api/hrm/me/profile' + own(employmentId), { signal }),
  bankAccounts: (employmentId?: string, signal?: AbortSignal) => requestJson<OwnBank>('GET', '/api/hrm/me/bank-accounts' + own(employmentId), { signal }),
  revealBankAccount: (id: string, signal: AbortSignal) => requestJson<{ accountNumber: string | null; iban: string | null }>('GET', `/api/hrm/me/bank-accounts/${encodeURIComponent(id)}/reveal`, { signal }),
  /** Always waits for a second person (R-3620). What was typed is passed on and kept nowhere. */
  requestBankChange: (body: { employmentId?: string; changes: Record<string, unknown>[]; reason?: string }) => requestJson<{ status: string; requestId: string }>('POST', '/api/hrm/me/bank-accounts/requests', { body }),
  withdrawBankChange: (id: string) => requestJson<unknown>('POST', `/api/hrm/me/bank-accounts/requests/${encodeURIComponent(id)}/withdraw`, { body: {} }),
  home: (employmentId?: string, signal?: AbortSignal) => requestJson<Home>('GET', '/api/hrm/me/home' + own(employmentId), { signal }),
  changeRules: (employmentId?: string, signal?: AbortSignal) => requestJson<ChangeRules>('GET', '/api/hrm/me/change-rules' + own(employmentId), { signal }),
  changes: async (employmentId?: string, signal?: AbortSignal) => (await requestJson<{ items: ChangeRequest[] }>('GET', '/api/hrm/me/change-requests' + own(employmentId), { signal })).items,
  requestChange: (body: { kind: ChangeKind; entityId?: string; proposed: Record<string, unknown>; employmentId?: string }) =>
    requestJson<{ id: string; status: string; instanceId: string | null }>('POST', '/api/hrm/me/change-requests', { body }),
  /** A waiting or returned change is withdrawn through the kernel; its end cancels the request. */
  withdraw: (instanceId: string, reason: string) => requestJson<unknown>('POST', `/api/wf/instances/${instanceId}/withdraw`, { body: { reason } }),
  resubmitChange: (id: string, body: { proposed: Record<string, unknown>; rowVersion: number }) =>
    requestJson<{ id: string; status: string }>('PUT', `/api/hrm/me/change-requests/${encodeURIComponent(id)}`, { body }),
  birthdays: (signal?: AbortSignal) => requestJson<Birthdays>('GET', '/api/hrm/me/birthdays', { signal }),
  dateDisplay: (signal?: AbortSignal) => requestJson<DateDisplay>('GET', '/api/hrm/me/date-display', { signal }),
  setHijriDates: (value: boolean) => requestJson<unknown>('PUT', '/api/cfg/me/settings/hrm.ssp.hijri_dates', { body: { value } }),
  serviceKinds: async (signal?: AbortSignal) => (await requestJson<{ items: ServiceKind[] }>('GET', '/api/hrm/me/service-kinds', { signal })).items,
  services: async (employmentId?: string, signal?: AbortSignal) => (await requestJson<{ items: ServiceRequest[] }>('GET', '/api/hrm/me/service-requests' + own(employmentId), { signal })).items,
  requestService: (body: { kind: string; note?: string; language?: string; employmentId?: string }) => requestJson<{ id: string; requestNo: string; status: string }>('POST', '/api/hrm/me/service-requests', { body }),
  cancelService: (id: string) => requestJson<unknown>('POST', `/api/hrm/me/service-requests/${id}/cancel`, { body: {} }),
  queue: async (status?: string, signal?: AbortSignal) => (await requestJson<{ items: QueueItem[] }>('GET', '/api/hrm/service-requests/queue' + (status ? `?status=${encodeURIComponent(status)}` : ''), { signal })).items,
  handle: (id: string, body: { status: string; reason?: string; rowVersion: number }) => requestJson<{ id: string; status: string; rowVersion: number }>('POST', `/api/hrm/service-requests/${id}/status`, { body }),
  delegations: (signal?: AbortSignal) => requestJson<MyDelegations>('GET', '/api/iam/me/delegations/', { signal }),
  delegate: (body: { toUserId: string; from: string; to: string; reason?: string; documentTypes?: string[]; companyIds?: string[] }) => requestJson<Delegation>('POST', '/api/iam/me/delegations/', { body }),
  revoke: (id: string, reason: string) => requestJson<Delegation>('POST', `/api/iam/me/delegations/${id}/revoke`, { body: { reason } }),
};
