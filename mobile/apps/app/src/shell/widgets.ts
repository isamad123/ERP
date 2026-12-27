// The home widget host (S1.65c item 13; FR-HRM-MOB-30 to -33, SSP-06, SSP-11). A widget declares its permission, feature and offline behaviour; the home shows what is in the
// encrypted cache at once and refreshes in the background with a freshness line (MOB-33). Widget content that belongs to a function is registered by the slice that owns it
// (S1.68, S1.70, S1.71): this file holds the host and the widgets of the home (S1.65c, S1.79e, R-2203). They read existing endpoints only; no widget shows an amount of pay.
import { fetchAskedRequests, fetchInboxSummary, fetchLeaveHistory, fetchLeaveSummary, fetchMonth, fetchMyTasks, offers, taskIsOpen } from '@erp/mobile-api-client';
import type { ApiClient, Clock, KeyValueStore, PolicyView, SyncStatus } from '@erp/mobile-api-client';
import type { MessageKey } from '@erp/mobile-i18n';

export interface WidgetContext {
  api: ApiClient;
  clock: Clock;
  syncStatus(): Promise<SyncStatus>;
  /** What the person may do, and which screens this build has: a card reads only what it may show. */
  may(permission: string, feature?: string, screen?: string): boolean;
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
  /** The screen the card opens: without it in this build the card is not shown. */
  screen?: string;
  /** A card made of several sources says whether any of them applies to this person. */
  applies?(may: WidgetContext['may']): boolean;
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
 * The widgets this person sees, in order: licensed, permitted, trusted where the function needs it. The set-up of the person's role (S1.91) is the policy answer's optional
 * `widgetOrder` and `hiddenWidgets` (SSP-11); widgets it does not name follow in registration order. Without those keys the registration order stands.
 */
export function visibleWidgets(registry: WidgetRegistry, policy: PolicyView, permissions: ReadonlySet<string>, order: readonly string[] = [], may: WidgetContext['may'] = (p) => permissions.has(p), hidden: readonly string[] = []): MobileWidget[] {
  const shown = registry.all().filter((w) => !hidden.includes(w.code) && offers(policy, w.feature, w.trustedFunction) && (w.permission === null || permissions.has(w.permission))
    && (w.screen === undefined || may('', undefined, w.screen)) && (w.applies === undefined || w.applies(may)));
  const rank = (code: string) => {
    const i = order.indexOf(code);
    return i < 0 ? Number.MAX_SAFE_INTEGER : i;
  };
  return shown.map((w, i) => ({ w, i })).sort((a, b) => rank(a.w.code) - rank(b.w.code) || a.i - b.i).map((x) => x.w);
}

export function widgetOrderOf(raw: unknown, key = 'widgetOrder'): string[] {
  const order = typeof raw === 'object' && raw !== null ? (raw as Record<string, unknown>)[key] : null;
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
      const raw = w.offline === 'cache' ? await cache.get(cacheKey(w.code)) : null;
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

// ------------------------------------------------------------------ the home of S1.79e (R-2203; FR-HRM-MOB-30, -31): existing reads only, no rule of its own
export const checkInWidget: MobileWidget = {
  code: 'check_in',
  title: 'home.check_in',
  permission: 'hrm.attendance_days.read',
  feature: 'hrm.core',
  screen: 'attendance',
  offline: 'cache',
  async load({ api }) {
    const month = await fetchMonth(api);
    const day = month.days.find((d) => d.date === month.today) ?? null;
    return { day, open: month.exceptions?.filter((e) => e.status === 'open').length ?? 0 };
  },
};

/** The quick actions: button text, the screen it opens, its licence and the permission the function needs ('' = licence and build decide, as in the menu). */
const QUICK: readonly (readonly [MessageKey, string, string, string])[] = [
  ['home.apply', 'leave', 'hrm.core', 'hrm.leave_requests.read'],
  ['nav.tasks', 'tasks', 'hrm.tasks', 'hrm.tasks.update'],
  ['nav.payslips', 'payslips', 'hrm.payroll', ''],
  ['nav.requests', 'requests', 'hrm.core', ''],
];

export const quickActions = (may: WidgetContext['may']) => QUICK.filter(([, screen, feature, permission]) => may(permission, feature, screen));

/** Worked out when drawn, from the licence and the permissions of this moment: nothing to fetch or keep. */
export const quickActionsWidget: MobileWidget = {
  code: 'quick_actions', title: 'home.quick', permission: null, feature: 'platform.base', offline: 'local', applies: (may) => quickActions(may).length > 0, load: async () => ({}),
};

const APPROVE = 'wf.workflow_tasks.read';
const MINE = 'wf.workflow_instances.read';
const TASKS = 'hrm.tasks.update';

export const waitingWidget: MobileWidget = {
  code: 'waiting',
  title: 'home.waiting',
  permission: null,
  feature: 'platform.base',
  offline: 'cache',
  applies: (may) => may(APPROVE) || may(MINE) || may(TASKS, 'hrm.tasks', 'tasks'),
  async load({ api, may }) {
    const approvals = may(APPROVE) ? (await fetchInboxSummary(api)).total : 0;
    // Two narrow reads: each list ends at the newest 200, so one unfiltered read would lose an older returned request (S1.71d).
    const returned = may(MINE) ? list((await api.json('GET', '/api/wf/my-requests?status=returned')).body) as { title?: Record<string, string>; link?: string }[] : [];
    const asked = may(MINE) ? (await fetchAskedRequests(api)).length : 0;
    const tasks = may(TASKS, 'hrm.tasks', 'tasks') ? (await fetchMyTasks(api)).items.filter((x) => taskIsOpen(x.status)) : [];
    const next = [...tasks].sort((a, b) => (a.dueDate ?? '9').localeCompare(b.dueDate ?? '9')).slice(0, 3);
    return {
      approvals,
      returned: returned.length,
      asked,
      requests: returned.slice(0, 3).map((r) => ({ title: r.title ?? {}, link: r.link ?? '' })),
      tasks: tasks.length,
      overdue: tasks.filter((x) => x.overdue).length,
      next: next.map((x) => ({ id: x.id, title: x.title, dueDate: x.dueDate })),
    };
  },
};

/** Never kept on the phone (R-1078): `online_only`, so nothing is written and offline it says it needs a connection. */
export const leaveBalanceWidget: MobileWidget = {
  code: 'leave_balance',
  title: 'home.leave',
  permission: 'hrm.leave_ledger.read',
  feature: 'hrm.core',
  screen: 'leave',
  offline: 'online_only',
  async load({ api, may }) {
    const summary = await fetchLeaveSummary(api);
    const pending = may('hrm.leave_requests.read') ? (await fetchLeaveHistory(api, { status: 'submitted', limit: 1 })).total : 0;
    const holidays = (summary.holidays ?? []).filter((h) => h.date >= (summary.today ?? '')).sort((a, b) => a.date.localeCompare(b.date)).slice(0, 2);
    return { balances: summary.balances.map((b) => ({ name: b.name, unit: b.unit, balance: b.balance })), pending, holidays };
  },
};

export function builtInWidgets(registry: WidgetRegistry): WidgetRegistry {
  for (const w of [checkInWidget, quickActionsWidget, waitingWidget, leaveBalanceWidget, notificationsWidget, payslipNoticeWidget, pendingSyncWidget, lastSyncedWidget]) registry.registerMobileWidget(w);
  return registry;
}
