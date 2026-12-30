// Clients of the self-service pages (slice S1.95; R-2901, R-2906): one's own requests with the questions of their approvers, the own account, notification choices and internal jobs.
// The server judges every call; a password, a code or a key passes through a function here and is kept by nobody.
import { requestJson } from './client';
import type { HistoryEntry, Names } from './workflow';

const enc = encodeURIComponent;

// ---------------------------------------------------------------------- requests I sent
export interface SentRequest {
  id: string; documentType: string; companyId: string; title: Names; link: string; status: string; startedAt: string; completedAt: string | null;
  currentTasks: { taskId: string; stepKey: string; stepName: Names; dueAt: string | null; overdue: boolean }[];
  questions: Question[];
}
export interface Question { taskId: string; askedBy: string | null; askedAt: string; question: string | null }
export interface SentDetail {
  request: { id: string; status: string; title: Names; link: string; startedAt: string; requesterUserId: string };
  tasks: { stepKey: string; stepName: Names; status: string; dueAt: string | null }[]; history: HistoryEntry[];
}

export const sentRequests = {
  list: (status: string | undefined, signal?: AbortSignal) => requestJson<SentRequest[]>('GET', `/api/wf/my-requests${status ? `?status=${status}` : ''}`, { signal }),
  /** The requests with a question that waits, however old they are (R-3008). */
  asked: (signal?: AbortSignal) => requestJson<SentRequest[]>('GET', '/api/wf/my-requests?openQuestion=true', { signal }),
  detail: (id: string, signal?: AbortSignal) => requestJson<SentDetail>('GET', `/api/wf/instances/${enc(id)}`, { signal }),
  answer: (id: string, answer: string) => requestJson<unknown>('POST', `/api/wf/instances/${enc(id)}/answer`, { body: { answer } }),
};

// ---------------------------------------------------------------------- my account
export interface OwnSession { id: string; issuedAt: string; lastSeenAt: string; expiresAt: string; ipAddress: string | null; userAgent: string | null; isCurrent: boolean }
export interface TrustedBrowser { id: string; label: string | null; createdAt: string; expiresAt: string; lastUsedAt: string | null }
export interface SecondStep { id: string; kind: 'totp' | 'email'; label: string | null; status: string; createdAt: string; lastUsedAt: string | null }
export interface SecondStepStart { deviceId: string; otpAuthUri?: string | null; secret?: string | null; kind: 'totp' | 'email' }
/** Who asks is still the person: the current password, or a code of their authenticator. */
export type Proof = { currentPassword: string } | { code: string };
export interface OwnSignIn { id: string; occurredAt: string; eventType: string; details: { ip_address?: string | null; outcome?: string | null } }

const ME = '/api/iam/me';
export const account = {
  changePassword: (currentPassword: string, newPassword: string) => requestJson<undefined>('POST', `${ME}/password`, { body: { currentPassword, newPassword } }),
  sessions: (signal?: AbortSignal) => requestJson<OwnSession[]>('GET', `${ME}/sessions`, { signal }),
  endSession: (id: string) => requestJson<undefined>('DELETE', `${ME}/sessions/${enc(id)}`),
  browsers: (signal?: AbortSignal) => requestJson<TrustedBrowser[]>('GET', `${ME}/trusted-devices`, { signal }),
  forgetBrowser: (id: string) => requestJson<undefined>('DELETE', `${ME}/trusted-devices/${enc(id)}`),
  steps: (signal?: AbortSignal) => requestJson<SecondStep[]>('GET', `${ME}/mfa-devices`, { signal }),
  startStep: (kind: 'totp' | 'email', label: string | null, proof: Proof) => requestJson<SecondStepStart>('POST', `${ME}/mfa-devices`, { body: { kind, label, ...proof } }),
  confirmStep: (id: string, code: string) => requestJson<{ recoveryCodes: string[] }>('POST', `${ME}/mfa-devices/${enc(id)}/confirm`, { body: { code } }),
  removeStep: (id: string, proof: Proof) => requestJson<undefined>('POST', `${ME}/mfa-devices/${enc(id)}/remove`, { body: proof }),
  newRecoveryCodes: (proof: Proof) => requestJson<{ recoveryCodes: string[] }>('POST', `${ME}/recovery-codes`, { body: proof }),
  signIns: (cursor: string | undefined, signal?: AbortSignal) => requestJson<{ items: OwnSignIn[]; next: string | null }>('GET', `/api/aud/my-sign-ins?limit=25${cursor ? `&cursor=${enc(cursor)}` : ''}`, { signal }),
};

// ---------------------------------------------------------------------- my notifications
export interface Preference { eventGroup: string; channel: 'in_app' | 'email' | 'push'; enabled: boolean; mandatory: boolean }
export interface QuietHours { enabled: boolean; from: string; to: string }
export interface Preferences { preferences: Preference[]; quietHours: QuietHours; groupNames?: Record<string, { en: string; ur: string }> }
export const notificationChoices = {
  read: (signal?: AbortSignal) => requestJson<Preferences>('GET', '/api/ntf/centre/preferences', { signal }),
  save: (body: { preferences: { eventGroup: string; channel: string; enabled: boolean }[]; quietHours: QuietHours }) => requestJson<Preferences>('PUT', '/api/ntf/centre/preferences', { body }),
};

// ---------------------------------------------------------------------- internal jobs
export interface JobRow {
  id: string; title: string; location: Names | null; department: Names | null; employmentType: string | null; employmentTypeName?: Names | null; language: string | null; publishedAt: string | null; closesAt: string | null; closesOn: string | null; applied: boolean; applicationId: string | null;
}
export interface JobQuestion { id: string; kind: string; required: boolean; text: Names; options: { code: string; label: Names }[] | null }
export interface JobDetail extends JobRow { description: string; noticeVersion: string | null; notice: Names | null; questions: JobQuestion[] }
export type JobAnswer = string | boolean;
export interface OwnApplication { id: string; postingId: string; postingTitle: string; status: string; submittedAt: string; withdrawnAt: string | null }
const HR = '/api/hrm/me';
export const internalJobs = {
  list: (page: number, signal?: AbortSignal) => requestJson<{ total: number; page: number; pageSize: number; items: JobRow[] }>('GET', `${HR}/internal-jobs?page=${page}&pageSize=25`, { signal }),
  get: (id: string, signal?: AbortSignal) => requestJson<JobDetail>('GET', `${HR}/internal-jobs/${enc(id)}`, { signal }),
  apply: (id: string, body: { noticeVersion: string; consent: boolean; answers: { questionId: string; value: string | number | boolean }[] }) => requestJson<{ id: string }>('POST', `${HR}/internal-jobs/${enc(id)}/apply`, { body }),
  mine: (signal?: AbortSignal) => requestJson<{ items: OwnApplication[] }>('GET', `${HR}/internal-applications`, { signal }),
  withdraw: (id: string) => requestJson<unknown>('POST', `${HR}/internal-applications/${enc(id)}/withdraw`, { body: {} }),
};

/** A file the virus scan stopped. What the reader may not know is null (G26, R-3924). */
export interface BlockedFile { fileId: string; ownerType: string | null; fileName: string | null; documentType: string | null; sentAt: string; foundAt: string | null; sentBy: string | null; mine: boolean }
export const blockedFiles = (signal?: AbortSignal) => requestJson<{ files: BlockedFile[]; more: boolean }>('GET', '/api/doc/attachments/blocked', signal ? { signal } : {});
