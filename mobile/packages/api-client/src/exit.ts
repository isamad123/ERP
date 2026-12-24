// The exit functions of the app's client layer (slice S1.71c Build items 13 to 15; FR-HRM-MOB-150, ONB-14 to -17). It holds NO business rule (MOB-02): the notice, the last working day, what
// is open and who may take a resignation back are the server's answers. Everything here needs a connection and nothing is kept on the phone. The answers of the exit form go to HR alone:
// after sending, the server shows only that the form was sent (R-1742).
import type { ApiClient } from './client.ts';
import type { Answers, FormBlock } from './performance.ts';
import { readReviewForm } from './performance.ts';
import { list, names, num, obj, str, yes } from './read.ts';

const enc = encodeURIComponent;
export const RESIGN_NOTE_MAX = 1000;

export interface ExitNotice {
  /** Days of notice of the company's policy; null when no policy applies (the person then names the last day). */
  days: number | null;
  lastWorkingDay: string | null;
  shortfallDays: number | null;
}

export interface ExitInterview {
  itemId: string;
  /** `form`: the exit form; `meeting`: the day of the interview, to be confirmed. */
  kind: 'form' | 'meeting';
  title: Record<string, string>;
  day: string | null;
  status: string;
  /** Of a form: `not_started`, `draft` or `sent`. */
  form: string | null;
  rowVersion: number | null;
}

export interface ExitSummary {
  mayResign: boolean;
  notice: ExitNotice | null;
  separation: {
    id: string; kind: string; status: string; submittedOn: string | null; noticeDays: number | null; lastWorkingDay: string | null; shortfallDays: number | null;
    /** Given only while the person may still take the resignation back themselves. */
    withdrawInstanceId: string | null;
  } | null;
  interview: ExitInterview[];
  checklist: { total: number; closed: number } | null;
  open: { source: string; count: number }[];
  settlement: { status: string; acknowledged: boolean } | null;
}

export function readExit(raw: unknown): ExitSummary {
  const p = obj(raw);
  const s = obj(p.separation);
  const n = obj(p.notice);
  const c = obj(p.checklist);
  const f = obj(p.settlement);
  return {
    mayResign: yes(p.mayResign),
    notice: p.notice ? { days: num(n.days), lastWorkingDay: str(n.lastWorkingDay), shortfallDays: num(n.shortfallDays) } : null,
    separation: str(s.id) ? {
      id: str(s.id) as string, kind: str(s.kind) ?? '', status: str(s.status) ?? '', submittedOn: str(s.submittedOn), noticeDays: num(s.noticeDays), lastWorkingDay: str(s.lastWorkingDay),
      shortfallDays: num(s.shortfallDays), withdrawInstanceId: str(s.withdrawInstanceId),
    } : null,
    interview: list(p.interview).map((i) => ({
      itemId: str(i.itemId) ?? '', kind: i.kind === 'form' ? 'form' : 'meeting', title: names(i.title), day: str(i.day), status: str(i.status) ?? '', form: str(i.form), rowVersion: num(i.rowVersion),
    })),
    checklist: p.checklist ? { total: num(c.total) ?? 0, closed: num(c.closed) ?? 0 } : null,
    open: list(p.open).map((o) => ({ source: str(o.source) ?? '', count: num(o.count) ?? 0 })),
    settlement: p.settlement ? { status: str(f.status) ?? '', acknowledged: yes(f.acknowledged) } : null,
  };
}

/** The person's own exit; a last day asks the server what the notice would be for it (nothing is saved). */
export async function fetchExit(api: ApiClient, lastDay?: string): Promise<ExitSummary> {
  return readExit((await api.json('GET', `/api/hrm/me/exit${lastDay ? `?lastDay=${enc(lastDay)}` : ''}`)).body);
}

export interface ExitReason {
  code: string;
  label: Record<string, string>;
}

export async function fetchExitReasons(api: ApiClient): Promise<ExitReason[]> {
  return list(obj((await api.json('GET', '/api/hrm/separation-catalogue')).body).exitReasons).map((r) => ({ code: str(r.code) ?? '', label: names(r.label) }));
}

/** A day as the server reads it (`2027-01-31`); an empty field is allowed and means "after the full notice". */
export const isDay = (text: string): boolean => /^\d{4}-(0[1-9]|1[0-2])-(0[1-9]|[12]\d|3[01])$/.test(text);

/** The resignation is the person's own (no employment id is ever sent) and goes to the company's approval route. */
export async function resign(api: ApiClient, lastDay: string, reason: string | null, note: string): Promise<void> {
  await api.json('POST', '/api/hrm/separations', { kind: 'resignation', requestedLastDay: lastDay || null, exitReasonCode: reason, note: note.trim() || null });
}

/** Takes a resignation back while it waits for the decision. */
export async function withdrawResignation(api: ApiClient, instanceId: string): Promise<void> {
  await api.json('POST', `/api/wf/instances/${enc(instanceId)}/withdraw`, {});
}

export interface ExitForm {
  responseId: string;
  canEdit: boolean;
  rowVersion: number;
  answers: Answers;
  blocks: FormBlock[];
}

/** Opens the exit form of an item: starts it once, then reads it. */
export async function openExitForm(api: ApiClient, itemId: string): Promise<ExitForm> {
  const responseId = str(obj((await api.json('POST', `/api/hrm/checklist-tasks/${enc(itemId)}/start-form`, {})).body).responseId) ?? '';
  const { canEdit, rowVersion, answers, blocks } = readReviewForm((await api.json('GET', `/api/hrm/form-responses/${enc(responseId)}/detail`)).body);
  return { responseId, canEdit, rowVersion, answers, blocks };
}

/** Saves the draft with the company (never on the phone) and answers the new row version. */
export async function saveExitForm(api: ApiClient, form: ExitForm, answers: Answers): Promise<number> {
  return num(obj((await api.json('PUT', `/api/hrm/form-responses/${enc(form.responseId)}/answers`, { answers, rowVersion: form.rowVersion })).body).rowVersion) ?? form.rowVersion;
}

export async function submitExitForm(api: ApiClient, responseId: string): Promise<void> {
  await api.json('POST', `/api/hrm/form-responses/${enc(responseId)}/submit`, {});
}
