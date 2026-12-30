// Hand-written client of the security pages for administrators (slice S1.98; FR-ADM-SEC-01, -03, -05, FR-ADM-ROL-05, FR-KRN-AUD-02, -03, -05), over the addresses of S1.07 and S1.74a1. The server decides
// everything: who may read, what a rule may say, which class a field may take and who has to agree.
import { requestJson } from './client';
import { query, type AccessAnswer, type AccessLevel, type Page } from './access';

const enc = encodeURIComponent;
const abort = (signal?: AbortSignal) => (signal ? { signal } : {});

export interface SecurityOverview {
  at: string; failedSignIns: { lastDay: number; lastWeek: number }; lockedAccounts: number;
  mfa: { activeUsers: number; withMfa: number; privilegedUsers: number; privilegedWithoutMfa: number };
  apiKeysNearExpiry: number; apiKeyNoticeDays: number; staleAccounts: number; staleDays: number;
  licence: { state: string; expiresOn: string | null; nextChange: string | null; nextState: string | null };
  /** Null when the reader may not see security events. */
  recentEvents: { id: string; at: string; type: string; severity: string; subject: string | null }[] | null;
}

export const ALERT_KINDS = ['repeated_failures', 'new_admin', 'bulk_export', 'permission_change', 'licence_change', 'evidence_access'] as const;
export interface AlertRule {
  id: string; code: string; name: string; kind: string; threshold: number | null; windowMinutes: number | null; recipientUserIds: string[]; recipientRoleCodes: string[];
  active: boolean; endedAt: string | null; checkedUntil: string | null; rowVersion: number;
  /** How many active people it tells today; null for an ended rule. */
  reaches: number | null;
}
export interface AlertRuleWrite {
  code?: string; name?: string; kind?: string; threshold?: number | null; windowMinutes?: number | null; recipientUserIds?: string[]; recipientRoleCodes?: string[]; active?: boolean; rowVersion?: number;
}

export interface AccessAnswerRole {
  roleId: string; roleCode: string; source: string; companyId: string | null; validFrom: string; validTo: string | null; holdsPermission: boolean; scope: string | null; reachesRecord: boolean | null;
  fieldLevel: AccessLevel | null; fieldRule: string | null;
  /** Whether the role really changes the field; null when other functions than the list's own change these records. */
  changesField: boolean | null;
}
export interface AccessExplanation {
  userId: string; permission: string; resource: string; recordId: string | null; allowed: boolean; field: string | null; fieldClass: string | null; fieldLevel: AccessLevel | null; roles: AccessAnswerRole[];
  /** False when the account is switched off, locked or not taken up: its roles give nothing today. */
  accountActive: boolean; changesField: boolean | null;
  /** The number asked about, when the employee was named by it, and whether the reader may not read them: then nothing of the record is said (G26). */
  recordNumber?: string | null; unread?: boolean;
}
/** A file the virus scan stopped. What the reader may not know is null (G26, R-3924). */
export interface BlockedFile { fileId: string; ownerType: string | null; fileName: string | null; documentType: string | null; sentAt: string; foundAt: string | null; sentBy: string | null; mine: boolean }

export interface AccessQuestion { userId: string; permission: string; recordId?: string | undefined; /** An employee named by the number, for somebody who may not read them (G26, R-3926). */ companyId?: string | undefined; recordNumber?: string | undefined; field?: string | undefined }

export interface AccessLook { id: string; occurredAt: string; actorUserId: string; actorName: string | null; actorKind: string; entityType: string; entityId: string | null; fields: string[]; action: string; rowCount: number | null }
export interface LookFilters { userId?: string | undefined; entityType?: string | undefined; entityId?: string | undefined; from?: string | undefined; to?: string | undefined; cursor?: string | null; limit?: number }

export interface ChainCheck {
  from: string; to: string; intact: boolean; rowsChecked: number; daysChecked: number; brokenRowId: string | null; brokenAt: string | null; problem: string | null; controlPlaneCompared: boolean; findings: string[];
}
export interface AuditArchive {
  id: string; table: string; month: string; rows: number; archivedAt: string; verifiedAt: string | null; verification: { ok?: boolean; problems?: string[] } | null; droppedAt: string | null;
}
export interface ArchiveCheck { id: string; ok: boolean; rowsChecked: number; problems: string[] }

export const FIELD_CLASSES = ['personal', 'restricted', 'salary'] as const;
export interface FieldMark {
  id: string; resource: string; fieldKey: string; designClass: string | null; fieldClass: string; reason: string; createdAt: string; createdBy: string; endedAt: string | null; pendingEndRequestId: string | null;
}

export const securityApi = {
  overview: (signal?: AbortSignal) => requestJson<SecurityOverview>('GET', '/api/iam/security-dashboard', abort(signal)),

  rules: async (signal?: AbortSignal) => (await requestJson<{ items: AlertRule[] }>('GET', '/api/iam/security-alert-rules', abort(signal))).items,
  addRule: (body: AlertRuleWrite) => requestJson<AccessAnswer>('POST', '/api/iam/security-alert-rules', { body }),
  changeRule: (id: string, body: AlertRuleWrite) => requestJson<AccessAnswer>('PUT', `/api/iam/security-alert-rules/${enc(id)}`, { body }),
  endRule: (id: string) => requestJson<AccessAnswer>('POST', `/api/iam/security-alert-rules/${enc(id)}/end`),

  explain: (q: AccessQuestion, signal?: AbortSignal) => requestJson<AccessExplanation>('GET', `/api/iam/access-explain${query({ ...q })}`, abort(signal)),

  blocked: (signal?: AbortSignal) => requestJson<{ files: BlockedFile[]; more: boolean }>('GET', '/api/doc/attachments/blocked', abort(signal)),

  looks: (filters: LookFilters, signal?: AbortSignal) => requestJson<Page<AccessLook>>('GET', `/api/aud/access-log${query({ ...filters })}`, abort(signal)),
  verify: (from: string, to: string) => requestJson<ChainCheck>('POST', '/api/aud/verify', { body: { from, to } }),
  archives: (signal?: AbortSignal) => requestJson<AuditArchive[]>('GET', '/api/aud/archives', abort(signal)),
  verifyArchive: (id: string) => requestJson<ArchiveCheck>('POST', `/api/aud/archives/${enc(id)}/verify`),

  marks: async (signal?: AbortSignal) => (await requestJson<{ items: FieldMark[] }>('GET', '/api/cfg/field-classifications', abort(signal))).items,
  mark: (body: { resource: string; fieldKey: string; fieldClass: string; reason: string }) => requestJson<AccessAnswer>('POST', '/api/cfg/field-classifications', { body }),
  endMark: (id: string, reason: string) => requestJson<AccessAnswer>('POST', `/api/cfg/field-classifications/${enc(id)}/end`, { body: { reason } }),
};
