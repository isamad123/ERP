import { readPolicy } from '@erp/mobile-api-client';
import type { KeyValueStore } from '@erp/mobile-api-client';
import { contrastRatio, theme } from '@erp/mobile-theme';
import { defaultBranding, primaryAllowed, readBranding } from './branding';
import type { DeepLink } from './navigation';
import { PendingLink, ScreenRegistry, TABS, availability, openLink, parseDeepLink, servicesMenu, tabs, workspaces } from './navigation';
import { offlineMatrix, shellOfflineFeatures } from './offlineMatrix';
import { WidgetRegistry, builtInWidgets, freshnessMinutes, readCached, refreshWidgets, visibleWidgets, widgetOrderOf } from './widgets';
import type { WidgetContext } from './widgets';

const policy = (features: string[], extra: Record<string, unknown> = {}) => readPolicy({ features, ...extra });
const kv = (): KeyValueStore & { map: Map<string, string> } => {
  const map = new Map<string, string>();
  return { map, get: async (k) => map.get(k) ?? null, set: async (k, v) => { map.set(k, v); }, remove: async (k) => { map.delete(k); } };
};

describe('navigation (FR-HRM-MUX-01 to -04, MOB-11 to -14, GHR-16)', () => {
  it('has the five tabs in order, and a tab with no screen or no licence says so instead of being blank', () => {
    expect(TABS.map((t) => t.code)).toEqual(['home', 'attendance', 'tasks', 'leave', 'profile']);
    const registry = new ScreenRegistry();
    registry.register('leave');
    const states = Object.fromEntries(tabs(policy(['platform.base', 'hrm.core', 'hrm.tasks']), registry).map((t) => [t.destination.code, t.availability]));
    expect(states).toEqual({ home: 'ready', attendance: 'not_built', tasks: 'not_built', leave: 'ready', profile: 'not_built' });
    // S1.70a (R-1231): the Tasks tab follows the field tasks licence `hrm.tasks`, not the core one (GHR-16: nothing is offered that the company did not buy).
    const noTasks = Object.fromEntries(tabs(policy(['platform.base', 'hrm.core']), registry).map((t) => [t.destination.code, t.availability]));
    expect(noTasks.tasks).toBe('not_licensed');
    const unlicensed = Object.fromEntries(tabs(policy(['platform.base']), registry).map((t) => [t.destination.code, t.availability]));
    expect(unlicensed.leave).toBe('not_licensed');
  });

  it('the Services menu lists only licensed entries (GHR-16) and a function that needs a trusted phone says so', () => {
    const registry = new ScreenRegistry();
    registry.register('payslips');
    const trusted = servicesMenu(policy(['platform.base', 'hrm.core', 'hrm.payroll'], { trustRequired: true, trustedFunctions: ['payslip'], deviceTrust: 'trusted' }), registry);
    expect(trusted.map((e) => e.destination.code)).toEqual(['payslips', 'documents', 'requests', 'announcements', 'search', 'benefits', 'tax', 'exit']); // S1.71c adds exit; assets and grievances need employee relations. S1.71b adds benefits and tax behind the same trusted-phone gate as pay; S1.71a announcements and search
    expect(trusted[0]?.availability).toBe('ready');
    const untrusted = servicesMenu(policy(['platform.base', 'hrm.core', 'hrm.payroll'], { trustRequired: true, trustedFunctions: ['payslip'], deviceTrust: 'pending' }), registry);
    expect(untrusted[0]?.availability).toBe('needs_trust');
    expect(servicesMenu(policy(['platform.base']), registry)).toEqual([]);
    // S1.71b: internal jobs show only where recruitment is licensed (GHR-16)
    expect(servicesMenu(policy(['platform.base', 'hrm.core']), registry).map((e) => e.destination.code)).not.toContain('jobs');
    expect(servicesMenu(policy(['platform.base', 'hrm.core', 'hrm.recruitment']), registry).map((e) => e.destination.code)).toContain('jobs');
    // S1.71c: assets and the person's own grievances show only where employee relations is licensed
    expect(servicesMenu(policy(['platform.base', 'hrm.core', 'hrm.relations']), registry).map((e) => e.destination.code)).toEqual(expect.arrayContaining(['assets', 'cases']));
  });

  it('MOB-34, E2E-F1: the workspace switch shows only with a role AND a built AND licensed workspace', () => {
    const registry = new ScreenRegistry();
    const p = policy(['platform.base', 'hrm.core']);
    expect(workspaces(p, registry, ['manager'])).toEqual([]);
    registry.register('workspace.manager');
    expect(workspaces(p, registry, ['manager'])).toEqual(['manager']);
    expect(workspaces(p, registry, [])).toEqual([]);
    registry.register('workspace.payroll');
    expect(workspaces(p, registry, ['payroll'])).toEqual([]); // payroll workspace needs hrm.payroll
    registry.register('workspace.executive'); // S1.69d (MUX-02)
    expect(workspaces(p, registry, ['executive', 'manager'])).toEqual(['executive', 'manager']);
  });

  it('MUX-10: deep links from a push or notification are read strictly', () => {
    expect(parseDeepLink('/me/payslips/0a1b2c3d-0000-4000-8000-000000000001')).toEqual({ destination: 'payslips', id: '0a1b2c3d-0000-4000-8000-000000000001' });
    // S1.68d (MOB-82): the payslip notice's own link names the payslip in its query; nothing else of a query is read.
    expect(parseDeepLink('/me/payslips?slip=0a1b2c3d-0000-4000-8000-000000000002')).toEqual({ destination: 'payslips', id: '0a1b2c3d-0000-4000-8000-000000000002' });
    expect(parseDeepLink('/me/payslips?slip=not-an-id')).toEqual({ destination: 'payslips', id: null });
    expect(parseDeepLink('/me/documents?slip=0a1b2c3d-0000-4000-8000-000000000002')).toEqual({ destination: 'documents', id: null });
    expect(parseDeepLink('/approvals')).toEqual({ destination: 'tasks', id: null });
    // S1.70a: the task notices' own link (`/tasks/<id>`) and the app's scheme open that task.
    expect(parseDeepLink('/tasks/0192a000-0000-7000-8000-000000000001')).toEqual({ destination: 'tasks', id: '0192a000-0000-7000-8000-000000000001' });
    expect(parseDeepLink('erpmobile://tasks/0192a000-0000-7000-8000-000000000001')).toEqual({ destination: 'tasks', id: '0192a000-0000-7000-8000-000000000001' });
    expect(parseDeepLink('erpmobile://leave/abc-123')).toEqual({ destination: 'leave', id: 'abc-123' });
    expect(parseDeepLink('/something/unmapped')).toEqual({ destination: 'home', id: null });
    // S1.68c item 17: the links of the change-request, document and letter notices (no id of a person or a file travels beyond the record's own id)
    expect(parseDeepLink('/me/requests')).toEqual({ destination: 'profile', id: null });
    expect(parseDeepLink('/me/assets')).toEqual({ destination: 'assets', id: null });
    // S1.74d (R-2694): the corrected links of approval requests; the phone has no page for a pay run, a loan or a hiring request, so those open Home.
    for (const link of ['/payroll/runs/0192a000-0000-7000-8000-000000000001', '/payroll/loans/0192a000-0000-7000-8000-000000000001', '/recruitment?offer=0192a000-0000-7000-8000-000000000001', '/people/employees/0192a000-0000-7000-8000-000000000001?tab=timeline']) {
      expect(parseDeepLink(link)?.destination).toBe('home');
    }
    expect(parseDeepLink('/learning/my?employmentId=0192a000-0000-7000-8000-000000000001')).toEqual({ destination: 'learning', id: null });
    expect(parseDeepLink('/me/separation')).toEqual({ destination: 'exit', id: null });
    // S1.71c review L6: the leaver's own acceptance notice carries the record's web address
    expect(parseDeepLink('/people/separations/0197a0a0-0000-7000-8000-000000000001')).toEqual({ destination: 'exit', id: '0197a0a0-0000-7000-8000-000000000001' });
    // S1.71c (ERL-08): the case team's link opens no case on the phone
    expect(openLink(policy(['platform.base', 'hrm.core', 'hrm.relations']), new ScreenRegistry(), parseDeepLink('/cases/0197a0a0-0000-7000-8000-000000000001') as DeepLink).destination).toBe('home');
    expect(parseDeepLink('/me/documents?paper=0a1b2c3d-0000-4000-8000-000000000001')).toEqual({ destination: 'documents', id: null });
    expect(parseDeepLink('/me/letters?letter=0a1b2c3d-0000-4000-8000-000000000001')).toEqual({ destination: 'documents.letters', id: null });
    for (const bad of ['https://evil.example/x', '//evil.example', 'javascript:alert(1)', '/me/../admin', 'erpmobile://x/../y', '', null, undefined, '/a\nb', 'file:///etc/passwd']) {
      expect(parseDeepLink(bad as string)).toBeNull();
    }
  });

  it('a link waits until the person is signed in and is opened once; an unavailable destination opens its "not available" state', () => {
    const held = new PendingLink();
    held.hold(parseDeepLink('/me/payslips'));
    const registry = new ScreenRegistry();
    const link = held.take();
    expect(held.take()).toBeNull();
    expect(openLink(policy(['platform.base', 'hrm.core', 'hrm.payroll']), registry, link!)).toEqual({ destination: 'payslips', availability: 'not_built' });
    expect(openLink(policy(['platform.base']), registry, link!)).toEqual({ destination: 'payslips', availability: 'not_licensed' });
    expect(openLink(policy(['platform.base']), registry, { destination: 'nonsense', id: null })).toEqual({ destination: 'home', availability: 'ready' });
    expect(availability(policy(['platform.base']), TABS[0]!, registry)).toBe('ready');
  });

  it('G25, FR-HRM-ATT-07: the message about a published roster opens the coming shifts in the attendance function', () => {
    // The link names the person: a manager reads the shifts of the person of the team, not their own (R-3814).
    expect(parseDeepLink('/me/shifts/0a1b2c3d-0000-4000-8000-000000000001/2026-12-31')).toEqual({ destination: 'attendance.shifts', id: '0a1b2c3d-0000-4000-8000-000000000001' });
    expect(parseDeepLink('/me/shifts')).toEqual({ destination: 'attendance.shifts', id: null });
  });

  it('S1.68b, MUX-10: the workflow\'s link of a leave request opens that request in the leave tab, not attendance; a sub-screen opens by its dotted code once its slice registered it', () => {
    const id = '0a1b2c3d-0000-4000-8000-000000000001';
    expect(parseDeepLink(`/time/leave/requests/${id}`)).toEqual({ destination: 'leave', id });
    expect(parseDeepLink('/time/punches')).toEqual({ destination: 'attendance', id: null }); // the general time path is still attendance
    expect(parseDeepLink(`erpmobile://leave.decision/${id}`)).toEqual({ destination: 'leave.decision', id });
    const registry = new ScreenRegistry();
    const link = parseDeepLink(`erpmobile://leave.decision/${id}`)!;
    expect(openLink(policy(['platform.base', 'hrm.core']), registry, link)).toEqual({ destination: 'home', availability: 'ready' }); // not registered: Home, never a dead page
    registry.register('leave.decision', (given) => given);
    expect(openLink(policy(['platform.base', 'hrm.core']), registry, link)).toEqual({ destination: 'leave.decision', availability: 'ready' });
    expect(openLink(policy(['platform.base']), registry, link)).toEqual({ destination: 'home', availability: 'ready' }); // the parent function is not licensed
    expect(registry.render('leave.decision', id)).toBe(id); // the link's id reaches the screen
  });
});

describe('home widgets (FR-HRM-MOB-30 to -33, SSP-06)', () => {
  const registry = builtInWidgets(new WidgetRegistry());
  const all = policy(['platform.base', 'hrm.core', 'hrm.payroll'], { trustRequired: false });

  it('shows only licensed and permitted widgets, in the tenant\'s order (MOB-32), the rest in registration order', () => {
    const permissions = new Set(['ntf.in_app_items.read']);
    expect(visibleWidgets(registry, all, permissions).map((w) => w.code)).toEqual(['notifications', 'payslip_notice', 'pending_sync', 'last_synced']);
    expect(visibleWidgets(registry, all, new Set()).map((w) => w.code)).toEqual(['payslip_notice', 'pending_sync', 'last_synced']);
    expect(visibleWidgets(registry, policy(['platform.base']), permissions).map((w) => w.code)).toEqual(['notifications', 'pending_sync', 'last_synced']);
    expect(visibleWidgets(registry, all, permissions, ['last_synced', 'notifications']).map((w) => w.code)).toEqual(['last_synced', 'notifications', 'payslip_notice', 'pending_sync']);
    expect(widgetOrderOf({ widgetOrder: ['a', 7, 'b'] })).toEqual(['a', 'b']);
    expect(widgetOrderOf(null)).toEqual([]);
    // FR-HRM-SSP-11 (S1.91): a card the set-up of the person's role hides is not shown.
    expect(visibleWidgets(registry, all, permissions, [], undefined, widgetOrderOf({ hiddenWidgets: ['notifications'] }, 'hiddenWidgets')).map((w) => w.code)).toEqual(['payslip_notice', 'pending_sync', 'last_synced']);
  });

  it('MOB-33: the home reads the cache first, then refreshes; a failing widget keeps its cached copy and says why', async () => {
    const cache = kv();
    const now = new Date('2026-12-14T08:00:00Z');
    let fail = false;
    const widget = { code: 'w', title: 'widget.notifications.title' as const, permission: null, feature: 'platform.base', offline: 'cache' as const, load: async () => { if (fail) throw Object.assign(new Error('x'), { code: 'errors.api.rate_limited' }); return { n: 1 }; } };
    const context = { api: null, clock: { now: () => now }, syncStatus: async () => { throw new Error('unused'); } } as unknown as WidgetContext;
    expect((await readCached(cache, [widget]))[0]).toMatchObject({ data: null, fetchedAt: null });
    const fresh = await refreshWidgets(cache, [widget], context, [], true);
    expect(fresh[0]).toMatchObject({ data: { n: 1 }, error: null, fetchedAt: now.toISOString() });
    const cached = await readCached(cache, [widget]);
    expect(cached[0]).toMatchObject({ data: { n: 1 } });
    fail = true;
    const failed = await refreshWidgets(cache, [widget], context, cached, true);
    expect(failed[0]).toMatchObject({ data: { n: 1 }, error: 'errors.api.rate_limited' });
    // offline: the cached copy stays, with no error; with nothing cached the widget says it needs a connection
    expect((await refreshWidgets(cache, [widget], context, cached, false))[0]).toMatchObject({ data: { n: 1 }, error: null });
    expect((await refreshWidgets(cache, [widget], context, [], false))[0]).toMatchObject({ data: null, error: 'errors.client.offline' });
    expect(freshnessMinutes({ fetchedAt: now.toISOString() }, new Date(now.getTime() + 5 * 60_000))).toBe(5);
    expect(freshnessMinutes({ fetchedAt: null }, now)).toBeNull();
    expect(freshnessMinutes({ fetchedAt: now.toISOString() }, new Date(now.getTime() - 60_000))).toBe(0);
  });

  it('a damaged cache entry counts as none', async () => {
    const cache = kv();
    cache.map.set('widget.pending_sync', '{not json');
    expect((await readCached(cache, [registry.all().find((w) => w.code === 'pending_sync')!]))[0]).toMatchObject({ data: null });
  });

  it('the payslip widget reads only whether one is ready and its period label, never an amount', async () => {
    const calls: string[] = [];
    const api = { json: async (_m: string, path: string) => { calls.push(path); return { body: [{ periodLabel: 'November 2026', net: '123456.00', gross: '1' }] }; } };
    const widget = registry.all().find((w) => w.code === 'payslip_notice')!;
    const data = await widget.load({ api, clock: { now: () => new Date() }, syncStatus: async () => { throw new Error('x'); } } as unknown as WidgetContext);
    expect(data).toEqual({ available: true, count: 1, latest: 'November 2026' });
    expect(JSON.stringify(data)).not.toContain('123456');
    expect(calls).toEqual(['/api/hrm/my/payslips']);
  });
});

describe('branding (FR-HRM-MOB-10)', () => {
  it('uses a tenant colour only when its contrast passes; otherwise the default', () => {
    const onPrimary = theme.colours.light.colorOnPrimary;
    expect(contrastRatio('#000000', '#ffffff')).toBeCloseTo(21, 0);
    const good = '#1f4e79';
    expect(primaryAllowed(good, 'light')).toBe(contrastRatio(good, onPrimary) >= 4.5 && contrastRatio(good, theme.colours.light.colorBg) >= 3);
    expect(readBranding({ branding: { name: ' Acme Ltd ', primaryColour: '#ffff00', logoPath: '/branding/logo.png' } }, 'light').primary).toBeNull();
    const dark = readBranding({ branding: { name: 'Acme Ltd', primaryColour: '#0b3d91', logoPath: '/branding/logo.png' } }, 'light');
    expect(dark).toEqual({ name: 'Acme Ltd', primary: '#0b3d91', logoPath: '/branding/logo.png' });
  });

  it('drops an unsafe name or logo alone: a logo only as a path on the company host, never another host or a traversal', () => {
    const b = readBranding({ branding: { name: '<script>', primaryColour: 'red', logoPath: 'https://evil.example/x.png' } }, 'light');
    expect(b).toEqual(defaultBranding);
    expect(readBranding({ branding: { logoPath: '/a/../b.png' } }, 'light').logoPath).toBeNull();
    expect(readBranding(null, 'light')).toEqual(defaultBranding);
  });
});

describe('what works offline (FR-HRM-OFF-01)', () => {
  it('is generated from the policy: nothing is kept offline until the company sets a limit; unlicensed features are left out', () => {
    expect(offlineMatrix(policy(['platform.base']), shellOfflineFeatures).every((r) => r.mode === 'online_only')).toBe(true);
    const rows = offlineMatrix(policy(['platform.base'], { maxOfflineHours: 24 }), [...shellOfflineFeatures, { code: 'leave', label: 'nav.leave', feature: 'hrm.core', mode: 'queue' }]);
    expect(rows.map((r) => [r.code, r.mode])).toEqual([['home', 'read_only'], ['sync_status', 'full'], ['settings', 'full'], ['notifications', 'read_only']]);
  });
});
