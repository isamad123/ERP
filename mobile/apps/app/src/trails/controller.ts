// The work-time trail on the phone (slice S1.81e, CR-199 Part B2; R-2260 to R-2271). The controller stands between the server's words and the phone's service: it starts the service only when the
// server says that a session is open for this person on this phone, stops it for every reason the phone can know itself, hands what the service holds to the queue, and erases it when the
// person's yes or the company's right is gone. It decides nothing about a point and never sees one but to pass it on; nothing here is logged.
import { ApiError, OfflineError, PUNCH_COMMAND, TRAIL_BATCH, TRAIL_COMMAND, decideTrail, fetchMyTrail, fetchMyTrailDay, notJudged, trailBatch, trailOver, trailRefused } from '@erp/mobile-api-client';
import type { ApiClient, KeyValueStore, MyTrail, Outbox, TrailDay, TrailDecision } from '@erp/mobile-api-client';
import type { TrailNative, TrailStatus } from '../../modules/erp-trail/src';
import { Guarded } from '../work/base';
import type { Acted, Loaded } from '../work/base';

/** A withdrawal the server has not heard yet: kept until it has, so recording does not go on in between. */
const WITHDRAWING = 'hrm.trail.withdraw';

export interface TrailsDeps {
  api(): ApiClient | null;
  outbox(): Outbox | null;
  store(): KeyValueStore | null;
  native: TrailNative | null;
  language(): 'en' | 'ur';
  /** The words of the notification, in the person's language. */
  words(): { channel: string; title: string; on: string; quiet: string };
  /** The company's licence as the policy says it; without it nothing is asked. */
  offered(): boolean;
  /** Shows the system's questions for the notification and the location, where they were not answered; `settings`: opens the phone's settings when they were refused for good. */
  allow(settings: boolean): Promise<void>;
}

/** What the bar and the page say about now. */
export type TrailMood = 'none' | 'ask' | 'on' | 'pause' | 'break' | 'quiet' | 'hidden' | 'blocked';

export class TrailsController extends Guarded {
  my: MyTrail | null = null;
  status: TrailStatus | null = null;
  private readonly listeners = new Set<() => void>();
  private person = 0;
  /** The newest punch and its state, as last acted on; null before the first look at the queue. */
  private punch: string | null = null;
  /** The server has not heard yet that the person took their yes back. */
  private owing = false;
  private work: Promise<unknown> = Promise.resolve();
  /** The queue of the opening of the app in which the server was last asked: every unlock opens a new one. */
  private asked: Outbox | null = null;

  constructor(private readonly d: TrailsDeps) {
    super(d.api);
    d.native?.addListener('onTrail', () => this.refresh());
  }

  subscribe(listener: () => void): () => void {
    this.listeners.add(listener);
    return () => this.listeners.delete(listener);
  }

  private refresh(): void {
    this.status = this.d.native?.status() ?? null;
    for (const l of this.listeners) l();
  }

  /** Another person uses the phone, or nobody: what was asked for the last one counts no more (R-1802). The service's files go with the encrypted store. */
  forget(): void {
    this.person += 1;
    this.my = null;
    this.punch = null;
    this.owing = false;
    this.refresh();
  }

  get mood(): TrailMood {
    const s = this.status;
    if (s?.open) {
      if (s.quiet === 'pause' || s.quiet === 'break') return s.quiet;
      if (!s.visible) return 'hidden';
      return !s.running || s.quiet ? 'quiet' : 'on';
    }
    if (this.my?.session?.thisPhone && s && !s.permitted) return 'blocked';
    return this.my?.why === 'not_answered' && this.my.notice ? 'ask' : 'none';
  }

  /** One thing at a time: a tap, a synchronisation and an answer must not start and stop the service across each other. */
  private inTurn<T>(step: () => Promise<T>): Promise<T> {
    const next = this.work.then(step);
    this.work = next.catch(() => undefined);
    return next;
  }

  // ------------------------------------------------------------------ what the shell calls
  /** Before a synchronisation: ask the server where there is something to ask, then hand over what the service holds. */
  before(): Promise<void> {
    return this.inTurn(async () => {
      this.refresh();
      const opening = this.d.outbox();
      if (this.asked !== opening || this.my === null || this.status?.open || this.owing) await this.look();
      this.asked = opening;
      await this.drain();
    });
  }

  /** The person has the app before them again, perhaps from the phone's settings: a service that could not start, or was stopped, is asked for at once and not at the next synchronisation. */
  back(): Promise<void> {
    return this.inTurn(async () => {
      const blocked = this.mood === 'blocked';
      this.refresh();
      if (blocked || (this.status?.open && !this.status.running)) await this.look();
    });
  }

  /** After a synchronisation or an action: what the person tapped, and what the server answered to a batch. */
  after(): Promise<void> {
    return this.inTurn(() => this.follow());
  }

  /** The session of the app is over: so is the trail on this phone. What it holds stays sealed for the same person's next sign-in, or is erased with their data. */
  over(): void {
    this.person += 1; // an answer still under way starts nothing any more
    void this.d.native?.finish().then(() => this.refresh()).catch(() => undefined);
  }

  // ------------------------------------------------------------------ the server's words
  private async look(): Promise<void> {
    const api = this.d.api();
    const { native } = this.d;
    if (!api || !native) return;
    if (!this.d.offered() && !native.status().session) return;
    const { person } = this;
    let my: MyTrail | null = null;
    try {
      const said = await this.d.store()?.get(WITHDRAWING);
      if (said) await this.tellWithdrawal(api, JSON.parse(said) as { companyId: string; versionNo: number });
      this.owing = false;
      my = await fetchMyTrail(api, this.d.language());
    } catch (error) {
      // Only a clear "there is nothing here for you" counts (the licence or the right is gone, R-2269). No connection, a failing server or a shut customer say nothing about the trail.
      if (!(error instanceof ApiError) || ![400, 403, 404].includes(error.status) || notJudged(error)) return;
    }
    if (person !== this.person) return;
    this.my = my;
    const held = native.status();
    if (my === null || ['off', 'declined', 'withdrawn'].includes(my.why ?? '')) {
      if (held.session) await this.drop();
    } else if (my.session?.thisPhone && my.session.remainingMs > 0 && my.rules) {
      const { rules, session } = my;
      await native.begin({
        session: session.id, intervalMs: rules.intervalMinutes * 60_000, movementM: rules.movementM, ceilingM: rules.accuracyM, maxPoints: rules.maxPoints, batteryFloor: rules.batteryFloor,
        pauseMs: rules.pauseMinutes * 60_000, pausesPerDay: rules.pausesPerDay, remainingMs: session.remainingMs, agoMs: session.agoMs, ...this.d.words(),
      });
    } else if (held.open) {
      await native.finish(); // ended elsewhere, or it belongs to another phone; what was taken before stays and is judged
    }
    this.refresh();
  }

  private async tellWithdrawal(api: ApiClient, said: { companyId: string; versionNo: number }): Promise<void> {
    try {
      await decideTrail(api, said.companyId, said.versionNo, this.d.language(), 'withdrawn');
    } catch (error) {
      if (!(error instanceof ApiError) || error.status !== 409) throw error; // 409: there is nothing to withdraw any more
    }
    await this.d.store()?.remove(WITHDRAWING);
  }

  // ------------------------------------------------------------------ the queue
  private async drain(): Promise<void> {
    const outbox = this.d.outbox();
    const { native } = this.d;
    if (!outbox || !native) return;
    for (;;) {
      const held = await native.first(TRAIL_BATCH);
      const { request, used } = trailBatch(held);
      if (used === 0) return;
      if (request) await outbox.enqueue(request); // in the encrypted store first, then out of the service's file: killed in between, the server refuses the second copy as a duplicate
      await native.drop(used);
    }
  }

  private async follow(): Promise<void> {
    const outbox = this.d.outbox();
    const { native } = this.d;
    if (!outbox || !native) return;
    const items = await outbox.list();
    for (const item of items) {
      if (item.command !== TRAIL_COMMAND || (item.state !== 'accepted' && item.state !== 'rejected')) continue;
      await outbox.discard(item.key);
      const mine = (item.body as { sessionId?: string }).sessionId === native.status().session;
      if (item.state === 'accepted' && mine && trailOver(item.detail)) await native.finish();
      // "not this session" about an earlier session says nothing about the one that runs now.
      if (item.state === 'rejected' && trailRefused(item.reason) && (mine || !item.reason?.endsWith('session_unknown'))) await this.drop();
    }
    const last = items.filter((i) => i.command === PUNCH_COMMAND).pop();
    const now = last ? `${last.key} ${last.state}` : '';
    const before = this.punch;
    this.punch = now;
    if (last && now !== before) {
      const direction = (last.body as { direction?: string }).direction;
      // The person's own tap counts at once, before any answer (R-2264). Only when the server refuses it, or for a check-in, is the server asked what holds (at the start it was asked already).
      if (last.state !== 'rejected' && direction === 'out') await native.finish();
      else if (last.state !== 'rejected' && direction === 'break_out') await native.rest('break');
      else if (last.state !== 'rejected' && direction === 'break_in') await (native.status().quiet === 'break' && native.rest(null));
      else if (last.state !== 'captured' && last.state !== 'uploading' && before !== null) await this.look();
    }
    this.refresh();
  }

  /** Stop, and nothing of the trail is left on the phone (R-2269). */
  private async drop(): Promise<void> {
    await this.d.native?.erase();
    await this.d.outbox()?.forget(TRAIL_COMMAND);
    this.refresh();
  }

  // ------------------------------------------------------------------ the person
  /** The page is opened: the server's words of now. */
  open(): Promise<void> {
    return this.inTurn(() => this.look());
  }

  answer(decision: TrailDecision): Promise<Acted<void>> {
    return this.inTurn(async () => {
      const { my } = this;
      const versionNo = my?.notice?.versionNo ?? 0;
      if (!my) return { kind: 'offline' };
      if (decision === 'withdrawn') {
        // Taking the yes back works at once and without a connection: the phone stops and forgets now, and the server is told as soon as it can be.
        await this.d.store()?.set(WITHDRAWING, JSON.stringify({ companyId: my.companyId, versionNo }));
        this.owing = true;
        this.my = { ...my, why: 'withdrawn', decision: 'withdrawn', recorded: false, session: null };
        await this.drop();
        await this.look();
        return this.owing ? { kind: 'refused', code: 'withdraw_waiting' } : { kind: 'done', value: undefined };
      }
      const done = await this.act((api) => decideTrail(api, my.companyId, versionNo, this.d.language(), decision));
      if (decision === 'accepted' && done.kind === 'done') await this.d.allow(false);
      await this.look();
      return done;
    });
  }

  /** `pause` for personal reasons, or go on. False when the company's rules allow no (further) pause. */
  pause(on: boolean): Promise<boolean> {
    return this.inTurn(async () => {
      const done = (await this.d.native?.rest(on ? 'pause' : null)) ?? false;
      this.refresh();
      return done;
    });
  }

  /** The person changed the phone's settings, or wants to be asked again. */
  allowAgain(): Promise<void> {
    return this.inTurn(async () => {
      await this.d.allow(true);
      await this.look();
    });
  }

  day(date: string): Promise<Loaded<TrailDay>> {
    return this.read((api) => (this.my ? fetchMyTrailDay(api, this.my.companyId, date) : Promise.reject(new OfflineError(null))));
  }
}
