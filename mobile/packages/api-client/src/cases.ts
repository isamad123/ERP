// The person's own grievances and complaints on the phone (slice S1.71c Build item 16; FR-HRM-ERL-08, ERL-01, BR-14; S1.71 finding 3). The phone lists only what the person raised, with its
// number, kind, status and stage, and raises a new one. A party never sees the case, so nothing here opens one, and no address of the case team's work (`/api/hrm/cases`) is called from the
// app. Nothing of a grievance is ever written to the phone, queued or logged: raising needs a connection, and the answer keeps no word of what was written (R-1744).
import type { ApiClient } from './client.ts';
import { list, names, obj, str, yes } from './read.ts';

export const CASE_TEXT_MAX = 5000;

export interface CaseKind {
  id: string;
  companyId: string;
  name: Record<string, string>;
  /** The raiser's own line manager can read this kind: said before the person writes (R-1682). */
  lineManagerSees: boolean;
}

export interface RaisedCase {
  id: string;
  caseNo: string;
  kind: Record<string, string>;
  status: string;
  /** The stage's name while the case is open. */
  stage: Record<string, string>;
  openedAt: string;
}

export interface OwnEmployment {
  id: string;
  employeeNo: string;
  companyId: string;
}

export interface CaseInput {
  typeId: string;
  employmentId: string;
  /** Whom it is about, when it is about somebody: that person never joins the case team. */
  respondentId: string | null;
  text: string;
}

export async function fetchCaseKinds(api: ApiClient): Promise<CaseKind[]> {
  return list(obj((await api.json('GET', '/api/hrm/case-types/raisable')).body).items)
    .map((t) => ({ id: str(t.id) ?? '', companyId: str(t.companyId) ?? '', name: names(t.name), lineManagerSees: yes(t.lineManagerSees) }));
}

export async function fetchRaisedCases(api: ApiClient): Promise<RaisedCase[]> {
  return list(obj((await api.json('GET', '/api/hrm/my/cases')).body).items).map((c) => ({
    id: str(c.id) ?? '', caseNo: str(c.caseNo) ?? '', kind: names(obj(c.type).name), status: str(c.status) ?? '',
    stage: ['open', 'decision_pending'].includes(str(c.status) ?? '') ? names(obj(c.stage).name) : {}, openedAt: str(c.openedAt) ?? '',
  }));
}

export async function fetchOwnEmployments(api: ApiClient): Promise<OwnEmployment[]> {
  return list(obj((await api.json('GET', '/api/hrm/me/employments')).body).items).map((e) => ({ id: str(e.id) ?? '', employeeNo: str(e.employeeNo) ?? '', companyId: str(e.companyId) ?? '' }));
}

/** Raises the grievance and answers its number. */
export async function raiseCase(api: ApiClient, input: CaseInput): Promise<string> {
  const body = { typeId: input.typeId, employmentId: input.employmentId, summary: input.text.trim(), ...(input.respondentId ? { respondentEmploymentId: input.respondentId } : {}) };
  return str(obj((await api.json('POST', '/api/hrm/my/cases', body)).body).caseNo) ?? '';
}
