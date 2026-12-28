// The runtime of the signed-in shell (S1.65c items 13, 16, 17, 18): it owns the encrypted store, the outbox, the sync coordinator, the home widgets and the push registration
// while the session is open, and closes the database whenever the session locks or ends. It holds no business rule: it asks the server and shows what the server says.
import { Outbox, SyncCoordinator, outboxStoreOf, registerPush, unregisterPush, readPolicy, offlineLocked, offers } from '@erp/mobile-api-client';
import type { ApiClient, Clock, KeyValueStore, OfflineStore, OutboxPreparer, PolicyView, PushRegistration, SyncOutcome, SyncStatus, UploadProgress } from '@erp/mobile-api-client';
import { UploadTracker } from '@erp/mobile-api-client';
import type { DatabaseKeeper } from '../offline/keeper';
import type { SessionController } from '../auth/controller';
import { readBranding } from './branding';
import type { Branding } from './branding';
import { ScreenRegistry } from './navigation';
import { WidgetRegistry, builtInWidgets, readCached, refreshWidgets, visibleWidgets, widgetOrderOf } from './widgets';
import type { MobileWidget, WidgetState } from './widgets';
import type { ReactNode } from 'react';

/** What a function that works beside the queue asks the shell to call (S1.81e, the work-time trail): before a synchronisation, after one or after any function's action, and when the session is over. */
export interface Companion {
  before(): Promise<void>;
  after(): Promise<void>;
  over(): void;
  /** How much of its own waits for the server: counted with the queue before a sign-out. */
  waiting(): number;
  /** Shown on every screen, under the status bar; null when there is nothing to say. */
  bar(): ReactNode;
}

export interface RuntimeState {
  active: boolean;
  syncing: boolean;
  sync: SyncStatus | null;
  widgets: { widget: MobileWidget; state: WidgetState }[];
  uploads: UploadProgress[];
  branding: Branding;
  push: PushRegistration | 'unknown';
  permissions: ReadonlySet<string>;
  /** The person's own name for the greeting; null until known. */
  name: string | null;
  /** The company's time zone and the languages it enabled (`GET /api/kernel/me`); defaults until the first answer. */
  timeZone: string;
  languages: string[];
  /** Link of a tapped alert waiting for its checks. */
  outcome: SyncOutcome['result'] | null;
}

export interface RuntimeDeps {
  controller: SessionController;
  keeper: DatabaseKeeper;
  clock: Clock;
  newKey(): string;
  /** The phone's way to ask for a push address; null when the build has no push at all. */
  requestPushToken(ask: boolean): Promise<{ kind: 'token'; token: string } | { kind: 'denied' } | { kind: 'unavailable' }>;
  /** How often the shell syncs while it is on screen. */
  syncEveryMs: number;
  schedule(ms: number, run: () => void): () => void;
}

const ME = 'home.me';
const DAY = 24 * 3_600_000;
const nobody = (): RuntimeState => ({ active: false, syncing: false, sync: null, widgets: [], uploads: [], branding: { name: null, primary: null, logoPath: null }, push: 'unknown', permissions: new Set(), name: null, timeZone: 'UTC', languages: ['en', 'ur'], outcome: null });

export class ShellRuntime {
  readonly screens = new ScreenRegistry();
  readonly widgetRegistry = builtInWidgets(new WidgetRegistry());
  readonly uploads = new UploadTracker();
  private listeners = new Set<() => void>();
  private store: OfflineStore | null = null;
  private outbox: Outbox | null = null;
  private coordinator: SyncCoordinator | null = null;
  private api: ApiClient | null = null;
  private policy: PolicyView = readPolicy(null);
  private cancelTimer: (() => void) | null = null;
  private rawPolicy: unknown = null;
  /** The preparers of the functions whose actions carry evidence (S1.70b), by command prefix. */
  private readonly preparers = new Map<string, OutboxPreparer>();
  private readonly prepare: OutboxPreparer = async (item) => {
    for (const [prefix, preparer] of this.preparers) if (item.command.startsWith(prefix)) return preparer(item);
    return undefined;
  };
  private current: RuntimeState = nobody();
  /** What the functions remember while the app runs (`onForget`), and a count that a slow answer meant for the person before can be told by (R-1802). */
  private readonly forgetters: (() => void)[] = [];
  private person = 0;
  readonly companions: Companion[] = [];

  constructor(private readonly d: RuntimeDeps) {
    d.keeper.onErased(() => this.forget());
  }

  /**
   * A function that keeps anything of the person in memory between screens (their accepted location notice, a list) registers how it forgets it: the app keeps running when one
   * person signs out and another signs in, so erasing the database alone would leave it (R-1802).
   */
  onForget(forget: () => void): void {
    this.forgetters.push(forget);
  }

  /** One companion's failure stops neither the others nor the synchronisation. */
  private async beside(step: 'before' | 'after'): Promise<void> {
    for (const c of this.companions) await c[step]().catch(() => undefined);
  }

  /** No session is open on this phone any more, however it ended (S1.81e). */
  sessionOver(): void {
    for (const c of this.companions) c.over();
  }

  private forget(): void {
    this.person += 1;
    this.cancelTimer?.();
    this.cancelTimer = null;
    this.coordinator = null;
    this.outbox = null;
    this.store = null;
    this.api = null;
    this.policy = readPolicy(null);
    this.rawPolicy = null;
    this.uploads.clear();
    for (const forget of this.forgetters) forget();
    this.set(nobody());
  }

  get state(): RuntimeState {
    return this.current;
  }

  get outboxOrNull(): Outbox | null {
    return this.outbox;
  }

  private opener: ((link: string) => void) | null = null;

  /** The shell registers how a link opens (S1.71a: a search hit opens its screen); the same availability checks as a tapped notice apply. */
  onOpen(opener: ((link: string) => void) | null): void {
    this.opener = opener;
  }

  open(link: string): void {
    this.opener?.(link);
  }

  get policyView(): PolicyView {
    return this.policy;
  }

  /** The signed-in session's client for a function screen (S1.68 and later): null while the shell is not running. */
  get client(): ApiClient | null {
    return this.api;
  }

  /** The encrypted store's small values for a function screen's own cache (S1.68a: the attendance months); null while the offline limit locks the data. */
  get keyValues(): KeyValueStore | null {
    return this.store;
  }

  /** The last synchronisation found no connection (a hint for a screen; the server still decides, S1.64b M3). */
  get seemsOffline(): boolean {
    return this.current.outcome === 'offline';
  }

  /** A function screen queued or sent an action: the status bar and the Sync status screen show it at once. */
  async actionsChanged(): Promise<void> {
    await this.beside('after');
    await this.refreshStatus();
  }

  /** A function whose actions carry files registers how they are uploaded before the action is sent (S1.70b: the field tasks' evidence); one per command prefix. */
  registerPreparer(commandPrefix: string, preparer: OutboxPreparer): void {
    this.preparers.set(commandPrefix, preparer);
  }

  get rawPolicyAnswer(): unknown {
    return this.rawPolicy;
  }

  subscribe(listener: () => void): () => void {
    this.listeners.add(listener);
    return () => this.listeners.delete(listener);
  }

  private set(patch: Partial<RuntimeState>): void {
    this.current = { ...this.current, ...patch };
    for (const l of this.listeners) l();
  }

  /** The session is open and the screen is the shell: open the store (unless the offline limit locks it), show the cached home, then sync in the background. */
  async start(policy: PolicyView): Promise<void> {
    const api = this.d.controller.shellApi;
    if (!api) return;
    this.api = api;
    this.policy = policy;
    this.rawPolicy = await this.d.controller.rawPolicy();
    const contact = await this.d.controller.lastContactAt();
    const locked = offlineLocked(policy, contact, this.d.clock.now());
    const store = await this.d.keeper.open(locked);
    this.store = store;
    if (!store) {
      this.coordinator = null;
      this.outbox = null;
      this.set({ active: true, sync: null, widgets: [], branding: readBranding(this.rawPolicy, 'light') });
      return;
    }
    this.outbox = new Outbox(api, outboxStoreOf(store), this.d.clock, this.d.newKey);
    this.outbox.setPreparer(this.prepare);
    this.coordinator = new SyncCoordinator(api, store, this.outbox, this.d.clock);
    this.coordinator.subscribe(() => void this.refreshStatus());
    // MOB-33, MUX-09: what the phone already holds is shown first, then the answer of now (R-2231).
    const person = this.person;
    await this.recallMe();
    await this.showCachedHome();
    this.set({ active: true, branding: readBranding(this.rawPolicy, 'light') });
    await this.loadMe(api);
    if (person !== this.person) return;
    await this.showCachedHome();
    void this.syncNow(false);
    this.cancelTimer = this.d.schedule(this.d.syncEveryMs, () => void this.tick());
  }

  /** The session locked or ended: close the database and stop the timer. The key stays in the secure store for the next unlock. */
  async stop(): Promise<void> {
    this.cancelTimer?.();
    this.cancelTimer = null;
    this.coordinator = null;
    this.outbox = null;
    this.store = null;
    await this.d.keeper.close();
    this.set({ active: false, syncing: false });
  }

  private async tick(): Promise<void> {
    await this.syncNow(false);
    if (this.current.active) this.cancelTimer = this.d.schedule(this.d.syncEveryMs, () => void this.tick());
  }

  private async loadMe(api: ApiClient): Promise<void> {
    const person = this.person;
    try {
      const me = (await api.json<{ displayName?: string; permissions?: { code?: string }[]; timeZone?: string; languages?: { enabled?: string[] } }>('GET', '/api/kernel/me')).body;
      if (person !== this.person) return;
      const codes = new Set((me?.permissions ?? []).map((p) => p.code).filter((c): c is string => typeof c === 'string'));
      const enabled = (me?.languages?.enabled ?? []).filter((l) => l === 'en' || l === 'ur');
      const known = { permissions: [...codes], name: me?.displayName || null, timeZone: typeof me?.timeZone === 'string' ? me.timeZone : 'UTC' };
      await this.store?.set(ME, JSON.stringify(known));
      if (person !== this.person) return;
      this.set({ ...known, permissions: codes, languages: enabled.length ? enabled : ['en'] });
    } catch {
      // offline: what the last visit left in the encrypted store stands (the server still decides everything it is asked)
    }
  }

  /** Which cards the person had and their name, from the encrypted store: erased with it at sign-out, wipe and another person's sign-in (R-1802). */
  private async recallMe(): Promise<void> {
    try {
      const raw = await this.store?.get(ME);
      if (!raw) return;
      const k = JSON.parse(raw) as { permissions: string[]; name: string | null; timeZone: string };
      this.set({ permissions: new Set(k.permissions), name: k.name, timeZone: k.timeZone });
    } catch {
      // a damaged entry counts as none
    }
  }

  /** May the person, on this licence and in this build, use this? An empty permission asks only about the screen. */
  readonly may = (permission: string, feature?: string, screen?: string): boolean =>
    (permission === '' || this.current.permissions.has(permission)) && (feature === undefined || offers(this.policy, feature)) && (screen === undefined || this.screens.has(screen));

  private visible(): MobileWidget[] {
    return visibleWidgets(this.widgetRegistry, this.policy, this.current.permissions, widgetOrderOf(this.rawPolicy), this.may, widgetOrderOf(this.rawPolicy, 'hiddenWidgets'));
  }

  private async showCachedHome(): Promise<void> {
    if (!this.store) return;
    const widgets = this.visible();
    const cached = await readCached(this.store, widgets);
    this.set({ widgets: widgets.map((widget, i) => ({ widget, state: cached[i] as WidgetState })), sync: await this.coordinator?.status() ?? null });
  }

  /** Sync now (the person pressed it, or the timer ran): pull, send, refresh the home cards, record the contact. */
  async syncNow(force: boolean): Promise<SyncOutcome['result'] | null> {
    const coordinator = this.coordinator;
    const store = this.store;
    const api = this.api;
    if (!coordinator || !store || !api || this.current.syncing) return null;
    const person = this.person;
    this.set({ syncing: true });
    try {
      await this.beside('before');
      const outcome = await coordinator.sync(force);
      await this.beside('after');
      if (person !== this.person) return outcome.result;
      if (outcome.result === 'done') await this.d.controller.recordContact();
      const online = outcome.result === 'done';
      const widgets = this.visible();
      const refreshed = await refreshWidgets(store, widgets, { api, clock: this.d.clock, syncStatus: () => coordinator.status(), may: this.may }, this.current.widgets.map((w) => w.state), online);
      const sync = await coordinator.status();
      if (person !== this.person) return outcome.result;
      this.set({ widgets: widgets.map((widget, i) => ({ widget, state: refreshed[i] as WidgetState })), outcome: outcome.result, sync, uploads: this.uploads.list() });
      return outcome.result;
    } finally {
      if (person === this.person) this.set({ syncing: false });
    }
  }

  private async refreshStatus(): Promise<void> {
    if (this.coordinator) this.set({ sync: await this.coordinator.status(), uploads: this.uploads.list() });
  }

  /** The Sync status screen's actions on one item (OFF-07). */
  async resubmit(key: string, explanation?: string): Promise<void> {
    const item = (await this.outbox?.list())?.find((i) => i.key === key);
    if (!this.outbox || !item) return;
    const body = explanation && typeof item.body === 'object' && item.body !== null ? { ...(item.body as Record<string, unknown>), explanation } : item.body;
    await this.outbox.resubmit(key, { body });
    await this.refreshStatus();
    void this.syncNow(true);
  }

  async discard(key: string): Promise<void> {
    await this.outbox?.discard(key);
    await this.refreshStatus();
  }

  async items() {
    return (await this.outbox?.list()) ?? [];
  }

  /** Push: registers the phone's address with the company. `ask` shows the system permission prompt (the person turned push on); without it nothing is asked. */
  async registerPush(ask: boolean): Promise<PushRegistration> {
    if (!this.api) return 'unavailable';
    const result = await this.d.requestPushToken(ask);
    const status: PushRegistration = result.kind === 'token' ? await registerPush(this.api, result.token) : 'unavailable';
    this.set({ push: status });
    return status;
  }

  /** The alert types (event groups) the person receives by push, from their own notification preferences (`/api/ntf/centre/preferences`, channel `push`). */
  async pushTypes(): Promise<{ group: string; enabled: boolean; mandatory: boolean }[]> {
    if (!this.api) return [];
    try {
      const body = (await this.api.json<{ preferences?: { eventGroup?: string; channel?: string; enabled?: boolean; mandatory?: boolean }[] }>('GET', '/api/ntf/centre/preferences')).body;
      return (body?.preferences ?? []).filter((p) => p.channel === 'push' && typeof p.eventGroup === 'string').map((p) => ({ group: p.eventGroup as string, enabled: p.enabled === true, mandatory: p.mandatory === true }));
    } catch {
      return [];
    }
  }

  async setPushType(group: string, enabled: boolean): Promise<void> {
    await this.api?.json('PUT', '/api/ntf/centre/preferences', { preferences: [{ eventGroup: group, channel: 'push', enabled }] });
  }

  async turnPushOff(): Promise<void> {
    if (this.api) await unregisterPush(this.api);
    this.set({ push: 'unavailable' });
  }

  /** The client for the settings screen's own calls (my phones). */
  apiForSettings(): ApiClient | null {
    return this.api;
  }

  /** Sign-out with unsent actions: the count to warn with (OFF-12); null when the store is not open (locked, or a file that could not be opened), so nobody can count them (review M1). */
  async unsent(): Promise<number | null> {
    return this.d.keeper.isOpen ? this.companions.reduce((n, c) => n + c.waiting(), await this.d.keeper.unsynced()) : null;
  }

  /** The person confirmed sign-out: the store closes, then the controller erases the database, key and files, ends the push address and tells the server, which ends the session's push address too. */
  async signOut(): Promise<void> {
    await this.stop();
    await this.d.controller.signOut();
  }

  /** Window-length constant for the home cards' cache age: a card older than a day shows its age. */
  static readonly staleAfterMs = DAY;
}
