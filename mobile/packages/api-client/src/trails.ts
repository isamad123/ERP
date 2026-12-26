// Work-time trails on the phone (slice S1.81e, CR-199 Part B2; docs/runbooks/mobile-api.md section 22): the person's own page of the server, their answer to the company's notice, their own day,
// and the batch of positions and gaps as an outbox request. No rule is here: whether somebody may be recorded, whether a point counts and when a session ends are always the server's answer.
import type { ApiClient } from './client.ts';
import type { EnqueueRequest } from './outbox.ts';
import { list, names, num, obj, str, yes } from './read.ts';

export const TRAIL_COMMAND = 'hrm.trail.points';
const ROOT = '/api/hrm/trails';
/** The server takes at most 500 points and 100 gaps in one batch. */
const MOST_GAPS = 100;
export const TRAIL_BATCH = 500;

export type TrailDecision = 'accepted' | 'declined' | 'withdrawn';

export interface MyTrail {
  companyId: string;
  /** The server's time of the answer. */
  asOf: string;
  /** The next check-in on this person's phone starts a recording. */
  recorded: boolean;
  /** `off`, `not_assigned`, `not_answered`, `declined`, `withdrawn`; null when nothing stands in the way. */
  why: string | null;
  assignedUntil: string | null;
  /** The company's text and, under it, who will see the trail in the product's own words (R-1949): part of what is accepted. */
  notice: { versionNo: number; title: string; body: string; whoSees: Record<string, string> } | null;
  /** Who sees a trail by the rules in force now. */
  viewers: Record<string, string>[];
  decision: string | null;
  rules: {
    intervalMinutes: number; movementM: number; accuracyM: number; maxPoints: number; retentionDays: number; batteryFloor: number | null;
    pauseMinutes: number; pausesPerDay: number;
  } | null;
  /** The session that is open now, if any; `remainingMs` and `agoMs` are worked out from the server's own time, never from the phone's clock. */
  session: { id: string; openedAt: string; mustCloseAt: string; thisPhone: boolean; remainingMs: number; agoMs: number } | null;
}

export function readMyTrail(raw: unknown): MyTrail {
  const p = obj(raw);
  const n = obj(p.notice);
  const r = obj(p.rules);
  const s = obj(p.session);
  const asOf = str(p.asOf) ?? '';
  const now = Date.parse(asOf);
  const [opened, must] = [str(s.openedAt) ?? '', str(s.mustCloseAt) ?? ''];
  const [remainingMs, agoMs] = [Date.parse(must) - now, now - Date.parse(opened)];
  const pause = yes(r.pauseAllowed);
  return {
    companyId: str(p.companyId) ?? '',
    asOf,
    recorded: yes(p.recorded),
    why: str(p.why),
    assignedUntil: str(p.assignedUntil),
    notice: num(n.versionNo) === null ? null : { versionNo: num(n.versionNo) as number, title: str(n.title) ?? '', body: str(n.body) ?? '', whoSees: names(n.whoSees) },
    viewers: list(p.viewers).map((v) => names(v.text)),
    decision: str(p.decision),
    rules: num(r.sampleIntervalMinutes) === null ? null : {
      intervalMinutes: num(r.sampleIntervalMinutes) as number, movementM: num(r.minMovementM) ?? 0, accuracyM: num(r.accuracyCeilingM) ?? 0, maxPoints: num(r.maxPointsPerDay) ?? 0,
      retentionDays: num(r.retentionDays) ?? 0, batteryFloor: num(r.batteryFloorPercent), pauseMinutes: pause ? num(r.pauseMaxMinutes) ?? 0 : 0, pausesPerDay: pause ? num(r.pausesPerDay) ?? 0 : 0,
    },
    // Without the server's own time nothing can be said about how long recording may run: then there is no session for the phone.
    session: str(s.sessionId) && Number.isFinite(remainingMs) && Number.isFinite(agoMs)
      ? { id: str(s.sessionId) as string, openedAt: opened, mustCloseAt: must, thisPhone: yes(s.thisPhone), remainingMs, agoMs: Math.max(0, agoMs) } : null,
  };
}

export async function fetchMyTrail(api: ApiClient, language: string): Promise<MyTrail> {
  return readMyTrail((await api.json('GET', `${ROOT}/my?language=${language}`)).body);
}

/** The person's answer to the version they were shown. Needs a connection; a newer version is refused (`errors.hrm.trail.notice.not_current`) and shown instead. */
export async function decideTrail(api: ApiClient, companyId: string, versionNo: number, language: string, decision: TrailDecision): Promise<void> {
  await api.json('POST', `${ROOT}/my/decision`, { companyId, versionNo, language, decision });
}

export interface TrailDay {
  sessions: {
    openedAt: string; closedAt: string | null; closeReason: string | null; points: number; refused: number;
    marks: { at: string; latitude: number; longitude: number }[];
    gaps: { kind: string; from: string; to: string }[];
  }[];
}

/** The person's own trail of one day: read when they ask, shown, never kept on the phone. */
export async function fetchMyTrailDay(api: ApiClient, companyId: string, date: string): Promise<TrailDay> {
  const body = obj((await api.json('GET', `${ROOT}/my/day?companyId=${encodeURIComponent(companyId)}&date=${date}`)).body);
  return {
    sessions: list(body.sessions).map((s) => ({
      openedAt: str(s.openedAt) ?? '', closedAt: str(s.closedAt), closeReason: str(s.closeReason), points: num(s.pointsCount) ?? 0, refused: num(s.refusedCount) ?? 0,
      marks: list(s.points).map((p) => ({ at: str(p.capturedAt) ?? '', latitude: num(p.latitude) ?? 0, longitude: num(p.longitude) ?? 0 })),
      gaps: list(s.gaps).map((g) => ({ kind: str(g.kind) ?? '', from: str(g.from) ?? '', to: str(g.to) ?? '' })),
    })),
  };
}

// ------------------------------------------------------------------ sending
/** What the phone's service holds: a point or a gap of a session, with times on the phone's clock. Null: a record that could not be read. */
export type HeldRecord = { session: string; at: number; latitude?: number; longitude?: number; accuracyM?: number; mock?: boolean; kind?: string; to?: number } | null;

const iso = (ms: number) => new Date(ms).toISOString();
const round = (value: number, places: number) => Math.round(value * 10 ** places) / 10 ** places;

/** The next batch made of the oldest held records: those of one session, as many as the server takes. `used` says how many records it covers (also those that could not be read). */
export function trailBatch(held: readonly HeldRecord[]): { request: EnqueueRequest | null; used: number } {
  const sessionId = held.find((r) => r)?.session;
  const points: unknown[] = [];
  const gaps: unknown[] = [];
  let used = 0;
  for (const r of held) {
    if (r && (r.session !== sessionId || points.length === TRAIL_BATCH || gaps.length === MOST_GAPS)) break;
    if (r?.kind) gaps.push({ kind: r.kind, from: iso(r.at), to: iso(r.to ?? r.at) });
    else if (r) points.push({ at: iso(r.at), latitude: round(r.latitude ?? 0, 6), longitude: round(r.longitude ?? 0, 6), accuracyM: round(r.accuracyM ?? 0, 1), mock: r.mock === true });
    used += 1;
  }
  if (points.length + gaps.length === 0) return { request: null, used };
  // R-2262: the phone's copy loses the positions and times as soon as the server has answered.
  return { request: { command: TRAIL_COMMAND, path: `${ROOT}/points`, body: { sessionId, points, gaps }, orderGroup: `trail:${sessionId}`, redactOnSettle: ['points', 'gaps'] }, used };
}

/** Whether the server's answer to a batch says that its session is over. */
export function trailOver(detail: Record<string, unknown> | null | undefined): boolean {
  const trail = obj(detail?.trail);
  return str(trail.sessionId) !== null && !yes(trail.open);
}

/** The refusals after which the phone stops and deletes what it holds: the company does not record, no consent, the session is not this phone's, or the function is gone (R-2150, R-2269). */
export const trailRefused = (code: string | null): boolean => /^errors\.(hrm\.trail\.(off|no_consent|session_unknown)|http\.404)$/.test(code ?? '');
