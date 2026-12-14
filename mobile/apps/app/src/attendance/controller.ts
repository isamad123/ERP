// The attendance controller of the app (slice S1.68a Build items 1 to 5; FR-HRM-MOB-40 to -47, ATT-43, ATT-46, ATT-56, ATT-63, OFF-03, OFF-05, OFF-08, OFF-14, MUX-08; R-1013 to
// R-1018). It runs the steps of a punch and of a correction (notice, location permission, one foreground fix, the outbox, the send) and the reads of the month and the day,
// and reports what happened. It decides nothing the server decides: whether a punch counts, its distance and whether a day may still be corrected are the server's answer.
import {
  acknowledgeNotice, fetchDay, fetchMonth, fetchNotice, fetchOwnPositions, MonthCache, needsNotice, OfflineError, punchItems, punchRequest, punchView, readNotice,
  regularizationGaps, regularizationRequest,
} from '@erp/mobile-api-client';
import type {
  ApiClient, Clock, DayView, KeyValueStore, MonthView, NoFix, NoticeView, Outbox, OutboxItem, PunchDirection, PunchView, RegularizationInput,
} from '@erp/mobile-api-client';
import type { LocationPort } from './location';

/** How long the phone listens for a position at a punch, and the accuracy at which it stops early (R-1016; the server judges the accuracy against the policy). */
export const FIX_TIMEOUT_MS = 20_000;
export const GOOD_ENOUGH_M = 20;
const NOTICE_KEY = 'hrm.att.notice';

export interface AttendanceDeps {
  api(): ApiClient | null;
  outbox(): Outbox | null;
  store(): KeyValueStore | null;
  location: LocationPort;
  clock: Clock;
  language(): string;
  /** The last synchronisation found no connection. */
  seemsOffline(): boolean;
  /** The outbox changed: the shell refreshes its status. */
  changed(): Promise<void>;
}

export type PunchOutcome =
  | { kind: 'busy' }
  /** The offline limit locked the phone's data (or the session is not running): nothing can be captured. */
  | { kind: 'unavailable' }
  /** The company's notice must be read and accepted first (ATT-43). */
  | { kind: 'notice'; notice: NoticeView }
  /** Captured; `view` is the server's answer when it came, else the queued state. `location` says why no position was sent, when none was. */
  | { kind: 'sent'; view: PunchView; location: NoFix | null };

export type Loaded<T> = { kind: 'server'; value: T } | { kind: 'cache'; value: T } | { kind: 'offline' } | { kind: 'error'; code: string };

export class AttendanceController {
  private busy = false;
  private notice: NoticeView | null = null;

  constructor(private readonly d: AttendanceDeps) {}

  /** The notice as last known: from the server when it answers, else the copy kept on the phone (its text only; no personal data). */
  async loadNotice(): Promise<NoticeView | null> {
    const api = this.d.api();
    if (api) {
      try {
        this.notice = await fetchNotice(api, this.d.language());
        await this.d.store()?.set(NOTICE_KEY, JSON.stringify(this.notice));
        return this.notice;
      } catch (error) {
        if (!(error instanceof OfflineError)) return this.notice;
      }
    }
    if (!this.notice) {
      const raw = await this.d.store()?.get(NOTICE_KEY);
      if (raw) {
        try {
          this.notice = readNotice(JSON.parse(raw));
        } catch {
          this.notice = null;
        }
      }
    }
    return this.notice;
  }

  /** The person accepted the notice they read (online only; a newer version published meanwhile is fetched and shown again). */
  async acceptNotice(): Promise<'acknowledged' | 'changed' | 'offline'> {
    const api = this.d.api();
    if (!api || !this.notice) return 'offline';
    try {
      const answer = await acknowledgeNotice(api, this.notice, this.d.language());
      if (answer === 'changed') {
        await this.loadNotice();
        return 'changed';
      }
      this.notice = { ...this.notice, acknowledged: true };
      await this.d.store()?.set(NOTICE_KEY, JSON.stringify(this.notice));
      return 'acknowledged';
    } catch (error) {
      if (error instanceof OfflineError) return 'offline';
      throw error;
    }
  }

  /**
   * A punch (Build item 1). A second tap while one is being captured does nothing (duplicate tap protection; each capture also has its own idempotency key, so a resend is the
   * same punch). With location on and the notice accepted, the phone asks for the foreground permission if needed and takes one fix; without it the punch says why and the
   * server's policy decides (reject, flag or time only). When the company's choice is not known yet (never online), no position is taken: the server then asks for the
   * notice first (R-1017). The punch goes through the outbox, so it is kept on the phone until the server's receipt.
   */
  async punch(direction: PunchDirection, reason?: string | null): Promise<PunchOutcome> {
    if (this.busy) return { kind: 'busy' };
    this.busy = true;
    try {
      const outbox = this.d.outbox();
      if (!outbox) return { kind: 'unavailable' };
      const notice = this.notice ?? (await this.loadNotice());
      if (notice && needsNotice(notice)) return { kind: 'notice', notice };
      let location: PunchViewLocation = 'not_asked';
      if (notice?.locationEnabled) location = await this.position();
      const capturedAt = this.d.clock.now();
      const item = await outbox.enqueue(punchRequest({
        companyId: notice?.companyId ?? null, direction, location, offline: this.d.seemsOffline(), reason, capturedAt,
      }));
      await this.d.changed();
      const sent = await this.send(outbox, item);
      return { kind: 'sent', view: punchView(sent), location: typeof location === 'object' ? null : location };
    } finally {
      this.busy = false;
    }
  }

  private async position(): Promise<PunchViewLocation> {
    const l = this.d.location;
    if (!(await l.servicesEnabled())) return 'services_disabled';
    let permission = await l.permission();
    if (permission !== 'granted') {
      const asked = await l.request();
      permission = asked === 'granted' ? 'granted' : 'denied';
    }
    if (permission !== 'granted') return 'permission_denied';
    return (await l.fix(FIX_TIMEOUT_MS, GOOD_ENOUGH_M)) ?? 'no_fix';
  }

  /** Sends what is waiting (this item included) and reads the item back as the server left it. A session refusal stays the session's business (sign-in, wipe). */
  private async send(outbox: Outbox, item: OutboxItem): Promise<OutboxItem> {
    try {
      await outbox.flush(true);
    } catch {
      // 401: the session flow takes over; the item stays queued with its key
    }
    await this.d.changed();
    return (await outbox.list()).find((i) => i.key === item.key) ?? item;
  }

  /** The punches on this phone, newest first, as the person sees them (OFF-05). */
  async punches(): Promise<PunchView[]> {
    return punchItems((await this.d.outbox()?.list()) ?? []).map(punchView);
  }

  /** Location is off or not allowed: the phone's settings page, where the person can change it. */
  openLocationSettings(): void {
    this.d.location.openSettings();
  }

  /** Removes a refused punch from the list (the person punches again instead: a refusal is the server's final word for that capture). */
  async discard(key: string): Promise<void> {
    await this.d.outbox()?.discard(key);
    await this.d.changed();
  }

  /** A correction request (Build item 3): queued like a punch; the server checks it when it arrives and starts the approval. */
  async requestCorrection(input: RegularizationInput): Promise<{ kind: 'gaps'; gaps: ReturnType<typeof regularizationGaps> } | { kind: 'unavailable' } | { kind: 'sent'; item: OutboxItem }> {
    const gaps = regularizationGaps(input);
    if (gaps.length > 0) return { kind: 'gaps', gaps };
    const outbox = this.d.outbox();
    if (!outbox) return { kind: 'unavailable' };
    const item = await outbox.enqueue(regularizationRequest({ ...input, capturedAt: this.d.clock.now() }));
    await this.d.changed();
    return { kind: 'sent', item: await this.send(outbox, item) };
  }

  /**
   * A month (Build item 2): from the server, kept for viewing without a connection as the company allows; without a connection the phone's copy, labelled so. The current
   * month without a server answer is the phone's own month.
   */
  async month(month?: string): Promise<Loaded<MonthView>> {
    const store = this.d.store();
    const cache = store ? new MonthCache(store) : null;
    const api = this.d.api();
    if (api) {
      try {
        const view = await fetchMonth(api, month);
        await cache?.put(view);
        return { kind: 'server', value: view };
      } catch (error) {
        if (!(error instanceof OfflineError)) return { kind: 'error', code: (error as { code?: string }).code ?? 'errors.client.unknown' };
      }
    }
    const wanted = month ?? phoneMonth(this.d.clock.now());
    const held = await cache?.get(wanted);
    return held ? { kind: 'cache', value: held } : { kind: 'offline' };
  }

  /** One day with its punches (online only: the day screen also offers the person's own positions, which are never kept on the phone). */
  async day(date: string): Promise<Loaded<DayView>> {
    const api = this.d.api();
    if (!api) return { kind: 'offline' };
    try {
      return { kind: 'server', value: await fetchDay(api, date) };
    } catch (error) {
      return error instanceof OfflineError ? { kind: 'offline' } : { kind: 'error', code: (error as { code?: string }).code ?? 'errors.client.unknown' };
    }
  }

  /** The person's own positions of a day (ATT-79), read when they ask; the server records the read in its access log. */
  async positions(date: string): Promise<Loaded<Awaited<ReturnType<typeof fetchOwnPositions>>>> {
    const api = this.d.api();
    if (!api) return { kind: 'offline' };
    try {
      return { kind: 'server', value: await fetchOwnPositions(api, date) };
    } catch (error) {
      return error instanceof OfflineError ? { kind: 'offline' } : { kind: 'error', code: (error as { code?: string }).code ?? 'errors.client.unknown' };
    }
  }
}

type PunchViewLocation = Parameters<typeof punchRequest>[0]['location'];

/** The phone's own month (`yyyy-MM`) from its clock: only for choosing the kept copy when the server cannot be asked. */
export function phoneMonth(now: Date): string {
  return `${String(now.getFullYear()).padStart(4, '0')}-${String(now.getMonth() + 1).padStart(2, '0')}`;
}
