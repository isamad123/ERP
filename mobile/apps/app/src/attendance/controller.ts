// The attendance controller of the app (slice S1.68a Build items 1 to 5; FR-HRM-MOB-40 to -47, ATT-43, ATT-46, ATT-56, ATT-63, OFF-03, OFF-05, OFF-08, OFF-14, MUX-08; R-1013 to
// R-1018). It runs the steps of a punch and of a correction (notice, location permission, one foreground fix, the outbox, the send) and the reads of the month and the day,
// and reports what happened. It decides nothing the server decides: whether a punch counts, its distance and whether a day may still be corrected are the server's answer.
import {
  acknowledgeNotice, answerReturnedReview, fetchDay, fetchMonth, fetchNotice, fetchOwnPositions, fetchPlanned, fetchReturnedReviews, MonthCache, needsNotice, OfflineError, punchItems, punchRequest, punchView, readNotice,
  regularizationGaps, regularizationRequest,
} from '@erp/mobile-api-client';
import type {
  PlannedDay,
  ApiClient, Clock, DayView, KeyValueStore, MonthView, NoFix, NoticeView, Outbox, OutboxItem, PunchDirection, PunchView, RegularizationInput, ReturnedReview,
} from '@erp/mobile-api-client';
import type { LocationPort } from './location';

/**
 * How long the phone listens for a position at a punch, and when it stops early (R-1016 as amended by review S1.68 M5): at the accuracy the person's policy asks for (served
 * with the notice) or 20 m, whichever is smaller; when the policy's number is not known, only at 5 m, else it keeps the best fix of the whole window. The server judges.
 */
export const FIX_TIMEOUT_MS = 20_000;
export const GOOD_ENOUGH_M = 20;
export const GOOD_ENOUGH_UNKNOWN_M = 5;

export function goodEnoughM(threshold: number | null): number {
  return threshold !== null && threshold > 0 ? Math.min(threshold, GOOD_ENOUGH_M) : GOOD_ENOUGH_UNKNOWN_M;
}

const NOTICE_REFUSALS = new Set(['errors.hrm.location.notice_not_acknowledged']);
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
  private correcting = false;
  private notice: NoticeView | null = null;

  constructor(private readonly d: AttendanceDeps) {}

  /** Another person uses the phone now: the notice the last one accepted counts for nobody else (R-1802). */
  forget(): void {
    this.notice = null;
  }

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
      // Asked again at every punch while online (review S1.68 M3: a new version published while the screen is open must be shown); the kept copy without a connection.
      const notice = await this.loadNotice();
      if (notice && needsNotice(notice)) return { kind: 'notice', notice };
      let location: PunchViewLocation = 'not_asked';
      // A company that switched location on without a notice (R-1805): no position is taken; the server refuses the punch and says why.
      if (notice?.locationEnabled && notice.notice) location = await this.position(notice.accuracyThresholdM);
      const capturedAt = this.d.clock.now();
      const item = await outbox.enqueue(punchRequest({
        companyId: notice?.companyId ?? null, direction, location, offline: this.d.seemsOffline(), reason, capturedAt,
      }));
      await this.d.changed();
      const sent = await this.send(outbox, item);
      // The server says a newer notice must be accepted first (published since the phone last asked): show it; the refused capture is removed, the person punches again.
      if (sent.state === 'rejected' && sent.reason && NOTICE_REFUSALS.has(sent.reason)) {
        const fresh = await this.loadNotice();
        if (fresh && needsNotice(fresh)) {
          await outbox.discard(sent.key);
          await this.d.changed();
          return { kind: 'notice', notice: fresh };
        }
      }
      return { kind: 'sent', view: punchView(sent), location: typeof location === 'object' ? null : location };
    } finally {
      this.busy = false;
    }
  }

  private async position(threshold: number | null): Promise<PunchViewLocation> {
    const l = this.d.location;
    if (!(await l.servicesEnabled())) return 'services_disabled';
    let permission = await l.permission();
    if (permission !== 'granted') {
      const asked = await l.request();
      permission = asked === 'granted' ? 'granted' : 'denied';
    }
    if (permission !== 'granted') return 'permission_denied';
    return (await l.fix(FIX_TIMEOUT_MS, goodEnoughM(threshold))) ?? 'no_fix';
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
  async requestCorrection(input: RegularizationInput): Promise<{ kind: 'gaps'; gaps: ReturnType<typeof regularizationGaps> } | { kind: 'unavailable' } | { kind: 'busy' } | { kind: 'sent'; item: OutboxItem }> {
    const gaps = regularizationGaps(input);
    if (gaps.length > 0) return { kind: 'gaps', gaps };
    const outbox = this.d.outbox();
    if (!outbox) return { kind: 'unavailable' };
    if (this.correcting) return { kind: 'busy' }; // review S1.68 L4: a second tap makes no second request
    this.correcting = true;
    try {
      const item = await outbox.enqueue(regularizationRequest({ ...input, capturedAt: this.d.clock.now() }));
      await this.d.changed();
      return { kind: 'sent', item: await this.send(outbox, item) };
    } finally {
      this.correcting = false;
    }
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

  /** The planned shifts of the coming four weeks (G25, R-3785). */
  async planned(): Promise<Loaded<PlannedDay[]>> {
    const api = this.d.api();
    if (!api) return { kind: 'offline' };
    try {
      return { kind: 'server', value: await fetchPlanned(api) };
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

  /** Location reviews the reviewer sent back to the person (online only; a help: an error shows nothing here, never blocks the month). */
  async returnedReviews(): Promise<Loaded<ReturnedReview[]>> {
    const api = this.d.api();
    if (!api) return { kind: 'offline' };
    try {
      return { kind: 'server', value: await fetchReturnedReviews(api) };
    } catch (error) {
      return error instanceof OfflineError ? { kind: 'offline' } : { kind: 'error', code: (error as { code?: string }).code ?? 'errors.client.unknown' };
    }
  }

  /** Sends the answer to a returned review (needs a connection). */
  async answerReview(review: ReturnedReview, reason: string): Promise<{ kind: 'done' } | { kind: 'gaps' } | { kind: 'offline' } | { kind: 'refused'; code: string }> {
    if (!reason.trim()) return { kind: 'gaps' };
    const api = this.d.api();
    if (!api) return { kind: 'offline' };
    try {
      await answerReturnedReview(api, review, reason);
      return { kind: 'done' };
    } catch (error) {
      return error instanceof OfflineError ? { kind: 'offline' } : { kind: 'refused', code: (error as { code?: string }).code ?? 'errors.client.unknown' };
    }
  }
}

type PunchViewLocation = Parameters<typeof punchRequest>[0]['location'];

/** The phone's own month (`yyyy-MM`) from its clock: only for choosing the kept copy when the server cannot be asked. */
export function phoneMonth(now: Date): string {
  return `${String(now.getFullYear()).padStart(4, '0')}-${String(now.getMonth() + 1).padStart(2, '0')}`;
}
