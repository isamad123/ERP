// The work-time trail on the phone (slice S1.81e, CR-199 Part B2; R-2260 to R-2271). The controller stands between the server's words and the phone's service: it starts the service only when the
// server says that a session is open for this person on this phone, stops it for every reason the phone can know itself, hands what the service holds to the queue, and erases it when the
// person's yes or the company's right is gone. It decides nothing about a point and never sees one but to pass it on; nothing here is logged.
import { ApiError, OfflineError, PUNCH_COMMAND, TRAIL_BATCH, TRAIL_COMMAND, decideTrail, fetchMyTrail, fetchMyTrailDay, customerShut, notJudged, trailBatch, trailOver, trailRefused } from '@erp/mobile-api-client';
import type { ApiClient, KeyValueStore, MyTrail, Outbox, OutboxItem, TrailDay, TrailDecision } from '@erp/mobile-api-client';
import type { TrailNative, TrailStatus } from '../../modules/erp-trail/src';
import { Guarded } from '../work/base';
import type { Acted, Loaded } from '../work/base';

/** The server's last answer, in the encrypted store: without a connection the person still finds the pause and the way to take their yes back (R-2277). No position is in it. */
const SAID = 'hrm.trail.said';
/** What must outlive a sign-out, a wipe and somebody else's sign-in, in the phone's secure store by person (R-2275, R-2276). No position, place or time is in it. */
const NOTES = 'erp.trail.notes';

interface Note {
  /** They took their yes back and the server has not heard it. */
  withdrawn?: { companyId: string; versionNo: number };
  /** They checked out on this phone and no later check-in of theirs was taken by the server. */
  out?: true;
}

/** The server rounds the difference of the clocks to a second for each batch: a point at exactly the interval could count as too soon (review L4). */
const SLACK = 2_000;

const directionOf = (i: OutboxItem) => (i.body as { direction?: string } | null)?.direction;
/** The server has taken it. A refused punch never happened. */
const taken = (i: OutboxItem) => i.state === 'accepted' || i.state === 'in_review';

export interface TrailsDeps {
  api(): ApiClient | null;
  outbox(): Outbox | null;
  store(): KeyValueStore | null;
  /** The phone's secure store, and whose session is open (never shown or sent). */
  secure: { get(key: string): Promise<string | null>; set(key: string, value: string): Promise<void> };
  owner(): Promise<string | null>;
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
  /** The server has not heard yet that the person took their yes back; also here, for a phone that could not write it down. */
  private owed: Note['withdrawn'] | null = null;
  /** The server is asked after this synchronisation. */
  private due = false;
  /** When the answer on show is from, if the server could not be asked since. */
  recalled: string | null = null;
  private work: Promise<unknown> = Promise.resolve();
  /** The queue of the opening of the app in which the server last answered: every unlock opens a new one. */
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
    this.owed = null;
    this.recalled = null;
    this.due = false;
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
  /**
   * Before a synchronisation: a yes taken back goes first, so that no check-in waiting in the queue opens a session on it. The question to the server comes after the queue was sent
   * (`after`): before, it does not know yet that the person has checked out (R-2275).
   */
  before(): Promise<void> {
    return this.inTurn(async () => {
      this.refresh();
      this.due ||= this.asked !== this.d.outbox() || this.my === null || !!this.status?.open || !!this.status?.held;
      await this.told();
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

  /** After a synchronisation or an action: what the person tapped, what the server says now, and then what the service holds. */
  after(): Promise<void> {
    return this.inTurn(async () => {
      await this.follow();
      if (!this.due) return;
      const opening = this.d.outbox();
      if (!(await this.look())) return;
      this.due = false;
      this.asked = opening;
      await this.send();
    });
  }

  /** What waits for the server and would be lost with the person's data (FR-HRM-OFF-12). */
  waiting(): number {
    return (this.d.native?.status().held ? 1 : 0) + (this.owed ? 1 : 0);
  }

  /** The session of the app is over: so is the trail on this phone. What it holds stays sealed for the same person's next sign-in, or is erased with their data. */
  over(): void {
    this.person += 1; // an answer still under way starts nothing any more
    void this.d.native?.finish().then(() => this.refresh()).catch(() => undefined);
  }

  // ------------------------------------------------------------------ what is remembered
  private async note(change?: (note: Note) => void): Promise<Note> {
    const owner = (await this.d.owner()) ?? '-';
    const all = JSON.parse((await this.d.secure.get(NOTES)) ?? '{}') as Record<string, Note>;
    const note = all[owner] ?? {};
    if (change) {
      const before = JSON.stringify(note);
      change(note);
      if (JSON.stringify(note) !== before) await this.d.secure.set(NOTES, JSON.stringify({ ...all, [owner]: note }));
    }
    return note;
  }

  /** Tells the server of a yes taken back, if that is owed. False: it still is, so nothing is asked and nothing starts. */
  private async told(): Promise<boolean> {
    const owed = this.owed ?? (await this.note()).withdrawn;
    if (!owed) return true;
    this.owed = owed;
    const api = this.d.api();
    const { person } = this;
    if (!api) return false;
    try {
      await decideTrail(api, owed.companyId, owed.versionNo, this.d.language(), 'withdrawn');
    } catch (error) {
      if (!(error instanceof ApiError) || error.status !== 409) return false; // 409: there is nothing to withdraw any more
    }
    if (person !== this.person) return false;
    await this.note((n) => { delete n.withdrawn; });
    this.owed = null;
    return true;
  }

  /**
   * Whether the person has checked out on this phone, as far as the phone knows: a check-out the server has not taken yet, or no check-in since the last one (R-2275). The server may still
   * hold the session open then, and the phone knows better.
   */
  private async left(outbox: Outbox): Promise<boolean> {
    const punches = (await outbox.list()).filter((i) => i.command === PUNCH_COMMAND && i.state !== 'rejected');
    if (punches.some((i) => directionOf(i) === 'out' && !taken(i))) return true;
    const last = punches.filter(taken).pop();
    return last ? directionOf(last) === 'out' : (await this.note()).out === true;
  }

  private async recall(): Promise<void> {
    if (this.my) return;
    const { person } = this;
    try {
      const said = JSON.parse((await this.d.store()?.get(SAID)) ?? 'null') as MyTrail | null;
      if (!said || person !== this.person) return;
      this.my = said;
      this.recalled = said.asOf;
    } catch {
      // a damaged entry counts as none
    }
  }

  private async keep(my: MyTrail | null): Promise<void> {
    this.my = my;
    this.recalled = null;
    const store = this.d.store();
    await (my ? store?.set(SAID, JSON.stringify(my)) : store?.remove(SAID))?.catch(() => undefined); // a full phone: without a connection the page then has less to show
  }

  // ------------------------------------------------------------------ the server's words
  /** Asks the server what holds and does it. False: it gave no answer about the trail. */
  private async look(): Promise<boolean> {
    const api = this.d.api();
    const { native } = this.d;
    if (!api || !native) return false;
    if (!this.d.offered() && !native.status().session) return false;
    const { person } = this;
    let my: MyTrail | null = null;
    try {
      if (!(await this.told())) throw new OfflineError(null);
      my = await fetchMyTrail(api, this.d.language());
    } catch (error) {
      if (person !== this.person) return false;
      const status = error instanceof ApiError && !customerShut(error) ? error.status : 0;
      if ([400, 401, 426].includes(status) || (status !== 0 && notJudged(error))) {
        // Signed out, this phone blocked or not licensed, the app too old, or nobody the server can tell: nobody vouches for a session any more. What is held stays, the server judges it (R-2276).
        await native.finish();
      }
      // Only a clear "there is nothing here for you" deletes (the licence or the right is gone, R-2269). No connection, a failing server or a shut customer say nothing about the trail.
      if (![403, 404].includes(status) || notJudged(error)) {
        await this.recall();
        this.refresh();
        return false;
      }
    }
    const outbox = this.d.outbox();
    const left = outbox === null || (await this.left(outbox));
    if (person !== this.person) return false;
    await this.keep(my);
    const held = native.status();
    if (my === null || ['off', 'declined', 'withdrawn'].includes(my.why ?? '')) {
      if (held.session) await this.drop();
    } else if (outbox === null) {
      return false; // locked meanwhile, or a store that does not open: a check-out could not be seen, so nothing starts; what runs goes on
    } else if (my.session?.thisPhone && my.session.remainingMs > 0 && my.rules && !left) {
      const { rules, session } = my;
      await native.begin({
        session: session.id, intervalMs: rules.intervalMinutes * 60_000 + SLACK, movementM: rules.movementM, ceilingM: rules.accuracyM, maxPoints: rules.maxPoints, batteryFloor: rules.batteryFloor,
        pauseMs: rules.pauseMinutes * 60_000, pausesPerDay: rules.pausesPerDay, remainingMs: session.remainingMs, agoMs: session.agoMs, ...this.d.words(),
      }).catch(() => undefined); // a full phone: not running, and the bar says so
    } else if (held.open) {
      await native.finish(); // ended here or elsewhere, or it belongs to another phone; what was taken before stays and is judged
    }
    this.refresh();
    return true;
  }

  // ------------------------------------------------------------------ the queue
  /**
   * Hands what the service holds to the queue and sends it, right after the server has answered: until then the times stay on the clock nobody can set, and a batch never waits longer than a company
   * allows (review L2). While an earlier batch waits for its next try, the rest stays with the service.
   */
  private async send(): Promise<void> {
    const outbox = this.d.outbox();
    const { native } = this.d;
    if (!outbox || !native) return;
    for (;;) {
      if ((await outbox.list()).some((i) => i.command === TRAIL_COMMAND && (i.state === 'captured' || i.state === 'uploading'))) return;
      const { request, used } = trailBatch(await native.first(TRAIL_BATCH));
      if (used === 0) return;
      if (request) await outbox.enqueue(request); // in the encrypted store first, then out of the service's file: killed in between, the server refuses the second copy as a duplicate
      await native.drop(used);
      if (!request) continue;
      await outbox.flush();
      await this.follow();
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
    if (last && now !== this.punch) {
      const direction = directionOf(last);
      // The person's own tap counts at once, before any answer (R-2264). Only when the server refuses it, or for a check-in, is the server asked what holds.
      if (last.state !== 'rejected' && direction === 'out') {
        await native.finish();
        await this.note((n) => { n.out = true; });
      } else if (last.state !== 'rejected' && direction === 'break_out') await native.rest('break');
      else if (last.state !== 'rejected' && direction === 'break_in') await (native.status().quiet === 'break' && native.rest(null));
      else if (last.state !== 'captured' && last.state !== 'uploading') {
        if (direction === (last.state === 'rejected' ? 'out' : 'in')) await this.note((n) => { delete n.out; });
        this.due = true;
      }
    }
    this.punch = now; // only now: a step that failed is done again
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
    return this.inTurn(async () => void (await this.look()));
  }

  answer(decision: TrailDecision): Promise<Acted<void>> {
    return this.inTurn(async () => {
      const { my } = this;
      const versionNo = my?.notice?.versionNo ?? 0;
      if (!my) return { kind: 'offline' };
      if (decision === 'withdrawn') {
        // Taking the yes back works at once and without a connection: the phone stops and forgets now, and the server is told as soon as it can be, whoever signs in meanwhile (R-2276).
        const owed = { companyId: my.companyId, versionNo };
        this.owed = owed;
        await this.drop().catch(() => undefined); // the service has stopped even when a file is still there; the erase of the next sign-out finds it
        const written = await this.note((n) => { n.withdrawn = owed; }).then(() => true, () => false);
        if (written) await this.keep({ ...my, why: 'withdrawn', decision: 'withdrawn', recorded: false, session: null }); // not written: the button stays, to say it again
        this.refresh();
        if (!(await this.told())) return { kind: 'refused', code: written ? 'withdraw_waiting' : 'withdraw_failed' };
        await this.look();
        return { kind: 'done', value: undefined };
      }
      if (!(await this.told())) return { kind: 'offline' };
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
