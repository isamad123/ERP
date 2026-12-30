// Hand-written client of employee-relations cases (slice S1.72e over the S1.72a and S1.72b API; contracts "HR employee-relations cases API" in docs/registers/contracts.md).
// The server decides who sees a case (its declared members, a designated auditor who gives a purpose, for a standard type the complainant's line manager; never a party) and
// answers 404 to everybody else. Every read of case content is access-logged there, so the screens ask only for what is on show. Nothing is kept in browser storage.
import { problemOf, requestJson, send } from './client';

const TYPES = '/api/hrm/case-types';
const CASES = '/api/hrm/cases';
const enc = encodeURIComponent;
const query = (values: Record<string, string | number | boolean | undefined | null>) => {
  const q = Object.entries(values).filter(([, v]) => v !== undefined && v !== null && v !== '' && v !== false).map(([k, v]) => `${k}=${enc(String(v))}`).join('&');
  return q ? `?${q}` : '';
};

export const CASE_KINDS = ['grievance', 'complaint', 'incident', 'disciplinary', 'harassment', 'other'] as const;
export const CASE_LEVELS = ['standard', 'restricted', 'sensitive'] as const;
export const CASE_STATUSES = ['open', 'decision_pending', 'decided', 'closed', 'withdrawn'] as const;
export const CASE_ROLES = ['owner', 'investigator', 'committee', 'decider', 'witness_contact', 'auditor', 'hr_support'] as const;
export const OUTCOME_ACTIONS = ['warning', 'suspension', 'termination', 'other'] as const;
export const RESOLUTION_KINDS = ['letter', 'separation', 'employment_event', 'other'] as const;
export const CASE_FILES = 'hrm.cases';
export const NOTE_FILES = 'hrm.case_notes';

export type Names = Record<string, string>;
export interface Stage { code: string; name: Names; deadlineDays: number | null; deadlineBasis: string | null; decision: boolean; appeal: boolean }
export interface Outcome { code: string; name: Names; action: string | null }
export interface Routing { intake: string[]; committee: string[]; lineManagerSees: boolean; secondStep: boolean }
export interface CaseType {
  id: string; companyId: string; code: string; versionNo: number; name: Names; kind: string; confidentiality: string; stages: Stage[]; outcomes: Outcome[]; routing: Routing;
  templates: Record<string, string[]>; employeeMayRaise: boolean; anonymousAllowed: boolean; status: string; rowVersion: number;
}
export interface RoutingPerson { userId: string; employeeNo: string | null; name: string | null; available: boolean }
export type CaseTypeDetail = CaseType & { people: RoutingPerson[] };
export interface CaseTypeWrite {
  companyId?: string; code?: string; name: Names; kind: string; confidentiality: string; stages: Stage[]; outcomes: Outcome[]; routing: Routing; templates: Record<string, string[]>;
  employeeMayRaise: boolean; anonymousAllowed: boolean; rowVersion?: number; reason?: string;
}
/** A type write is answered with the type, or held for a second person (`hrm.erl.case_types_need_approval`). */
export type TypeAnswer = CaseType | { held: true; requestId: string };
export interface TypeChoice { id: string; companyId: string; code: string; name: Names; kind: string; confidentiality?: string; lineManagerSees?: boolean }

export interface CaseRow {
  id: string; caseNo: string; companyId: string; type: { id: string; code: string; name: Names }; kind: string; confidentiality: string; status: string; stage: string;
  stageDueAt: string | null; openedAt: string;
}
export interface Party { role: 'complainant' | 'respondent'; employmentId: string; employeeNo: string | null; name: string | null; anonymised: boolean }
export interface CaseDetail {
  id: string; caseNo: string; companyId: string; type: { id: string; code: string; versionNo: number; name: Names }; kind: string; confidentiality: string; source: string; status: string;
  stage: { code: string; name: Names | null; enteredAt: string; dueAt: string | null; overdue: boolean }; stages: Stage[]; outcomes: Outcome[]; secondStep: boolean; openedAt: string;
  parties: Party[]; summary: string | null; appealStage: string | null; appealedAt: string | null;
  legalHold: { at: string; by: string | null; reason: string | null; release: { at: string; by: string | null; reason: string | null } | null } | null;
  purgedAt: string | null; templates: Record<string, string[]>; ownerUserId: string; proposedOutcome: string | null; deciderUserId: string | null; secondDeciderUserId: string | null;
  outcome: string | null; decidedAt: string | null; closedAt: string | null; closeReason: string | null; notesCount: number; myRoles: string[]; viewAs: string; rowVersion: number;
}
export interface CaseNote { id: string; seq: number; kind: string; capturedAt: string; authorUserId: string | null; correctsNoteId: string | null; text: string | null; purged: boolean; fileIds: string[]; hash: string }
export interface CaseMember {
  id: string; userId: string; employmentId: string | null; employeeNo: string | null; name: string | null; role: string; addedAt: string; declaredAt: string | null; removedAt: string | null; removedReason: string | null;
}
export interface StageMove { id: string; from: string | null; to: string; at: string; byUserId: string | null; reason: string | null; deadlineAt: string | null }
export interface CaseAction {
  id: string; outcome: string; action: string; employmentId: string | null; status: string; resolvedAt: string | null; resolvedBy: string | null; resolutionKind: string | null;
  resolutionRef: string | null; resolutionNote: string | null;
}
export interface CaseExport {
  id: string; requestedBy: string; requestedAt: string; reason: string; status: string; decidedBy: string | null; decidedAt: string | null; decisionNote: string | null; expiresAt: string | null;
  rowCount: number | null; fileId: string | null; mine: boolean;
}
export interface CaseFile { id: string; fileName: string; contentType: string; sizeBytes: number; status: string; uploadedAt: string }
export interface Invitation { caseId: string; caseNo: string; type: { id: string; name: Names }; kind: string; confidentiality: string; roles: string[]; parties: Party[] }
export interface HrPerson { employmentId: string; employeeNo: string; name: string }
export interface RaisedCase { id: string; caseNo: string; type: { id: string; code: string; name: Names }; kind: string; status: string; stage: { code: string; name: Names | null }; openedAt: string; closedAt: string | null }
export interface Verification { intact: boolean; notes: number; firstBrokenSeq: number | null; problem: string | null; findings: string[] }
export interface RecordAnswer { note: { id: string }; document: { fileId: string } | null; documentError: string | null }
export type CaseView = 'member' | 'manager' | 'auditor';

type Signal = AbortSignal | undefined;
const items = async <T>(answer: Promise<{ items: T[] }>): Promise<T[]> => (await answer).items;
const read = <T>(id: string, part: string, purpose: string | undefined, signal: Signal) => requestJson<T>('GET', `${CASES}/${enc(id)}${part}${query({ purpose })}`, { ...(signal ? { signal } : {}) });
const write = <T>(id: string, part: string, body: unknown) => requestJson<T>('POST', `${CASES}/${enc(id)}${part}`, { body });

export const caseTypesApi = {
  list: (companyId: string, includeRetired: boolean, signal?: AbortSignal) => items(requestJson<{ items: CaseType[] }>('GET', TYPES + query({ companyId, includeRetired }), { ...(signal ? { signal } : {}) })),
  get: (id: string, signal?: AbortSignal) => requestJson<CaseTypeDetail>('GET', `${TYPES}/${enc(id)}`, { ...(signal ? { signal } : {}) }),
  create: (body: CaseTypeWrite) => requestJson<TypeAnswer>('POST', TYPES, { body }),
  newVersion: (id: string, body: CaseTypeWrite) => requestJson<TypeAnswer>('POST', `${TYPES}/${enc(id)}/versions`, { body }),
  retire: (id: string, rowVersion: number) => requestJson<TypeAnswer>('POST', `${TYPES}/${enc(id)}/retire`, { body: { rowVersion } }),
  openable: (companyId: string, signal?: AbortSignal) => items(requestJson<{ items: TypeChoice[] }>('GET', `${TYPES}/openable${query({ companyId })}`, { ...(signal ? { signal } : {}) })),
  raisable: (signal?: AbortSignal) => items(requestJson<{ items: TypeChoice[] }>('GET', `${TYPES}/raisable`, { ...(signal ? { signal } : {}) })),
};

export interface CasePerson { employmentId: string; userId: string | null; employeeNo: string; name: string; current: boolean }

export const casesApi = {
  /** People to name in a case: name and employee number only (G1, R-3268). With `team` only those who can sit on one. */
  people: (q: { companyId: string; search: string; team: boolean }, signal?: AbortSignal) =>
    items(requestJson<{ items: CasePerson[] }>('GET', '/api/hrm/case-people' + query({ companyId: q.companyId, search: q.search, team: q.team }), { ...(signal ? { signal } : {}) })),
  list: (q: { view: CaseView; companyId?: string; status?: string; limit: number; offset: number }, signal?: AbortSignal) =>
    requestJson<{ total: number; items: CaseRow[] }>('GET', CASES + query({ companyId: q.companyId, status: q.status, asAuditor: q.view === 'auditor', asLineManager: q.view === 'manager', limit: q.limit, offset: q.offset }),
      { ...(signal ? { signal } : {}) }),
  open: (body: { companyId: string; typeId: string; complainantEmploymentId?: string; respondentEmploymentId?: string; summary: string; ownerUserId?: string; declareNoConflict: boolean }) =>
    requestJson<{ id: string; caseNo: string }>('POST', CASES, { body }),
  get: (id: string, purpose?: string, signal?: AbortSignal) => read<CaseDetail>(id, '', purpose, signal),
  notes: (id: string, purpose?: string, signal?: AbortSignal) => items(read<{ items: CaseNote[] }>(id, '/notes', purpose, signal)),
  members: (id: string, purpose?: string, signal?: AbortSignal) => items(read<{ items: CaseMember[] }>(id, '/members', purpose, signal)),
  stageLog: (id: string, purpose?: string, signal?: AbortSignal) => items(read<{ items: StageMove[] }>(id, '/stage-log', purpose, signal)),
  actions: (id: string, purpose?: string, signal?: AbortSignal) => items(read<{ items: CaseAction[] }>(id, '/actions', purpose, signal)),
  exports: (id: string, purpose?: string, signal?: AbortSignal) => items(read<{ items: CaseExport[] }>(id, '/exports', purpose, signal)),
  verify: (id: string) => requestJson<Verification>('GET', `${CASES}/${enc(id)}/verify`),
  addNote: (id: string, body: { kind: 'note' | 'addendum'; text: string; correctsNoteId?: string; fileIds: string[] }) => write<{ id: string }>(id, '/notes', body),
  addRecord: (id: string, body: { kind: string; text: string; to?: string; from?: string; heldAt?: string; place?: string; fileIds: string[]; template?: string; language?: string }) => write<RecordAnswer>(id, '/records', body),
  makeDocument: (id: string, noteId: string, body: { template: string; language: string }) => write<{ fileId: string }>(id, `/notes/${enc(noteId)}/documents`, body),
  addMember: (id: string, body: { userId: string; role: string }) => write<unknown>(id, '/members', body),
  removeMember: (id: string, memberId: string, reason: string) => write<unknown>(id, `/members/${enc(memberId)}/remove`, { reason }),
  moveStage: (id: string, body: { to: string; reason?: string; rowVersion: number }) => write<unknown>(id, '/stage', body),
  decide: (id: string, body: { outcome: string; reasons: string; deciderUserId: string; secondDeciderUserId?: string; rowVersion: number }) => write<unknown>(id, '/decision', body),
  withdraw: (id: string, reason: string, rowVersion: number) => write<unknown>(id, '/withdraw', { reason, rowVersion }),
  close: (id: string, reason: string, rowVersion: number) => write<unknown>(id, '/close', { reason, rowVersion }),
  appeal: (id: string, body: { text: string; fileIds: string[]; rowVersion: number }) => write<unknown>(id, '/appeal', body),
  resolveAction: (id: string, actionId: string, body: { status: 'started' | 'dismissed'; kind?: string; ref?: string; note?: string }) => write<unknown>(id, `/actions/${enc(actionId)}/resolve`, body),
  legalHold: (id: string, body: { hold: boolean; reason: string; purpose?: string }) => write<{ legalHold: boolean; releasePending: boolean }>(id, '/legal-hold', body),
  reporterMessage: (id: string, text: string) => write<unknown>(id, '/reporter-messages', { text }),
  requestExport: (id: string, reason: string, purpose?: string) => write<unknown>(id, '/exports', { reason, ...(purpose ? { purpose } : {}) }),
  decideExport: (id: string, exportId: string, body: { approve: boolean; note?: string; purpose?: string }) => write<unknown>(id, `/exports/${enc(exportId)}/decide`, body),

  invitations: (signal?: AbortSignal) => items(requestJson<{ items: Invitation[] }>('GET', '/api/hrm/my/case-invitations', { ...(signal ? { signal } : {}) })),
  declare: (caseId: string, body: { noConflict: boolean; reason?: string }) => write<unknown>(caseId, '/declaration', body),
  raised: (signal?: AbortSignal) => items(requestJson<{ items: RaisedCase[] }>('GET', '/api/hrm/my/cases', { ...(signal ? { signal } : {}) })),
  /** Who works in HR or looks after such matters, to say whom a matter is about. */
  hrPeople: (employmentId: string, signal?: AbortSignal) => items(requestJson<{ items: HrPerson[] }>('GET', `/api/hrm/my/cases/hr-people?employmentId=${encodeURIComponent(employmentId)}`, { ...(signal ? { signal } : {}) })),
  raise: (body: { typeId: string; employmentId?: string; respondentEmploymentId?: string; summary: string }) => requestJson<RaisedCase>('POST', '/api/hrm/my/cases', { body }),
};

export const caseFilesApi = {
  list: async (ownerType: string, ownerId: string, signal?: AbortSignal): Promise<CaseFile[]> => {
    const answer = await requestJson<unknown>('GET', `/api/doc/attachments${query({ ownerType, ownerId })}`, { ...(signal ? { signal } : {}) });
    return Array.isArray(answer) ? (answer as CaseFile[]) : [];
  },
  upload: async (caseId: string, file: File): Promise<CaseFile> => {
    const form = new FormData();
    form.set('OwnerType', CASE_FILES);
    form.set('OwnerId', caseId);
    form.set('IsSensitive', 'true');
    form.set('File', file, file.name);
    const response = await send('POST', '/api/doc/attachments', { form });
    if (!response.ok) throw await problemOf(response);
    return (await response.json()) as CaseFile;
  },
  /** The file, fetched through the signed-in client (no token in an address); every download is in the access log. */
  content: async (id: string): Promise<Blob> => {
    const response = await send('GET', `/api/doc/attachments/${enc(id)}/content`);
    if (!response.ok) throw await problemOf(response);
    return await response.blob();
  },
};
