// The role workspaces of the app's client layer (slice S1.69d items 21 and 22; FR-HRM-MUX-02, WSP-01, -02, -06 to -11, -15 to -23, -27 to -33): My team, the HR queues and the executive dashboard.
// It holds NO business rule (MOB-02): every figure, queue, floor, scope and decision is the server's, the same endpoints the web workspaces call. The only thing kept on the phone is the last
// executive dashboard (WSP-32), and only what the server marked `cacheable` (aggregated, no pay figure, no link to a person), for the company's hours, with its time.
import { readQuestions } from './read.ts';
import type { QuestionEntry } from './read.ts';
import type { ApiClient } from './client.ts';
import type { Clock, KeyValueStore } from './types.ts';

const enc = encodeURIComponent;
const str = (v: unknown): string | null => (typeof v === 'string' && v.length > 0 ? v : null);
const num = (v: unknown): number | null => (typeof v === 'number' && Number.isFinite(v) ? v : null);
const obj = (v: unknown): Record<string, unknown> => (typeof v === 'object' && v !== null && !Array.isArray(v) ? (v as Record<string, unknown>) : {});
const list = (v: unknown): Record<string, unknown>[] => (Array.isArray(v) ? v.filter((x): x is Record<string, unknown> => typeof x === 'object' && x !== null) : []);
const names = (v: unknown): Record<string, string> => (typeof v === 'string' ? { en: v } : Object.fromEntries(Object.entries(obj(v)).filter((e): e is [string, string] => typeof e[1] === 'string')));

/** A server name in the person's language, else English, else any (as the web's `nameOf`). */
export function pickName(value: Record<string, string> | null | undefined, language: string): string {
  if (!value) return '';
  return value[language] ?? value.en ?? Object.values(value)[0] ?? '';
}

// ------------------------------------------------------------------ which workspaces the company shows on phones
export type WorkspaceKind = 'manager' | 'hr' | 'executive';
export type WorkspaceFlags = Record<WorkspaceKind, boolean>;

/** `GET /api/hrm/me/functions`: a workspace the company switched off for phones is false (`hrm.ssp.workspace.<code>.mobile`); one the answer does not name stays on. */
export async function fetchWorkspaceFlags(api: ApiClient): Promise<WorkspaceFlags> {
  const rows = list(obj((await api.json('GET', '/api/hrm/me/functions')).body).workspaces);
  const off = (code: string) => rows.some((r) => r.code === code && r.mobile === false);
  return { manager: !off('manager'), hr: !off('hr'), executive: !off('executive') };
}

// ------------------------------------------------------------------ My team today (WSP-01, -02, -09, -10, -11)
export type DayStatus = 'present' | 'late' | 'absent' | 'on_leave' | 'on_duty' | 'not_yet_punched' | 'not_due' | 'not_scheduled' | 'no_policy';
const DAY_STATUSES: readonly DayStatus[] = ['present', 'late', 'absent', 'on_leave', 'on_duty', 'not_yet_punched', 'not_due', 'not_scheduled', 'no_policy'];

export interface TeamDayItem {
  employmentId: string;
  employeeNo: string;
  name: string | null;
  status: DayStatus;
  shiftStart: string | null;
  firstPunch: string | null;
  contractEnd: string | null;
  probationEnd: string | null;
  /** Present only where the server's field security shows it (R-895). */
  phone: string | null;
  email: string | null;
}

export interface TeamDay {
  asOf: string;
  headcount: number;
  totals: Record<string, number>;
  contractEndsSoon: number;
  probationEndsSoon: number;
  status: string | null;
  page: number;
  pageSize: number;
  total: number;
  items: TeamDayItem[];
}

export function readTeamDay(raw: unknown): TeamDay {
  const p = obj(raw);
  const totals = Object.fromEntries(Object.entries(obj(p.totals)).filter((e): e is [string, number] => typeof e[1] === 'number'));
  return {
    asOf: str(p.asOf) ?? '', headcount: totals.headcount ?? 0, totals, contractEndsSoon: num(p.contractEndsSoon) ?? 0, probationEndsSoon: num(p.probationEndsSoon) ?? 0, status: str(p.status),
    page: num(p.page) ?? 1, pageSize: num(p.pageSize) ?? 0, total: num(p.total) ?? 0,
    items: list(p.items).map((i) => {
      const contact = obj(i.contact);
      const status = DAY_STATUSES.find((s) => s === i.status) ?? 'no_policy';
      return {
        employmentId: str(i.employmentId) ?? '', employeeNo: str(i.employeeNo) ?? '', name: str(i.name), status, shiftStart: str(i.shiftStart), firstPunch: str(i.firstPunch),
        contractEnd: str(i.contractEnd), probationEnd: str(i.probationEnd), phone: str(contact.phone), email: str(contact.email),
      };
    }),
  };
}

export async function fetchTeamToday(api: ApiClient, query: { status?: string | null; page?: number } = {}): Promise<TeamDay> {
  const q = [query.status ? `status=${enc(query.status)}` : '', `page=${query.page ?? 1}`, 'pageSize=25'].filter(Boolean).join('&');
  return readTeamDay((await api.json('GET', `/api/hrm/team/today?${q}`)).body);
}

/** A call or a message goes through the phone's own facilities (WSP-10): a `tel:` or `mailto:` link, nothing else. Anything that is not a plain number or address gives no link. */
export function contactLinks(item: Pick<TeamDayItem, 'phone' | 'email'>): { tel: string | null; mailto: string | null } {
  const tel = item.phone && /^\+?[0-9 ()-]{5,25}$/.test(item.phone.trim()) ? `tel:${item.phone.trim().replace(/[ ()-]/g, '')}` : null;
  const mailto = item.email && /^[^\s@<>"']{1,64}@[^\s@<>"']{1,255}$/.test(item.email.trim()) ? `mailto:${item.email.trim()}` : null;
  return { tel, mailto };
}

// ------------------------------------------------------------------ the approvals inbox (WSP-06, -07, -08)
export interface InboxAge { bucket: string; count: number }
export interface InboxType { documentType: string; name: Record<string, string>; count: number; overdue: number; escalated: number; delegated: number; bulkApproval: boolean; ages: InboxAge[] }
export interface InboxSummary { total: number; overdue: number; escalated: number; delegated: number; bulkEnabled: boolean; documentTypes: InboxType[]; ages: InboxAge[] }

const readAges = (v: unknown): InboxAge[] => list(v).map((a) => ({ bucket: str(a.bucket) ?? '', count: num(a.count) ?? 0 }));

export async function fetchInboxSummary(api: ApiClient): Promise<InboxSummary> {
  const p = obj((await api.json('GET', '/api/wf/inbox/summary')).body);
  return {
    total: num(p.total) ?? 0, overdue: num(p.overdue) ?? 0, escalated: num(p.escalated) ?? 0, delegated: num(p.delegated) ?? 0, bulkEnabled: p.bulkEnabled === true,
    documentTypes: list(p.documentTypes).map((t) => ({
      documentType: str(t.documentType) ?? '', name: names(t.name), count: num(t.count) ?? 0, overdue: num(t.overdue) ?? 0, escalated: num(t.escalated) ?? 0, delegated: num(t.delegated) ?? 0,
      bulkApproval: t.bulkApproval === true, ages: readAges(t.ages),
    })),
    ages: readAges(p.ages),
  };
}

export interface InboxTask {
  taskId: string;
  documentType: string;
  documentId: string;
  title: Record<string, string>;
  stepName: Record<string, string>;
  requesterName: string | null;
  receivedAt: string;
  dueAt: string | null;
  overdue: boolean;
  escalationLevel: number;
  actingForName: string | null;
  bulkApproval: boolean;
  link: string;
}

export async function fetchInbox(api: ApiClient, filter: { documentType?: string | null; overdue?: boolean } = {}): Promise<InboxTask[]> {
  const q = [filter.documentType ? `documentType=${enc(filter.documentType)}` : '', filter.overdue ? 'overdue=true' : ''].filter(Boolean).join('&');
  const body = (await api.json('GET', `/api/wf/inbox${q ? `?${q}` : ''}`)).body;
  return (Array.isArray(body) ? list(body) : []).map((t) => ({
    taskId: str(t.taskId) ?? '', documentType: str(t.documentType) ?? '', documentId: str(t.documentId) ?? '', title: names(t.title), stepName: names(t.stepName), requesterName: str(t.requesterName),
    receivedAt: str(t.receivedAt) ?? '', dueAt: str(t.dueAt), overdue: t.overdue === true, escalationLevel: num(t.escalationLevel) ?? 0, actingForName: str(t.actingForName),
    bulkApproval: t.bulkApproval === true, link: str(t.link) ?? '',
  }));
}

export interface BulkChecked { eligible: number; refused: number; items: { taskId: string; eligible: boolean; error: string | null }[] }

/** What a bulk approval would decide now; nothing is written. */
export async function bulkCheck(api: ApiClient, taskIds: readonly string[]): Promise<BulkChecked> {
  const p = obj((await api.json('POST', '/api/wf/tasks/bulk-check', { taskIds })).body);
  return { eligible: num(p.eligible) ?? 0, refused: num(p.refused) ?? 0, items: list(p.items).map((i) => ({ taskId: str(i.taskId) ?? '', eligible: i.outcome === 'eligible', error: str(i.error) })) };
}

export interface BulkDone { done: number; refused: number; items: { taskId: string; approved: boolean; error: string | null }[] }

/** `confirmedCount` is the number the person was shown and confirmed: the server approves nothing when it differs from the tasks sent (R-891). Online only. */
export async function bulkApprove(api: ApiClient, taskIds: readonly string[], comment: string, confirmedCount: number): Promise<BulkDone> {
  const p = obj((await api.json('POST', '/api/wf/tasks/bulk-approve', { taskIds, comment: comment.trim() || null, confirmedCount })).body);
  return { done: num(p.done) ?? 0, refused: num(p.refused) ?? 0, items: list(p.results).map((i) => ({ taskId: str(i.taskId) ?? '', approved: i.outcome === 'approved', error: str(i.error) })) };
}

// ------------------------------------------------------------------ out of office (WSP-08): read and revoke; a new delegation is made on the web
export interface DelegationRow { id: string; direction: 'given' | 'received'; from: string; to: string; reason: string | null; status: string; inForce: boolean }

export async function fetchDelegations(api: ApiClient): Promise<DelegationRow[]> {
  const p = obj((await api.json('GET', '/api/iam/me/delegations/')).body);
  const read = (rows: unknown, direction: 'given' | 'received'): DelegationRow[] => list(rows).map((d) => ({
    id: str(d.id) ?? '', direction, from: str(d.from) ?? str(d.validFrom) ?? '', to: str(d.to) ?? str(d.validTo) ?? '', reason: str(d.reason), status: str(d.status) ?? '', inForce: d.inForce === true,
  }));
  return [...read(p.given, 'given'), ...read(p.received, 'received')];
}

export async function revokeDelegation(api: ApiClient, id: string, reason: string): Promise<void> {
  await api.json('POST', `/api/iam/me/delegations/${enc(id)}/revoke`, { reason: reason.trim() });
}

// ------------------------------------------------------------------ the HR queues (WSP-15 to -23)
export interface WorkspaceItem {
  source: string;
  kind: string;
  id: string;
  employeeNo: string | null;
  subject: string | null;
  owner: string;
  mine: boolean;
  due: string | null;
  status: string;
  link: string;
  since: string | null;
  ageDays: number | null;
  detail: string | null;
}

export interface WorkspacePage { page: number; pageSize: number; total: number; sources: { code: string; total: number }[]; items: WorkspaceItem[] }

export async function fetchHrWorkspace(api: ApiClient, query: { source?: string | null; page?: number } = {}): Promise<WorkspacePage> {
  const q = [query.source ? `source=${enc(query.source)}` : '', `page=${query.page ?? 1}`, 'pageSize=25'].filter(Boolean).join('&');
  const p = obj((await api.json('GET', `/api/hrm/workspaces/hr?${q}`)).body);
  return {
    page: num(p.page) ?? 1, pageSize: num(p.pageSize) ?? 0, total: num(p.total) ?? 0, sources: list(p.sources).map((s) => ({ code: str(s.code) ?? '', total: num(s.total) ?? 0 })),
    items: list(p.items).map((i) => ({
      source: str(i.source) ?? '', kind: str(i.kind) ?? '', id: str(i.id) ?? '', employeeNo: str(i.employeeNo), subject: str(i.subject), owner: str(i.owner) ?? '', mine: i.mine === true, due: str(i.due),
      status: str(i.status) ?? '', link: str(i.link) ?? '', since: str(i.since), ageDays: num(i.ageDays), detail: str(i.detail),
    })),
  };
}

export interface Workforce {
  headcount: number | null;
  attendance: { present: number; late: number; absent: number; onLeave: number; onDuty: number; notYetPunched: number } | null;
  leaveWaiting: number | null;
  exceptionsOpen: number | null;
  serviceRequests: number | null;
  changeRequests: number | null;
}

/** A tile the person has no right to is null, never zero (the server decides). */
export async function fetchWorkforce(api: ApiClient): Promise<Workforce> {
  const p = obj((await api.json('GET', '/api/hrm/workspaces/hr/workforce')).body);
  const attendance = p.attendance === null || p.attendance === undefined ? null : obj(p.attendance);
  const requests = p.requests === null || p.requests === undefined ? null : obj(p.requests);
  return {
    headcount: p.headcount ? num(obj(p.headcount).total) : null,
    attendance: attendance ? { present: num(attendance.present) ?? 0, late: num(attendance.late) ?? 0, absent: num(attendance.absent) ?? 0, onLeave: num(attendance.onLeave) ?? 0, onDuty: num(attendance.onDuty) ?? 0, notYetPunched: num(attendance.notYetPunched) ?? 0 } : null,
    leaveWaiting: p.leave ? num(obj(p.leave).waiting) : null,
    exceptionsOpen: p.exceptions ? num(obj(p.exceptions).open) : null,
    serviceRequests: requests ? num(requests.service) : null,
    changeRequests: requests ? num(requests.change) : null,
  };
}

// ------------------------------------------------------------------ the executive dashboard (WSP-27 to -33)
export interface ExecGroup { key: string | null; name: Record<string, string> | null; people: number | null; suppressed: boolean; values: Record<string, string> | null }
export interface ExecTile {
  code: string;
  unit: string;
  asOf: string;
  cacheable: boolean;
  available: boolean;
  reason: string | null;
  people: number | null;
  suppressed: boolean;
  values: Record<string, string> | null;
  rates: Record<string, string | null> | null;
  groupLevel: string | null;
  groups: ExecGroup[];
  /** The small groups of the level taken together (never split, R-1399). */
  rest: { people: number | null; suppressed: boolean } | null;
  /** The tile is made of the pay results: shown only with a connection, never kept (WSP-33, MD-27). */
  isPay: boolean;
}
export interface ExecMap { offered: boolean; companies: string[] }
export interface ExecDashboard { generatedAt: string; today: string; from: string; to: string; floor: number; cacheHours: number; tiles: ExecTile[]; map: ExecMap }

const readGroup = (g: Record<string, unknown>): ExecGroup => ({
  key: str(g.key), name: g.name ? names(g.name) : null, people: num(g.people), suppressed: g.suppressed === true,
  values: g.values ? Object.fromEntries(Object.entries(obj(g.values)).filter((e): e is [string, string] => typeof e[1] === 'string')) : null,
});

export function readExecTile(t: Record<string, unknown>): ExecTile {
  const breakdown = obj(t.breakdown);
  const rest = obj(breakdown.rest);
  const rates = t.rates ? Object.fromEntries(Object.entries(obj(t.rates)).map(([k, v]) => [k, typeof v === 'string' ? v : null])) : null;
  return {
    code: str(t.code) ?? '', unit: str(t.unit) ?? '', asOf: str(t.asOf) ?? '', cacheable: t.cacheable === true, available: t.available !== false, reason: str(t.reason), people: num(t.people),
    suppressed: t.suppressed === true, values: t.values ? Object.fromEntries(Object.entries(obj(t.values)).filter((e): e is [string, string] => typeof e[1] === 'string')) : null, rates,
    groupLevel: str(breakdown.level), groups: list(breakdown.groups).map(readGroup), rest: t.breakdown && breakdown.rest ? { people: num(rest.people), suppressed: rest.suppressed === true } : null,
    isPay: str(t.code) === 'compensation' || str(obj(t.definition).fieldClass) === 'salary',
  };
}

export function readExecDashboard(raw: unknown): ExecDashboard {
  const p = obj(raw);
  return {
    generatedAt: str(p.generatedAt) ?? '', today: str(p.today) ?? '', from: str(p.from) ?? '', to: str(p.to) ?? '', floor: num(p.floor) ?? 0, cacheHours: Math.max(0, Math.min(168, num(obj(p.mobile).cacheHours) ?? 0)),
    tiles: list(p.tiles).map(readExecTile), map: { offered: obj(p.map).offered === true, companies: Array.isArray(obj(p.map).companies) ? (obj(p.map).companies as unknown[]).filter((c): c is string => typeof c === 'string') : [] },
  };
}

/** The dashboard as the server answered, kept as text so the cache can hold exactly what is shown. */
export async function fetchExecDashboardText(api: ApiClient): Promise<string> {
  return JSON.stringify((await api.json('GET', '/api/hrm/executive/dashboard')).body);
}

export interface ExecMapSite { siteId: string | null; suppressed: boolean; punches: number | null; people: number | null }
export interface ExecMapView { level: string; generatedAt: string; floor: number; date: string; sites: ExecMapSite[]; names: Record<string, Record<string, string>> }

/** The executive map as the server's summary per site, without tiles (R-1131): counts first, never a position. Online only (WSP-32: sensitive drill-downs need a connection). */
export async function fetchExecMap(api: ApiClient, companyId: string, purpose: string | null): Promise<ExecMapView> {
  const q = `companyId=${enc(companyId)}${purpose ? `&purpose=${enc(purpose)}` : ''}`;
  const p = obj((await api.json('GET', `/api/hrm/executive/map?${q}`)).body);
  const summary = obj(p.summary);
  const nameBySite: Record<string, Record<string, string>> = {};
  for (const s of list(summary.sites)) if (str(s.siteId)) nameBySite[str(s.siteId) as string] = names(s.name);
  return {
    level: str(p.level) ?? 'aggregated', generatedAt: str(p.generatedAt) ?? '', floor: num(p.floor) ?? 0, date: str(summary.date) ?? '',
    sites: list(summary.bySite).map((s) => ({ siteId: str(s.siteId), suppressed: s.suppressed === true, punches: num(s.punches), people: num(s.people) })), names: nameBySite,
  };
}

export interface ExecDefinitionRow { code: string; unit: string; levels: string[]; individualReport: string | null; fieldClass: string | null; requirement: string }

export async function fetchExecDefinitions(api: ApiClient): Promise<ExecDefinitionRow[]> {
  return list(obj((await api.json('GET', '/api/hrm/executive/definitions')).body).definitions).map((d) => ({
    code: str(d.code) ?? '', unit: str(d.unit) ?? '', levels: Array.isArray(d.levels) ? d.levels.filter((x): x is string => typeof x === 'string') : [], individualReport: str(d.individualReport),
    fieldClass: str(d.fieldClass), requirement: str(d.requirement) ?? '',
  }));
}

// ------------------------------------------------------------------ the last dashboard, kept for offline use (WSP-32)
/**
 * What may be kept of a dashboard answer: only the tiles the server marked `cacheable` and that are not pay, each without the link to the people behind it (`individual`), with the answer's own
 * time and no map. Anything that needs a connection (a drill-down, pay, the map) is never part of it.
 */
export function cacheableDashboardText(text: string): string | null {
  let parsed: unknown;
  try {
    parsed = JSON.parse(text);
  } catch {
    return null;
  }
  const p = obj(parsed);
  const tiles = list(p.tiles).filter((t) => t.cacheable === true && str(t.code) !== 'compensation' && str(obj(t.definition).fieldClass) !== 'salary').map((t) => {
    const { individual: _individual, ...rest } = t;
    void _individual;
    return rest;
  });
  return JSON.stringify({ generatedAt: p.generatedAt, today: p.today, from: p.from, to: p.to, floor: p.floor, mobile: p.mobile, tiles, map: { offered: false } });
}

export class ExecutiveCache {
  static readonly key = 'hrm.workspace.executive';

  constructor(private readonly kv: KeyValueStore) {}

  /** Keeps the cacheable tiles for the company's hours (0 = nothing is kept and anything earlier is removed at once). */
  async save(text: string, hours: number, clock: Clock): Promise<'kept' | 'not_kept'> {
    const kept = hours > 0 ? cacheableDashboardText(text) : null;
    if (kept === null) {
      await this.kv.remove(ExecutiveCache.key);
      return 'not_kept';
    }
    const now = clock.now();
    await this.kv.set(ExecutiveCache.key, JSON.stringify({ expiresAt: new Date(now.getTime() + hours * 3_600_000).toISOString(), savedAt: now.toISOString(), text: kept }));
    return 'kept';
  }

  /** The kept dashboard while its hours last; null (and removed) otherwise. A copy "saved" later than now means the clock was set back: it is not trusted. */
  async read(clock: Clock): Promise<{ dashboard: ExecDashboard; savedAt: string } | null> {
    const raw = await this.kv.get(ExecutiveCache.key);
    if (raw === null) return null;
    const now = clock.now().getTime();
    try {
      const kept = obj(JSON.parse(raw));
      const expires = Date.parse(str(kept.expiresAt) ?? '');
      const saved = Date.parse(str(kept.savedAt) ?? '');
      const text = str(kept.text);
      if (!text || !Number.isFinite(expires) || expires <= now || !Number.isFinite(saved) || saved > now) {
        await this.kv.remove(ExecutiveCache.key);
        return null;
      }
      return { dashboard: readExecDashboard(JSON.parse(text)), savedAt: str(kept.savedAt) ?? '' };
    } catch {
      await this.kv.remove(ExecutiveCache.key);
      return null;
    }
  }

  async clear(): Promise<void> {
    await this.kv.remove(ExecutiveCache.key);
  }
}

// ------------------------------------------------------------------ one inbox task, with the context the approver needs (WSP-06)
export interface InboxTaskDetail {
  taskId: string;
  status: string;
  title: Record<string, string>;
  documentType: string;
  requesterName: string | null;
  fields: { label: Record<string, string>; text: string }[];
  /** What the request keeps back because it would tell one person's pay (R-2693): said in words, never as an empty field. */
  leftOut: Record<string, string>[];
  /** The amounts this phone gets only after the check of pay (S1.74d, R-2684), by their labels, with the refusal's code; null when nothing waits for it. */
  phoneCheck: { error: string; fields: Record<string, string>[] } | null;
  actions: ('approve' | 'reject' | 'return')[];
  reasonRequired: ('approve' | 'reject' | 'return')[];
  /** The server offers this person to ask the requester a question; what was asked and answered so far. */
  canAsk: boolean;
  questions: QuestionEntry[];
}

/** The task's own context fields (the document type's `workflow.json` fields) as the server shows them; nothing beyond them (R-891: no amount or sensitive data in a quick decision). */
export async function fetchInboxTaskDetail(api: ApiClient, taskId: string): Promise<InboxTaskDetail> {
  const p = obj((await api.json('GET', `/api/wf/tasks/${enc(taskId)}`)).body);
  const task = obj(p.task);
  const request = obj(p.request);
  const context = obj(p.context);
  const decisions = (v: unknown): ('approve' | 'reject' | 'return')[] => (Array.isArray(v) ? v.filter((x): x is 'approve' | 'reject' | 'return' => x === 'approve' || x === 'reject' || x === 'return') : []);
  const text = (f: Record<string, unknown>): string => {
    const shown = str(f.displayName);
    if (shown) return shown;
    const v = f.value;
    return typeof v === 'string' || typeof v === 'number' || typeof v === 'boolean' ? String(v) : '';
  };
  return {
    taskId: str(task.id) ?? taskId, status: str(task.status) ?? '', title: names(request.title), documentType: str(request.documentType) ?? '', requesterName: str(context.requesterName),
    fields: list(context.fields).map((f) => ({ label: names(f.label), text: text(f) })).filter((f) => f.text !== ''), leftOut: list(context.leftOut).map(names),
    phoneCheck: context.phoneCheck ? { error: str(obj(context.phoneCheck).error) ?? '', fields: list(obj(context.phoneCheck).fields).map(names) } : null, actions: decisions(context.actions), reasonRequired: decisions(context.reasonRequired),
    canAsk: Array.isArray(context.actions) && context.actions.includes('ask'), questions: readQuestions(p.history),
  };
}

// ------------------------------------------------------------------ plain-language codes (MUX-08)
/** The text key of a workspace refusal, under `ws.reason.*`; unknown codes give the generic text, never the raw code. */
export function workspaceReasonCode(code: string | null): string {
  if (!code) return 'generic';
  const known: Record<string, string> = {
    'errors.client.offline': 'offline',
    'errors.iam.device.blocked': 'device_blocked',
    'errors.iam.device.not_trusted': 'device_not_trusted',
    'errors.access.forbidden': 'forbidden',
    'errors.data.not_found': 'not_found',
    'errors.workflow.own_request': 'own_request',
    'errors.workflow.sod_conflict': 'own_request',
    'errors.access.sod_conflict': 'own_request',
    'errors.workflow.reason_required': 'reason_required',
    'errors.workflow.status_invalid': 'changed',
    'errors.workflow.info_pending': 'changed',
    'errors.workflow.bulk_count_mismatch': 'bulk_count',
    'errors.workflow.bulk_empty': 'bulk_empty',
    'errors.workflow.bulk_too_many': 'bulk_too_many',
    'errors.workflow.bulk_disabled': 'bulk_off',
    'errors.workflow.bulk_not_allowed': 'bulk_not_allowed',
  };
  return known[code] ?? 'generic';
}
