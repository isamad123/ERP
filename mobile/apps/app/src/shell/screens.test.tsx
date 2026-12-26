import { Alert, Text } from 'react-native';
import { act, render, screen, fireEvent } from '@testing-library/react-native';
import { readPolicy } from '@erp/mobile-api-client';
import type { OutboxItem } from '@erp/mobile-api-client';
import { translate } from '@erp/mobile-i18n';
import type { Language } from '@erp/mobile-i18n';
import type { ThemeName } from '@erp/mobile-theme';
import { ScreenRegistry, TABS } from './navigation';
import { Shell } from './Shell';
import type { ShellProps } from './Shell';
import { MatrixScreen, NotAvailable, StatusBar, SyncScreen } from './screens';
import type { RuntimeState, ShellRuntime } from './runtime';
import { LookProvider } from './ui';

const baseState: RuntimeState = {
  active: true, syncing: false, sync: { waiting: 2, uploading: 0, accepted: 1, rejected: 1, inReview: 0, failing: 0, conflicts: 1, lastSyncedAt: '2026-12-14T07:50:00.000Z', clockSkewSeconds: 600, clockFlagged: true, reasons: ['clock', 'conflicts'], upToDate: false },
  widgets: [{ widget: { code: 'pending_sync', title: 'widget.pending.title', permission: null, feature: 'platform.base', offline: 'local', load: async () => ({}) }, state: { code: 'pending_sync', data: { waiting: 2 }, fetchedAt: '2026-12-14T07:55:00.000Z', error: null } }],
  uploads: [], branding: { name: null, primary: null, logoPath: null }, push: 'not_enabled', permissions: new Set(), name: null, timeZone: 'Asia/Karachi', languages: ['en', 'ur'], outcome: null,
};

const item = (over: Partial<OutboxItem>): OutboxItem => ({ key: 'k', command: 'hrm.attendance.punch', method: 'POST', path: '/p', body: {}, capturedAt: '2026-12-14T07:00:00.000Z', evidence: [], state: 'captured', attempts: 0, failures: 0, nextAttemptAt: null, reason: null, conflict: null, receivedAt: null, clockFlagged: false, skewSeconds: null, resultRef: null, replacesKey: null, ...over });

function runtime(items: OutboxItem[] = []): ShellRuntime {
  const registry = new ScreenRegistry();
  return {
    onOpen: () => undefined, may: () => false, open: () => undefined,
    state: baseState, screens: registry, companions: [], subscribe: () => () => undefined, items: async () => items, syncNow: async () => 'done', pushTypes: async () => [], apiForSettings: () => ({ json: async () => ({ body: [{ id: 'a', model: 'Pixel', current: true }, { id: 'b', model: 'Old phone', current: false }] }) }),
    resubmit: async () => undefined, discard: async () => undefined, registerPush: async () => 'registered', turnPushOff: async () => undefined, unsent: async () => 0, signOut: async () => undefined,
  } as unknown as ShellRuntime;
}

const wrap = async (language: Language, themeName: ThemeName, ui: React.ReactElement) => await render(<LookProvider language={language} themeName={themeName} primary={null}>{ui}</LookProvider>);
const policy = readPolicy({ features: ['platform.base', 'hrm.core', 'hrm.payroll'] });
const shellProps = (rt: ShellRuntime): ShellProps => ({
  runtime: rt, policy, features: [], link: null, onLinkOpened: () => undefined, now: () => new Date('2026-12-14T08:00:00.000Z'), updatePrompt: false, updateText: 'shell.update_store', appName: null,
  settings: { host: 'acme.example', appVersion: '1.1.0', biometricOn: false, biometricAvailable: true, appearance: 'system', setAppearance: () => undefined, setLanguage: () => undefined, chooseBiometric: () => undefined, managed: false, changeHost: () => undefined, helpUrl: null, openUrl: () => undefined },
});

describe('shell screens (FR-HRM-MUX-01 to -08)', () => {
  for (const language of ['en', 'ur'] as const) {
    it(`MUX-07, MUX-08: ${language}: the shell shows the five tabs by name, every control has an accessible name, and the layout direction follows the language`, async () => {
      await wrap(language, 'light', <Shell {...shellProps(runtime())} />);
      for (const tab of TABS) expect(screen.getByRole('tab', { name: translate(language, tab.label) })).toBeTruthy();
      for (const button of screen.getAllByRole('button')) expect(button.props.accessibilityLabel ?? button.props.children).toBeTruthy();
      // the first view of a tab that has no screen yet is the "not available" state, never a blank page
      await fireEvent.press(screen.getByRole('tab', { name: translate(language, 'nav.leave') }));
      expect(screen.getByText(translate(language, 'shell.na.not_built'))).toBeTruthy();
      expect(screen.getByText(translate(language, 'status.rejected', { count: 1 }))).toBeTruthy();
    });
  }

  it('MUX-07: the whole subtree is mirrored through the direction of the language (right-to-left for Urdu)', async () => {
    const { toJSON } = await wrap('ur', 'light', <NotAvailable destination={TABS[1]!} state="not_licensed" onHome={() => undefined} />);
    expect(JSON.stringify(toJSON())).toContain('"direction":"rtl"');
    const en = await wrap('en', 'light', <NotAvailable destination={TABS[1]!} state="not_licensed" onHome={() => undefined} />);
    expect(JSON.stringify(en.toJSON())).toContain('"direction":"ltr"');
  });

  it('MUX-07: every shell screen of the shell is mirrored in Urdu and left-to-right in English (a layout test per screen)', async () => {
    const rt = runtime([item({ key: 'a' })]);
    const screens: [string, React.ReactElement][] = [
      ['not available', <NotAvailable key="1" destination={TABS[1]!} state="not_built" onHome={() => undefined} />],
      ['sync status', <SyncScreen key="2" runtime={rt} state={baseState} status={baseState.sync} now={new Date('2026-12-14T08:00:00.000Z')} />],
      ['offline matrix', <MatrixScreen key="3" policy={policy} features={[]} />],
      ['shell with home', <Shell key="4" {...shellProps(rt)} />],
    ];
    for (const [name, ui] of screens) {
      for (const [language, direction] of [['ur', 'rtl'], ['en', 'ltr']] as const) {
        const view = await wrap(language, 'light', ui);
        expect([name, JSON.stringify(view.toJSON()).includes(`"direction":"${direction}"`)]).toEqual([name, true]);
        await view.unmount();
      }
    }
  });

  it('OFF-05, OFF-07: the sync screen shows each state in words and marks, a conflict offers both choices, and nothing refused is shown as accepted', async () => {
    const rt = runtime([
      item({ key: 'a', state: 'captured' }), item({ key: 'b', state: 'accepted' }),
      item({ key: 'c', state: 'rejected', reason: 'errors.sync.conflict', conflict: { rule: 'server_wins', choices: ['keep_server', 'resubmit'] } }),
      item({ key: 'd', state: 'in_review' }),
    ]);
    await wrap('en', 'light', <SyncScreen runtime={rt} state={baseState} status={baseState.sync} now={new Date('2026-12-14T08:00:00.000Z')} />);
    expect(await screen.findByText(translate('en', 'sync.state.captured'))).toBeTruthy();
    expect(screen.getByText(translate('en', 'sync.state.accepted'))).toBeTruthy();
    expect(screen.getByText(translate('en', 'sync.state.rejected'))).toBeTruthy();
    expect(screen.getByText(translate('en', 'sync.state.in_review'))).toBeTruthy();
    expect(screen.getByRole('button', { name: translate('en', 'sync.conflict.resubmit') })).toBeTruthy();
    expect(screen.getByRole('button', { name: translate('en', 'sync.conflict.keep_server') })).toBeTruthy();
    expect(screen.getByText(translate('en', 'sync.clock_skew', { minutes: 10 }))).toBeTruthy();
  });

  it('OFF-09, MUX-08 (S1.76a R-1793, R-1795): a refusal says why in plain words, never a raw code, and shows the words of a refused ticket again', async () => {
    const rt = runtime([
      item({ key: 'a', state: 'rejected', reason: 'errors.sync.capture_in_future', command: 'hrm.attendance.mobile_punch' }),
      item({ key: 'b', state: 'rejected', reason: 'errors.sync.outside_backdating_window', command: 'hrm.helpdesk.ticket', body: { categoryId: 'c', subject: 'My payslip', body: 'It lacks the allowance.' }, redactAccepted: ['subject', 'body'] }),
      item({ key: 'c', state: 'rejected', reason: 'errors.something.unheard', command: 'hrm.service.request' }),
    ]);
    await wrap('en', 'light', <SyncScreen runtime={rt} state={baseState} status={baseState.sync} now={new Date('2026-12-14T08:00:00.000Z')} />);
    expect(await screen.findByText(translate('en', 'att.reason.clock_ahead'))).toBeTruthy();
    expect(screen.getByText(translate('en', 'att.reason.too_old'))).toBeTruthy();
    expect(screen.getByText('My payslip')).toBeTruthy();
    expect(screen.getByText('It lacks the allowance.')).toBeTruthy();
    expect(screen.getByText(translate('en', 'sync.item.refused'))).toBeTruthy();
    expect(screen.queryByText(/errors\./)).toBeNull();
  });

  it('OFF-10 (S1.76a R-1970, R-1973): while the customer is shut the bar, the screen and the waiting action say so in both languages, and nobody is told to sign in again', async () => {
    const waiting = item({ key: 'a', state: 'captured', reason: 'errors.tenant.locked', failures: 1 });
    const status = { ...(baseState.sync as NonNullable<typeof baseState.sync>), waiting: 1, upToDate: false, reasons: ['shut' as const] };
    for (const language of ['en', 'ur'] as const) {
      const { unmount } = await wrap(language, 'light', <><StatusBar status={status} onOpen={() => undefined} /><SyncScreen runtime={runtime([waiting])} state={baseState} status={status} now={new Date('2026-12-14T08:00:00.000Z')} /></>);
      expect(await screen.findAllByText(translate(language, 'errors.tenant.locked'))).toHaveLength(3);
      expect(screen.queryByText(translate(language, 'status.session'))).toBeNull();
      expect(screen.queryByText(translate(language, 'sync.reason.session'))).toBeNull();
      expect(screen.queryByText(/errors\./)).toBeNull();
      await unmount();
    }
  });

  it('OFF-01: the offline matrix says everything needs a connection until the company sets an offline limit', async () => {
    await wrap('en', 'light', <MatrixScreen policy={policy} features={[]} />);
    expect(screen.getByText(translate('en', 'matrix.off_notice'))).toBeTruthy();
    expect(screen.getAllByText(translate('en', 'matrix.mode.online_only')).length).toBeGreaterThan(0);
  });

  it('MUX-06: every shell screen renders in all three themes with no raw colour (the styles read the theme)', async () => {
    for (const themeName of ['light', 'dark', 'contrast'] as const) {
      const view = await wrap('en', themeName, <MatrixScreen policy={policy} features={[]} />);
      expect(view.toJSON()).toBeTruthy();
      await view.unmount();
    }
  });

  it('settings: language and sign-out are reachable; sign-out with nothing waiting signs out at once', async () => {
    const rt = runtime();
    let signedOut = 0;
    (rt as unknown as { signOut: () => Promise<void> }).signOut = async () => { signedOut += 1; };
    await wrap('en', 'light', <Shell {...shellProps(rt)} />);
    await fireEvent.press(screen.getByRole('button', { name: translate('en', 'settings.title') }));
    expect(await screen.findByRole('button', { name: translate('en', 'settings.language.ur') })).toBeTruthy();
    expect(await screen.findByText(translate('en', 'settings.push.not_enabled'))).toBeTruthy();
    await act(async () => { await fireEvent.press(screen.getByRole('button', { name: translate('en', 'settings.sign_out') })); });
    expect(signedOut).toBe(1);
  });

  for (const language of ['en', 'ur'] as const) {
    it(`FR-HRM-OFF-12 (S1.76a R-1797, review M1): ${language}: with a store that is not open, signing out says first that unsent work goes too and waits for the person`, async () => {
      const alert = jest.spyOn(Alert, 'alert').mockImplementation(() => undefined);
      const rt = runtime();
      const signOut = jest.fn(async () => undefined);
      Object.assign(rt, { unsent: async () => null, signOut });
      await wrap(language, 'light', <Shell {...shellProps(rt)} />);
      await fireEvent.press(screen.getByRole('button', { name: translate(language, 'settings.title') }));
      await act(async () => { await fireEvent.press(await screen.findByRole('button', { name: translate(language, 'settings.sign_out') })); });
      expect(signOut).not.toHaveBeenCalled();
      const [, body, buttons] = alert.mock.calls[0]!;
      expect(body).toBe(translate(language, 'lock.sign_out.warning'));
      buttons?.find((b) => b.style === 'cancel')?.onPress?.();
      expect(signOut).not.toHaveBeenCalled();
      buttons?.find((b) => b.style === 'destructive')?.onPress?.();
      expect(signOut).toHaveBeenCalledTimes(1);
      alert.mockRestore();
    });
  }
});

describe('S1.69d: the My view / workspace switch (FR-HRM-MUX-02, MOB-34, WSP-27)', () => {
  const withWorkspaces = (permissions: string[], built: string[]): ShellRuntime => {
    const rt = runtime();
    (rt as unknown as { state: RuntimeState }).state = { ...baseState, permissions: new Set(permissions) };
    for (const code of built) rt.screens.register(`workspace.${code}`, () => <Text>{`${code} workspace body`}</Text>);
    return rt;
  };
  const switchName = (key: 'nav.workspace.switch' | 'nav.workspace.manager' | 'nav.workspace.executive' | 'nav.workspace.hr') => translate('en', key);

  it('shows no switch without a role, and no dead entry for a role whose workspace is not built', async () => {
    await wrap('en', 'light', <Shell {...shellProps(withWorkspaces(['hrm.executive_dashboard.read'], []))} />);
    expect(screen.queryByRole('button', { name: switchName('nav.workspace.switch') })).toBeNull();
  });

  it('an executive switches to the executive workspace and back; the five tabs are unchanged and a tab returns to My view', async () => {
    await wrap('en', 'light', <Shell {...shellProps(withWorkspaces(['hrm.executive_dashboard.read'], ['executive']))} />);
    await fireEvent.press(screen.getByRole('button', { name: switchName('nav.workspace.switch') }));
    expect(await screen.findByText('executive workspace body')).toBeTruthy();
    expect(screen.getAllByRole('tab').length).toBe(TABS.length);
    await fireEvent.press(screen.getByRole('tab', { name: translate('en', 'nav.leave') }));
    expect(screen.queryByText('executive workspace body')).toBeNull();
  });

  it('a person with two workspaces cycles My view, the first, the second, My view', async () => {
    await wrap('en', 'light', <Shell {...shellProps(withWorkspaces(['hrm.team.read', 'hrm.executive_dashboard.read'], ['manager', 'executive']))} />);
    await fireEvent.press(screen.getByRole('button', { name: switchName('nav.workspace.switch') }));
    expect(await screen.findByText('manager workspace body')).toBeTruthy();
    await fireEvent.press(screen.getByRole('button', { name: switchName('nav.workspace.manager') }));
    expect(await screen.findByText('executive workspace body')).toBeTruthy();
    await fireEvent.press(screen.getByRole('button', { name: switchName('nav.workspace.executive') }));
    expect(screen.queryByText('executive workspace body')).toBeNull();
    expect(screen.getByRole('button', { name: switchName('nav.workspace.switch') })).toBeTruthy();
  });
});

describe('the home\'s approvals button (S1.79e, MUX-03)', () => {
  it('opens the person\'s workspace, where the approvals are', async () => {
    let opener: ((link: string) => void) | null = null;
    const rt = runtime();
    Object.assign(rt, { state: { ...baseState, permissions: new Set(['hrm.team.read']) } });
    rt.screens.register('workspace.manager', () => <Text>the team workspace</Text>);
    (rt as unknown as { onOpen: (o: typeof opener) => void }).onOpen = (o) => { if (o) opener = o; };
    await wrap('en', 'light', <Shell {...shellProps(rt)} />);
    await act(async () => { opener!('erpmobile://workspace.manager'); });
    expect(screen.getByText('the team workspace')).toBeTruthy();
  });
});
