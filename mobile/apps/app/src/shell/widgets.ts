// The home widget host (S1.65c item 13; FR-HRM-MOB-30 to -33, SSP-06, SSP-11). A widget declares its permission, feature and offline behaviour; the home shows what is in the
// encrypted cache at once and refreshes in the background with a freshness line (MOB-33). Widget content that belongs to a function is registered by the slice that owns it
// (S1.68, S1.70, S1.71): this file holds the host and the four widgets that need no new server endpoint. No widget shows an amount.
import { offers } from '@erp/mobile-api-client';
import type { ApiClient, Clock, KeyValueStore, PolicyView, SyncStatus } from '@erp/mobile-api-client';
import type { MessageKey } from '@erp/mobile-i18n';

export interface WidgetContext {
  api: ApiClient;
  clock: Clock;
  syncStatus(): Promise<SyncStatus>;
}

export interface MobileWidget {
  code: string;
  title: MessageKey;
  /** The permission the person must hold (from `GET /api/kernel/me`); null = none needed. */
  permission: string | null;
  /** The licensed feature key (GHR-16). */
  feature: string;
  /** `cache`: shows its last content with its age when offline; `local`: made on the phone, always current; `online_only`: shown as unavailable offline. */
  offline: 'cache' | 'local' | 'online_only';
  /** The function code of `iam.device.trusted_functions` when the content is a gated function. */
  trustedFunction?: string;
  load(context: WidgetContext): Promise<Record<string, unknown>>;
}

export class WidgetRegistry {
  private readonly widgets = new Map<string, MobileWidget>();

  /** `registerMobileWidget`, like the web's `registerHomeWidget`. A second registration of a code replaces the first (a module upgrade). */
  registerMobileWidget(widget: MobileWidget): void {
    this.widgets.set(widget.code, widget);
  }

  all(): MobileWidget[] {
    return [...this.widgets.values()];
  }
}

/**
 * The widgets this person sees, in order: licensed, permitted, trusted where the function needs it. The tenant's per-role order is the policy answer's optional `widgetOrder`
 * (MOB-32); widgets it does not name follow in registration order. Without that key the registration order stands.
 */
export function visibleWidgets(registry: WidgetRegistry, policy: PolicyView, permissions: ReadonlySet<string>, order: readonly string[] = []): MobileWidget[] {
  const shown = registry.all().filter((w) => offers(policy, w.feature, w.trustedFunction) && (w.permission === null || permissions.has(w.permission)));
  const rank = (code: string) => {
    const i = order.indexOf(code);
    return i < 0 ? Number.MAX_SAFE_INTEGER : i;
  };
  return shown.map((w, i) => ({ w, i })).sort((a, b) => rank(a.w.code) - rank(b.w.code) || a.i - b.i).map((x) => x.w);
}

export function widgetOrderOf(raw: unknown): string[] {
  const order = typeof raw === 'object' && raw !== null ? (raw as Record<string, unknown>).widgetOrder : null;
  return Array.isArray(order) ? order.filter((x): x is string => typeof x === 'string').slice(0, 50) : [];
}

export interface WidgetState {
  code: string;
  data: Record<string, unknown> | null;
  /** When the content was fetched (ISO 8601); null = never. */
  fetchedAt: string | null;
  /** The last refresh failed: the cached content (if any) is shown with its age. */
  error: string | null;
}

const cacheKey = (code: string) => `widget.${code}`;

/** The cached content of each widget: what the home shows at once, before any network call. A damaged cache entry counts as none. */
export async function readCached(cache: KeyValueStore, widgets: readonly MobileWidget[]): Promise<WidgetState[]> {
  const states: WidgetState[] = [];
  for (const w of widgets) {
    let data: Record<string, unknown> | null = null;
    let fetchedAt: string | null = null;
    try {
      const raw = await cache.get(cacheKey(w.code));
      if (raw) {
        const parsed = JSON.parse(raw) as { at?: string; data?: Record<string, unknown> };
        if (typeof parsed.at === 'string' && typeof parsed.data === 'object') {
          data = parsed.data ?? null;
          fetchedAt = parsed.at;
        }
      }
    } catch {
      data = null;
    }
    states.push({ code: w.code, data, fetchedAt, error: null });
  }
  return states;
}

/** Refreshes each widget on its own: one failing widget keeps its cached content and says why, and never stops the others. `online_only` widgets are skipped offline. */
export async function refreshWidgets(cache: KeyValueStore, widgets: readonly MobileWidget[], context: WidgetContext, current: readonly WidgetState[], online: boolean): Promise<WidgetState[]> {
  const result: WidgetState[] = [];
  for (const w of widgets) {
    const before = current.find((s) => s.code === w.code) ?? { code: w.code, data: null, fetchedAt: null, error: null };
    if (!online && w.offline !== 'local') {
      result.push({ ...before, error: before.data === null || w.offline === 'online_only' ? 'errors.client.offline' : null });
      continue;
    }
    try {
      const data = await w.load(context);
      const at = context.clock.now().toISOString();
      if (w.offline === 'cache') await cache.set(cacheKey(w.code), JSON.stringify({ at, data }));
      result.push({ code: w.code, data, fetchedAt: at, error: null });
    } catch (error) {
      const code = (error as { code?: unknown } | null)?.code;
      result.push({ ...before, error: typeof code === 'string' ? code : 'errors.client.unexpected' });
    }
  }
  return result;
}

/** The "last updated" line (MOB-33): whole minutes ago, or null when never fetched. */
export function freshnessMinutes(state: Pick<WidgetState, 'fetchedAt'>, now: Date): number | null {
  if (!state.fetchedAt) return null;
  return Math.max(0, Math.floor((now.getTime() - Date.parse(state.fetchedAt)) / 60_000));
}

// ------------------------------------------------------------------ the widgets built here
const list = (body: unknown): unknown[] => (Array.isArray(body) ? body : Array.isArray((body as { items?: unknown })?.items) ? ((body as { items: unknown[] }).items) : []);

export const notificationsWidget: MobileWidget = {
  code: 'notifications',
  title: 'widget.notifications.title',
  permission: 'ntf.in_app_items.read',
  feature: 'platform.base',
  offline: 'cache',
  async load({ api }) {
    const answer = await api.json<{ items?: { id: string; title: string; link?: string | null; createdAt: string; readAt?: string | null }[]; unread?: number }>('GET', '/api/ntf/centre/items?limit=5');
    const items = (answer.body?.items ?? []).slice(0, 5).map((i) => ({ id: i.id, title: i.title, link: i.link ?? null, createdAt: i.createdAt, read: Boolean(i.readAt) }));
    return { items, unread: answer.body?.unread ?? 0 };
  },
};

/** Only whether a payslip is ready, and for which period label the server gives: never an amount (MOB-82 is later). */
export const payslipNoticeWidget: MobileWidget = {
  code: 'payslip_notice',
  title: 'widget.payslip.title',
  permission: null,
  feature: 'hrm.payroll',
  offline: 'cache',
  trustedFunction: 'payslip',
  async load({ api }) {
    const answer = await api.json<unknown>('GET', '/api/hrm/my/payslips');
    const rows = list(answer.body) as { period?: unknown; periodLabel?: unknown }[];
    const first = rows[0];
    const label = first && typeof first.periodLabel === 'string' ? first.periodLabel : first && typeof first.period === 'string' ? first.period : null;
    return { available: rows.length > 0, count: rows.length, latest: label };
  },
};

export const pendingSyncWidget: MobileWidget = {
  code: 'pending_sync',
  title: 'widget.pending.title',
  permission: null,
  feature: 'platform.base',
  offline: 'local',
  async load({ syncStatus }) {
    const s = await syncStatus();
    return { waiting: s.waiting, rejected: s.rejected, inReview: s.inReview };
  },
};

export const lastSyncedWidget: MobileWidget = {
  code: 'last_synced',
  title: 'widget.synced.title',
  permission: null,
  feature: 'platform.base',
  offline: 'local',
  async load({ syncStatus }) {
    return { at: (await syncStatus()).lastSyncedAt };
  },
};

export function builtInWidgets(registry: WidgetRegistry): WidgetRegistry {
  for (const w of [notificationsWidget, payslipNoticeWidget, pendingSyncWidget, lastSyncedWidget]) registry.registerMobileWidget(w);
  return registry;
}
