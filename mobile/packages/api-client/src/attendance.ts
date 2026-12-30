// The attendance functions of the app's client layer (slice S1.68a Build items 1 to 5; FR-HRM-MOB-40 to -47, ATT-43 to -47, ATT-56, ATT-63, ATT-79, OFF-03, OFF-05, OFF-14,
// MUX-05, MUX-09; R-1010 to R-1020). It holds NO business rule (MOB-02, GHR-12, BR-ATT-B): it builds the requests the server's S1.64b and S1.68a endpoints take, reads
// their answers into what a screen shows, and keeps the person's last months for viewing without a connection. Whether a punch counts, where it was, whether it may
// be sent later and whether a day may be corrected is always the server's answer; the app never decides acceptance and never computes a distance.
import type { ApiClient } from './client.ts';
import { ApiError } from './errors.ts';
import type { EnqueueRequest, OutboxItem } from './outbox.ts';
import type { KeyValueStore } from './types.ts';

export const PUNCH_COMMAND = 'hrm.attendance.mobile_punch';
export const PUNCH_PATH = '/api/hrm/attendance/mobile-punches';
export const REGULARIZATION_COMMAND = 'hrm.attendance.regularization';
export const REGULARIZATION_PATH = '/api/hrm/attendance/regularization-requests';
const ROOT = '/api/hrm/attendance';

export type PunchDirection = 'in' | 'out' | 'break_out' | 'break_in';
export const DIRECTIONS: readonly PunchDirection[] = ['in', 'out', 'break_out', 'break_in'];

/** What the phone could find out about where it is (S1.64b `locationStatus`). */
export type LocationStatus = 'ok' | 'unavailable' | 'services_disabled';

/** One position fix of the phone, in the foreground only (the app never asks for background location, R-1015). */
export interface Fix {
  latitude: number;
  longitude: number;
  /** Metres, as the platform reports it. */
  accuracyM: number;
  /** The platform said the position came from a mock provider. Reported to the server, which decides (S1.64b). */
  mock: boolean;
}

/** Why there is no position, when there is none. `permission_denied` and `no_fix` are sent as `unavailable`: the server decides what follows (policy: reject, flag or time only). */
export type NoFix = 'permission_denied' | 'services_disabled' | 'no_fix' | 'not_asked';

export interface PunchInput {
  companyId: string | null;
  direction: PunchDirection;
  /** The fix, or why there is none. */
  location: Fix | NoFix;
  /** The phone had no connection when the person punched (the server decides "sent later" anyway, S1.64b M3). */
  offline: boolean;
  reason?: string | null;
  capturedAt?: Date;
}

const round = (value: number, places: number) => Math.round(value * 10 ** places) / 10 ** places;

/**
 * The outbox request of a phone punch (S1.64b contract, `docs/runbooks/mobile-api.md` section 10). A position is sent only with a fix, at six decimals (about 0.1 m);
 * without one the status says why and no coordinate is sent at all. The idempotency key is the outbox item's own: a second send of the same item is the same punch.
 */
export function punchRequest(input: PunchInput): EnqueueRequest {
  const fix = typeof input.location === 'object' ? input.location : null;
  const status: LocationStatus = fix ? 'ok' : input.location === 'services_disabled' ? 'services_disabled' : 'unavailable';
  const body: Record<string, unknown> = { direction: input.direction, locationStatus: status, mockLocation: fix?.mock === true, offline: input.offline };
  if (input.companyId) body.companyId = input.companyId;
  if (fix) {
    body.latitude = round(fix.latitude, 6);
    body.longitude = round(fix.longitude, 6);
    body.accuracyM = round(Math.max(0, fix.accuracyM), 1);
  }
  const reason = input.reason?.trim();
  if (reason) body.reason = reason;
  // Review S1.68 M2: the coordinates go to the server only; the phone's copy drops them once the server has answered (the accuracy alone is kept to show it).
  return { command: PUNCH_COMMAND, path: PUNCH_PATH, body, capturedAt: input.capturedAt, redactOnSettle: ['latitude', 'longitude'] };
}

// ------------------------------------------------------------------ the location notice (ATT-43, Build item 4)
export interface NoticeView {
  companyId: string | null;
  /** The company takes the phone's position at punches (`hrm.att.location_enabled`); false: no position is sent. */
  locationEnabled: boolean;
  notice: { versionNo: number; language: string; title: string; body: string } | null;
  acknowledged: boolean;
  /** The accuracy (metres) the person's location policy asks for today; null when no policy applies (review S1.68 M5, R-1016 as amended). */
  accuracyThresholdM: number | null;
}

const str = (v: unknown): string | null => (typeof v === 'string' && v.length > 0 ? v : null);
const num = (v: unknown): number | null => (typeof v === 'number' && Number.isFinite(v) ? v : null);

export function readNotice(raw: unknown): NoticeView {
  const p = (typeof raw === 'object' && raw !== null ? raw : {}) as Record<string, unknown>;
  const n = (typeof p.notice === 'object' && p.notice !== null ? p.notice : null) as Record<string, unknown> | null;
  const versionNo = num(n?.versionNo);
  return {
    companyId: str(p.companyId),
    locationEnabled: p.locationEnabled === true,
    notice: n && versionNo !== null ? { versionNo, language: str(n.language) ?? 'en', title: str(n.title) ?? '', body: str(n.body) ?? '' } : null,
    acknowledged: p.acknowledged === true,
    accuracyThresholdM: num(p.accuracyThresholdM),
  };
}

/** The notice must be shown and accepted before the punch (the first punch with a position, and again when the company publishes a new version). */
export const needsNotice = (view: NoticeView): boolean => view.locationEnabled && view.notice !== null && !view.acknowledged;

export async function fetchNotice(api: ApiClient, language: string, companyId?: string | null): Promise<NoticeView> {
  const query = new URLSearchParams({ language });
  if (companyId) query.set('companyId', companyId);
  return readNotice((await api.json('GET', `${ROOT}/location-notice?${query.toString()}`)).body);
}

/**
 * Records the person's acceptance of the notice they were shown (online only). A newer version published meanwhile is 409 `errors.hrm.location_notice.not_current`:
 * the screen fetches the notice again and shows the new text.
 */
export async function acknowledgeNotice(api: ApiClient, view: NoticeView, language: string): Promise<'acknowledged' | 'changed'> {
  if (!view.notice) return 'acknowledged';
  try {
    await api.json('POST', `${ROOT}/location-notice/acknowledge`, { companyId: view.companyId, versionNo: view.notice.versionNo, language });
    return 'acknowledged';
  } catch (error) {
    if (error instanceof ApiError && error.code === 'errors.hrm.location_notice.not_current') return 'changed';
    throw error;
  }
}

// ------------------------------------------------------------------ the result of a punch (Build items 1 and 5; MUX-05, OFF-05)
/** The six states the person sees for a punch: the five OFF-05 states with "accepted" split into accepted and accepted with a flag. */
export type PunchState = 'captured' | 'uploading' | 'accepted' | 'flagged' | 'in_review' | 'rejected';
export type Tone = 'ok' | 'wait' | 'bad' | 'info';

export interface PunchView {
  key: string;
  direction: PunchDirection | null;
  state: PunchState;
  tone: Tone;
  capturedAt: string;
  /** The server's receipt time, once it answered. */
  receivedAt: string | null;
  /** The server's verdict: `inside`, `outside`, `accuracy_insufficient`, `unrecognized_location`, ... (null: not checked, location off or no policy). */
  result: string | null;
  /** Metres outside the boundary, as the server measured it (S1.64b R-877); never worked out on the phone. */
  distanceM: number | null;
  /** The accuracy of the position the phone sent, in metres (MOB-45: "the accuracy reached"); null when no position was sent. */
  accuracyM: number | null;
  locationChecked: boolean;
  /** The exception the server raised (`outside_fence`, `mock_suspected`, `field_duty_outside`, ...), when flagged or in review. */
  exceptionKind: string | null;
  /** Who reviews it (`supervisor`, `manager`, `hr`). */
  review: string | null;
  /** The stable code of a refusal or of the last failure, for the plain-language reason (MUX-08). */
  reason: string | null;
  /** Received more than five minutes after the capture: both times are shown (OFF-08). */
  sentLater: boolean;
  /** The phone's clock was off by more than the server tolerates; the server's correction is the time kept (OFF-14). */
  clockFlagged: boolean;
  skewSeconds: number | null;
  /** The server matched it to an earlier punch of the same kind (duplicate window): kept once. */
  duplicate: boolean;
}

const SENT_LATER_MS = 5 * 60_000;

export function punchView(item: OutboxItem): PunchView {
  const detail = item.detail ?? null;
  const punch = (typeof detail?.punch === 'object' && detail.punch !== null ? detail.punch : {}) as Record<string, unknown>;
  const body = (typeof item.body === 'object' && item.body !== null ? item.body : {}) as Record<string, unknown>;
  const direction = DIRECTIONS.find((d) => d === body.direction) ?? null;
  const flagged = punch.flagged === true;
  let state: PunchState;
  switch (item.state) {
    case 'accepted':
      state = flagged ? 'flagged' : 'accepted';
      break;
    default:
      state = item.state;
  }
  const tone: Tone = { captured: 'wait', uploading: 'wait', accepted: 'ok', flagged: 'info', in_review: 'wait', rejected: 'bad' }[state] as Tone;
  const received = item.receivedAt;
  return {
    key: item.key,
    direction,
    state,
    tone,
    capturedAt: item.capturedAt,
    receivedAt: received,
    // At the place of a field duty (R-3787) the punch is right where it is: said instead of "outside your work site".
    result: punch.atFieldDuty === true ? 'field_duty' : str(punch.result) ?? str(detail?.result),
    distanceM: num(punch.distanceM) ?? num(detail?.distanceM),
    accuracyM: body.locationStatus === 'ok' ? num(body.accuracyM) : null,
    locationChecked: punch.locationChecked === true,
    exceptionKind: str(punch.exceptionKind),
    review: str(punch.review),
    reason: item.reason,
    sentLater: received !== null && Date.parse(received) - Date.parse(item.capturedAt) > SENT_LATER_MS,
    clockFlagged: item.clockFlagged,
    skewSeconds: item.skewSeconds,
    duplicate: punch.duplicate === true,
  };
}

/** The punches of the outbox, newest capture first (the screen shows today's and the waiting ones). */
export function punchItems(items: readonly OutboxItem[]): OutboxItem[] {
  return items.filter((i) => i.command === PUNCH_COMMAND).sort((a, b) => b.capturedAt.localeCompare(a.capturedAt) || b.key.localeCompare(a.key));
}

// ------------------------------------------------------------------ the month and the day (Build item 2, R-1011)
export interface ShiftInfo {
  code: string;
  name: Record<string, string>;
  start: string | null;
  end: string | null;
}

export interface MonthDay {
  date: string;
  /** `present`, `absent`, `late`, `half_day`, `on_leave`, `holiday`, `weekly_off`, `on_duty`, `incomplete`; null: not worked out yet (never shown as absent). */
  result: string | null;
  firstIn: string | null;
  lastOut: string | null;
  workedMinutes: number | null;
  lateMinutes: number | null;
  earlyMinutes: number | null;
  overtimeMinutes: number | null;
  shift: ShiftInfo | null;
  /** `exception_open`, `request_pending`, `locked`. */
  flags: string[];
}

export interface ExceptionRow {
  id: string;
  workDate: string;
  kind: string;
  status: string;
  location: boolean;
  distanceM: number | null;
  review: string | null;
  decidedAt: string | null;
  instanceId: string | null;
  rowVersion: number;
}

export interface RequestRow {
  id: string;
  workDate: string;
  exceptionId: string | null;
  requestedIn: string | null;
  requestedOut: string | null;
  reason: string;
  status: string;
  instanceId: string | null;
  createdAt: string | null;
  updatedAt: string | null;
}

export interface MonthView {
  employmentId: string | null;
  companyId: string | null;
  /** `yyyy-MM`. */
  month: string;
  today: string | null;
  /** Months the company lets the phone keep (`hrm.mobile.attendance_cache_months`). */
  cacheMonths: number;
  days: MonthDay[];
  /** Null when the person may not read them (the server's own permission). */
  exceptions: ExceptionRow[] | null;
  requests: RequestRow[] | null;
}

const list = (v: unknown): Record<string, unknown>[] => (Array.isArray(v) ? v.filter((x): x is Record<string, unknown> => typeof x === 'object' && x !== null) : []);

function shiftOf(raw: unknown): ShiftInfo | null {
  if (typeof raw !== 'object' || raw === null) return null;
  const s = raw as Record<string, unknown>;
  const names = (typeof s.name === 'object' && s.name !== null ? s.name : {}) as Record<string, unknown>;
  return {
    code: str(s.code) ?? '',
    name: Object.fromEntries(Object.entries(names).filter((e): e is [string, string] => typeof e[1] === 'string')),
    start: str(s.start),
    end: str(s.end),
  };
}

function exceptionOf(x: Record<string, unknown>): ExceptionRow {
  return {
    id: str(x.id) ?? '', workDate: str(x.workDate) ?? '', kind: str(x.kind) ?? '', status: str(x.status) ?? '', location: x.location === true, distanceM: num(x.distanceM),
    review: str(x.review), decidedAt: str(x.decidedAt), instanceId: str(x.instanceId), rowVersion: num(x.rowVersion) ?? 0,
  };
}

function requestOf(x: Record<string, unknown>): RequestRow {
  return {
    id: str(x.id) ?? '', workDate: str(x.workDate) ?? '', exceptionId: str(x.exceptionId), requestedIn: str(x.requestedIn), requestedOut: str(x.requestedOut), reason: str(x.reason) ?? '',
    status: str(x.status) ?? '', instanceId: str(x.instanceId), createdAt: str(x.createdAt), updatedAt: str(x.updatedAt),
  };
}

export function readMonth(raw: unknown): MonthView {
  const p = (typeof raw === 'object' && raw !== null ? raw : {}) as Record<string, unknown>;
  return {
    employmentId: str(p.employmentId),
    companyId: str(p.companyId),
    month: str(p.month) ?? '',
    today: str(p.today),
    cacheMonths: Math.max(0, Math.trunc(num(p.cacheMonths) ?? 0)),
    days: list(p.days).map((d) => ({
      date: str(d.date) ?? '', result: str(d.result), firstIn: str(d.firstIn), lastOut: str(d.lastOut), workedMinutes: num(d.workedMinutes), lateMinutes: num(d.lateMinutes),
      earlyMinutes: num(d.earlyMinutes), overtimeMinutes: num(d.overtimeMinutes), shift: shiftOf(d.shift), flags: Array.isArray(d.flags) ? d.flags.filter((f): f is string => typeof f === 'string') : [],
    })),
    exceptions: Array.isArray(p.exceptions) ? list(p.exceptions).map(exceptionOf) : null,
    requests: Array.isArray(p.requests) ? list(p.requests).map(requestOf) : null,
  };
}

export async function fetchMonth(api: ApiClient, month?: string): Promise<MonthView> {
  return readMonth((await api.json('GET', `/api/hrm/me/attendance/month${month ? `?month=${encodeURIComponent(month)}` : ''}`)).body);
}

export interface DayEvent {
  id: string;
  at: string;
  receivedAt: string | null;
  direction: string;
  source: string;
  duplicate: boolean;
  correction: boolean;
  locationResult: string | null;
  exception: boolean;
}

export interface DayView {
  date: string;
  locked: boolean;
  day: (Omit<MonthDay, 'date' | 'flags'> & { processedAt: string | null }) | null;
  events: DayEvent[] | null;
  exceptions: ExceptionRow[] | null;
  requests: RequestRow[] | null;
}

export function readDay(raw: unknown): DayView {
  const p = (typeof raw === 'object' && raw !== null ? raw : {}) as Record<string, unknown>;
  const d = (typeof p.day === 'object' && p.day !== null ? p.day : null) as Record<string, unknown> | null;
  return {
    date: str(p.date) ?? '',
    locked: p.locked === true,
    day: d ? {
      result: str(d.result), firstIn: str(d.firstIn), lastOut: str(d.lastOut), workedMinutes: num(d.workedMinutes), lateMinutes: num(d.lateMinutes), earlyMinutes: num(d.earlyMinutes),
      overtimeMinutes: num(d.overtimeMinutes), shift: shiftOf(d.shift), processedAt: str(d.processedAt),
    } : null,
    events: Array.isArray(p.events) ? list(p.events).map((e) => ({
      id: str(e.id) ?? '', at: str(e.at) ?? '', receivedAt: str(e.receivedAt), direction: str(e.direction) ?? '', source: str(e.source) ?? '', duplicate: e.duplicate === true,
      correction: e.correction === true, locationResult: e.atFieldDuty === true ? 'field_duty' : str(e.locationResult), exception: e.exception === true,
    })) : null,
    exceptions: Array.isArray(p.exceptions) ? list(p.exceptions).map(exceptionOf) : null,
    requests: Array.isArray(p.requests) ? list(p.requests).map(requestOf) : null,
  };
}

export async function fetchDay(api: ApiClient, date: string): Promise<DayView> {
  return readDay((await api.json('GET', `/api/hrm/me/attendance/days/${encodeURIComponent(date)}`)).body);
}

/** The plan of one of the coming days (G25, R-3785): what the published roster, the shift rule or the calendar says; `none` when nothing does. Read online, never kept. */
export interface PlannedDay {
  date: string;
  dayType: string;
  shift: ShiftInfo | null;
  /** The names of the holiday and of the place, when there are any. */
  notes: Record<string, string>[];
}

/** The planned days and whose they are: a number for somebody of the manager's team, null for the person themselves. */
export interface Planned {
  of: string | null;
  days: PlannedDay[];
}

export async function fetchPlanned(api: ApiClient, employment?: string | null): Promise<Planned> {
  const body = (await api.json<unknown>('GET', `/api/hrm/shifts/planned${employment ? `?employment=${employment}` : ''}`)).body as Record<string, unknown> | null;
  return { of: body?.own === false ? str(body.employeeNo) : null, days: list(body?.days).map((d) => ({
    date: str(d.date) ?? '', dayType: str(d.dayType) ?? 'none', shift: d.shiftCode ? shiftOf({ code: d.shiftCode, name: d.shiftName, start: d.start, end: d.end }) : null,
    notes: list([d.holiday, d.place]) as Record<string, string>[],
  })) };
}

/** The person's own positions of a day while the company keeps them (ATT-79; the server writes each read to the access log). Shown only on the day screen, never cached. */
export async function fetchOwnPositions(api: ApiClient, date: string): Promise<{ eventId: string; at: string; latitude: number; longitude: number; accuracyM: number | null }[]> {
  const body = (await api.json<unknown>('GET', `${ROOT}/my-locations?from=${encodeURIComponent(date)}&to=${encodeURIComponent(date)}`)).body;
  return list((body as Record<string, unknown> | null)?.items).flatMap((x) => {
    const p = (typeof x.position === 'object' && x.position !== null ? x.position : {}) as Record<string, unknown>;
    const lat = num(p.latitude);
    const lon = num(p.longitude);
    return lat !== null && lon !== null ? [{ eventId: str(x.eventId) ?? '', at: str(x.capturedAt) ?? '', latitude: lat, longitude: lon, accuracyM: num(p.accuracyM) }] : [];
  });
}

/** The chip of a day: its result word and tone (text and a mark, never colour alone; MUX-05). An unprocessed day says so, never "absent". */
export function dayChip(day: Pick<MonthDay, 'result'>): { code: string; tone: Tone } {
  switch (day.result) {
    case 'present':
      return { code: 'present', tone: 'ok' };
    case 'late':
    case 'half_day':
    case 'incomplete':
      return { code: day.result, tone: 'wait' };
    case 'absent':
      return { code: 'absent', tone: 'bad' };
    case 'on_leave':
    case 'holiday':
    case 'weekly_off':
    case 'on_duty':
      return { code: day.result, tone: 'info' };
    default:
      return { code: 'not_processed', tone: 'info' };
  }
}

/** The month before `month` (`yyyy-MM`), for the calendar's arrows. */
export function shiftMonth(month: string, by: number): string {
  const m = /^(\d{4})-(\d{2})$/.exec(month);
  if (!m) return month;
  const total = Number(m[1]) * 12 + (Number(m[2]) - 1) + by;
  return `${String(Math.floor(total / 12)).padStart(4, '0')}-${String((total % 12) + 1).padStart(2, '0')}`;
}

/**
 * The last months the person looked at, kept in the app's encrypted store for viewing without a connection (Build item 2). The company decides how many
 * (`cacheMonths`, 0 keeps none); only day results, shift names and request statuses are in an answer, never a position. Erased with the database at sign-out and wipe.
 */
export class MonthCache {
  static readonly indexKey = 'hrm.att.months';

  constructor(private readonly kv: KeyValueStore) {}

  private async index(): Promise<string[]> {
    try {
      const raw = JSON.parse((await this.kv.get(MonthCache.indexKey)) ?? '[]') as unknown;
      return Array.isArray(raw) ? raw.filter((m): m is string => typeof m === 'string' && /^\d{4}-\d{2}$/.test(m)) : [];
    } catch {
      return [];
    }
  }

  /** Keeps the answer and drops the oldest months beyond the company's number. */
  async put(view: MonthView): Promise<void> {
    if (!/^\d{4}-\d{2}$/.test(view.month)) return;
    const months = [...new Set([view.month, ...(await this.index())])].sort().reverse();
    const keep = months.slice(0, view.cacheMonths);
    for (const m of months.filter((x) => !keep.includes(x))) await this.kv.remove(`${MonthCache.indexKey}.${m}`);
    if (keep.includes(view.month)) await this.kv.set(`${MonthCache.indexKey}.${view.month}`, JSON.stringify(view));
    await this.kv.set(MonthCache.indexKey, JSON.stringify(keep));
  }

  async get(month: string): Promise<MonthView | null> {
    if (!(await this.index()).includes(month)) return null;
    const raw = await this.kv.get(`${MonthCache.indexKey}.${month}`);
    if (!raw) return null;
    try {
      return readMonth(JSON.parse(raw));
    } catch {
      return null;
    }
  }

  async months(): Promise<string[]> {
    return this.index();
  }

  async clear(): Promise<void> {
    for (const m of await this.index()) await this.kv.remove(`${MonthCache.indexKey}.${m}`);
    await this.kv.remove(MonthCache.indexKey);
  }
}

// ------------------------------------------------------------------ correction requests (Build item 3, R-1012)
export interface RegularizationInput {
  /** `yyyy-MM-dd`; or the exception's day when `exceptionId` is given. */
  workDate: string | null;
  exceptionId?: string | null;
  /** `HH:mm` clock times of the company's day; `outNextDay` puts the time out on the morning after (a night shift). */
  inTime?: string | null;
  outTime?: string | null;
  outNextDay?: boolean;
  reason: string;
  capturedAt?: Date;
}

/** Which fields the form must still fill before it can be queued (shown at once; the server checks every rule again when it arrives). */
export function regularizationGaps(input: RegularizationInput): ('workDate' | 'reason' | 'times')[] {
  const gaps: ('workDate' | 'reason' | 'times')[] = [];
  if (!input.workDate && !input.exceptionId) gaps.push('workDate');
  if (!input.reason.trim()) gaps.push('reason');
  const time = /^([01]\d|2[0-3]):[0-5]\d$/;
  const inOk = !input.inTime || time.test(input.inTime);
  const outOk = !input.outTime || time.test(input.outTime);
  // The server needs a time in or a time out for every correction, an explanation of an exception included (review S1.68 M1).
  if (!inOk || !outOk || (!input.inTime && !input.outTime)) gaps.push('times');
  return gaps;
}

/**
 * The outbox request of a correction (the explanation of an exception, a correction of a day, or missing attendance): the S1.30a request body sent as the mobile command
 * `hrm.attendance.regularization`. It may be queued without a connection; when it arrives the server checks it (period lock, a request already waiting, the reason) and
 * starts the approval route. It never changes the day by itself.
 */
export function regularizationRequest(input: RegularizationInput): EnqueueRequest {
  const body: Record<string, unknown> = { reason: input.reason.trim() };
  if (input.exceptionId) body.exceptionId = input.exceptionId;
  if (input.workDate) body.workDate = input.workDate;
  if (input.inTime) body.requestedInTime = input.inTime;
  if (input.outTime) {
    body.requestedOutTime = input.outTime;
    if (input.outNextDay) body.requestedOutDayOffset = 1;
  }
  return { command: REGULARIZATION_COMMAND, path: REGULARIZATION_PATH, body, capturedAt: input.capturedAt };
}

export function regularizationItems(items: readonly OutboxItem[]): OutboxItem[] {
  return items.filter((i) => i.command === REGULARIZATION_COMMAND).sort((a, b) => b.capturedAt.localeCompare(a.capturedAt));
}

// ------------------------------------------------------------------ plain-language codes (Build item 5; MUX-08)
/**
 * The text key of a refusal or failure code, under `att.reason.*` in the app's catalogue. A server code (`errors.hrm.location.outside`) keeps its last part; the app's own
 * conditions (permission denied, no fix, mock) have their own words. Unknown codes fall back to the generic text, never to the raw code.
 */
export function reasonCode(code: string | null): string {
  if (!code) return 'generic';
  const known: Record<string, string> = {
    'errors.hrm.attendance.request.period_locked': 'period_locked',
    'errors.hrm.attendance.request.already_pending': 'already_pending',
    'errors.hrm.attendance.request.exception_mismatch': 'exception_mismatch',
    'errors.hrm.attendance.request.employment_closed': 'employment_closed',
    'errors.sync.outside_backdating_window': 'too_old',
    'errors.sync.online_only': 'online_only',
    'errors.sync.capture_in_future': 'clock_ahead',
    'errors.sync.not_employed_at_capture': 'not_employed',
    'errors.iam.device.blocked': 'device_blocked',
    'errors.iam.device.not_trusted': 'device_not_trusted',
    'errors.iam.step_up.required': 'device_not_trusted',
    'errors.client.offline': 'offline',
  };
  if (known[code]) return known[code] as string;
  if (code === 'errors.data.required') return 'required';
  const request = /^errors\.hrm\.attendance\.request\.([a-z_]+)$/.exec(code);
  if (request) return request[1] as string;
  const location = /^errors\.hrm\.location\.([a-z_]+)$/.exec(code);
  return location ? (location[1] as string) : 'generic';
}

// ------------------------------------------------------------------ a returned location review (slice S1.68c, R-1020, review S1.68 L2)
/** A location exception whose review the reviewer sent back to the person: they answer with a reason and, if they like, proof files, then it goes to the reviewer again. */
export interface ReturnedReview {
  id: string;
  workDate: string;
  kind: string;
  /** What the person said last time. */
  reason: string | null;
  rowVersion: number;
}

export const EXCEPTION_OWNER_TYPE = 'hrm.attendance_exceptions';
export const REGULARIZATION_OWNER_TYPE = 'hrm.regularization_requests';

export function readReturnedReviews(raw: unknown): ReturnedReview[] {
  return list((raw as Record<string, unknown> | null)?.items)
    .filter((x) => x.status === 'open' && x.reviewStatus === 'returned')
    .map((x) => ({ id: str(x.id) ?? '', workDate: str(x.workDate) ?? '', kind: str(x.kind) ?? '', reason: str(x.reason), rowVersion: num(x.rowVersion) ?? 0 }));
}

export async function fetchReturnedReviews(api: ApiClient): Promise<ReturnedReview[]> {
  return readReturnedReviews((await api.json<unknown>('GET', `${ROOT}/my-location-exceptions`)).body);
}

/** Answers a returned review (needs a connection): the server wants a reason and sends it to the reviewer again. */
export async function answerReturnedReview(api: ApiClient, review: Pick<ReturnedReview, 'id' | 'rowVersion'>, reason: string): Promise<void> {
  await api.json('POST', `${ROOT}/location-exceptions/${encodeURIComponent(review.id)}/resubmit`, { reason: reason.trim(), rowVersion: review.rowVersion });
}
