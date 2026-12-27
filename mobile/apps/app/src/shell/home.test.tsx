// The phone home of S1.79e (R-2203): greeting, check-in, quick actions, what waits, leave balance.
import { act, render, screen, fireEvent } from '@testing-library/react-native';
import { offers, readPolicy } from '@erp/mobile-api-client';
import type { ApiClient, KeyValueStore } from '@erp/mobile-api-client';
import type { Language } from '@erp/mobile-i18n';
import { translate } from '@erp/mobile-i18n';
import type { ThemeName } from '@erp/mobile-theme';
import { Home } from './home';
import type { RuntimeState, ShellRuntime } from './runtime';
import { LookProvider } from './ui';
import { WidgetRegistry, builtInWidgets, readCached, refreshWidgets, visibleWidgets } from './widgets';
import type { WidgetContext } from './widgets';

const NOW = new Date('2026-12-26T05:00:00.000Z');
const PERMISSIONS = ['hrm.attendance_days.read', 'hrm.leave_ledger.read', 'hrm.leave_requests.read', 'hrm.tasks.update', 'wf.workflow_tasks.read', 'wf.workflow_instances.read', 'hrm.team.read'];
const policy = readPolicy({ features: ['platform.base', 'hrm.core', 'hrm.tasks', 'hrm.payroll'] });
const BUILT = ['attendance', 'leave', 'tasks', 'payslips', 'requests', 'requests.sent', 'workspace.manager'];

const answers: Record<string, unknown> = {
  '/api/hrm/me/attendance/month': { month: '2026-12', today: '2026-12-26', days: [{ date: '2026-12-26', result: 'late', firstIn: '2026-12-26T04:20:00Z', shift: { name: { en: 'Morning', ur: 'صبح' }, start: '09:00:00', end: '17:00:00' } }], exceptions: [{ id: 'x', status: 'open' }, { id: 'y', status: 'closed' }] },
  '/api/wf/inbox/summary': { total: 2 },
  '/api/wf/my-requests?status=returned': [{ title: { en: 'Leave request', ur: 'واپس شدہ' }, link: '/time/leave/requests/r1' }],
  // A server before S1.95 ignores the filter and answers every open request: only those with a question are counted.
  '/api/wf/my-requests?openQuestion=true': [{ id: 'q', title: { en: 'Advance' }, questions: [{ question: 'Why?' }] }, { id: 'n', title: { en: 'Loan' }, questions: [] }],
  '/api/hrm/my/tasks?limit=200': { items: [{ id: 't2', title: 'Later', status: 'assigned', dueDate: '2026-12-30' }, { id: 't1', title: 'Soon', status: 'in_progress', dueDate: '2026-12-27', overdue: true }, { id: 't3', title: 'Sent', status: 'submitted' }] },
  '/api/hrm/me/leave/summary': { today: '2026-12-26', balances: [{ name: { en: 'Annual', ur: 'سالانہ' }, unit: 'day', balance: 12 }], holidays: { holidays: [{ holiday: { date: '2026-01-01', name: { en: 'Past' } } }, { holiday: { date: '2026-12-31', name: { en: 'Year end', ur: 'سال کا آخر' } } }] } },
  '/api/hrm/me/leave/requests?status=submitted&limit=1': { total: 1 },
};

function rig(permissions: readonly string[] = PERMISSIONS, built: readonly string[] = BUILT) {
  const asked: string[] = [];
  const opened: string[] = [];
  const kept = new Map<string, string>();
  const store: KeyValueStore = { get: async (k) => kept.get(k) ?? null, set: async (k, v) => { kept.set(k, v); }, remove: async (k) => { kept.delete(k); } };
  const may = (permission: string, feature?: string, at?: string) => (permission === '' || permissions.includes(permission)) && (feature === undefined || offers(policy, feature)) && (at === undefined || built.includes(at));
  const api = { json: async (_m: string, path: string) => { asked.push(path); if (!(path in answers)) throw new Error(path); return { body: answers[path] }; } } as unknown as ApiClient;
  const context: WidgetContext = { api, clock: { now: () => NOW }, syncStatus: async () => ({ waiting: 0, rejected: 0, inReview: 0, lastSyncedAt: null }) as never, may };
  const registry = builtInWidgets(new WidgetRegistry());
  const widgets = visibleWidgets(registry, policy, new Set(permissions), [], may).filter((w) => w.code !== 'notifications' && w.code !== 'payslip_notice');
  return { asked, opened, kept, store, context, widgets, may, open: (l: string) => opened.push(l) };
}

async function show(language: Language, themeName: ThemeName = 'light', r = rig(), name: string | null = 'Ayesha', online = true) {
  const states = await refreshWidgets(r.store, r.widgets, r.context, await readCached(r.store, r.widgets), online);
  const state = { widgets: r.widgets.map((widget, i) => ({ widget, state: states[i]! })), name, timeZone: 'Asia/Karachi', syncing: false, sync: null } as unknown as RuntimeState;
  const runtime = { may: r.may, open: r.open, syncNow: async () => 'done', screens: { has: (c: string) => c === 'requests.sent' } } as unknown as ShellRuntime;
  const view = await render(<LookProvider language={language} themeName={themeName} primary={null}><Home runtime={runtime} state={state} now={NOW} /></LookProvider>);
  return { r, view };
}

const press = async (label: string) => { await act(async () => { await fireEvent.press(screen.getByRole('button', { name: label })); }); };

describe('the phone home (S1.79e, R-2203)', () => {
  it('S1.71d: returned requests and waiting questions are each asked for with their own filter, and both are counted', async () => {
    const r = rig();
    const [waiting] = await refreshWidgets(r.store, r.widgets.filter((w) => w.code === 'waiting'), r.context, [], true);
    expect(r.asked.filter((p) => p.startsWith('/api/wf/my-requests'))).toEqual(['/api/wf/my-requests?status=returned', '/api/wf/my-requests?openQuestion=true']);
    expect(waiting?.data).toMatchObject({ returned: 1, asked: 1 });
  });

  for (const language of ['en', 'ur'] as const) {
    const t = (key: Parameters<typeof translate>[1], values?: Record<string, string | number>) => translate(language, key, values);
    it(`FR-HRM-MOB-30, MUX-03: ${language}: greeting, today's attendance and shift, what waits, leave balance; each opens the existing screen`, async () => {
      const { r } = await show(language, language === 'en' ? 'light' : 'dark');
      expect(screen.getByRole('header', { name: t('home.greeting', { name: 'Ayesha' }) })).toBeTruthy();
      expect(screen.getByText(t('att.chip.late'))).toBeTruthy();
      expect(screen.getByText(t('home.approvals', { count: 2 }))).toBeTruthy();
      expect(screen.getByText(t('home.tasks', { count: 2, overdue: 1 }))).toBeTruthy();
      expect(screen.getByText(t('home.pending_leave', { count: 1 }))).toBeTruthy();
      expect(screen.queryByText(/Past/)).toBeNull();
      await press(t('att.punch.out'));
      await press(t('home.approvals.open'));
      await press(t('home.exceptions', { count: 1 }));
      await press(t('home.apply'));
      await press(language === 'en' ? 'Leave request' : 'واپس شدہ');
      // S1.71d: a request with a waiting question is counted and opens the page that answers it.
      await press(`${t('req.q.title')} (1)`);
      expect(r.opened).toEqual(['erpmobile://attendance', 'erpmobile://workspace.manager', 'erpmobile://attendance', 'erpmobile://leave', '/time/leave/requests/r1', '/sent-requests']);
      // nearest deadline first, the one waiting for somebody else left out
      expect(screen.queryByText(/Sent/)).toBeNull();
    });
  }

  it('FR-HRM-MOB-31: no card, button or request for what the person may not use or the build does not hold', async () => {
    const r = rig([], ['attendance', 'leave', 'tasks']);
    await show('en', 'light', r, null);
    expect(r.asked).toEqual([]);
    for (const title of ['home.check_in', 'home.waiting', 'home.leave', 'home.quick'] as const) expect(screen.queryByText(translate('en', title))).toBeNull();
    expect(screen.getByRole('header', { name: translate('en', 'home.title') })).toBeTruthy();
  });

  it('FR-HRM-MOB-33, MUX-09 (R-1078): cached cards are kept for offline with their age; a leave balance is never written and says it needs a connection', async () => {
    const r = rig();
    await show('en', 'light', r);
    expect([...r.kept.keys()].sort()).toEqual(['widget.check_in', 'widget.waiting']);
    expect(JSON.stringify([...r.kept.values()])).not.toContain('Annual');
    const { view } = await show('en', 'light', r, 'Ayesha', false);
    expect(screen.getByText(translate('en', 'widget.offline'))).toBeTruthy();
    expect(screen.getAllByText(translate('en', 'att.chip.late')).length).toBeGreaterThan(0);
    await view.unmount();
  });

  it('FR-HRM-MOB-33, MUX-08: yesterday\'s copy is not shown as today\'s status', async () => {
    const r = rig();
    r.kept.set('widget.check_in', JSON.stringify({ at: '2026-12-25T05:00:00.000Z', data: { day: { result: 'present', firstIn: '2026-12-25T04:00:00Z' }, open: 0 } }));
    await show('en', 'light', r, 'Ayesha', false);
    expect(screen.queryByText(translate('en', 'att.chip.present'))).toBeNull();
    expect(screen.getByRole('button', { name: translate('en', 'home.punch') })).toBeTruthy();
  });
});
