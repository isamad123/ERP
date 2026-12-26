// The shell of the signed-in app (S1.65c item 12; FR-HRM-MUX-01 to -04, MOB-11 to -14, MOB-34, MUX-10): a top bar with Services and Settings, the sync status bar, the content, and
// five tabs at the bottom. A destination that is not licensed, not built or needs a trusted phone shows its own clear "not available" screen, never a blank page.
import { Fragment, useEffect, useMemo, useState } from 'react';
import { Pressable, StatusBar as SystemBar, StyleSheet, View } from 'react-native';
import type { PolicyView } from '@erp/mobile-api-client';
import type { MessageKey } from '@erp/mobile-i18n';
import { theme } from '@erp/mobile-theme';
import { SERVICES, TABS, availability, openLink, parseDeepLink, servicesMenu, workspaces } from './navigation';
import type { Destination, WorkspaceCode } from './navigation';
import type { OfflineFeature } from './offlineMatrix';
import type { ShellRuntime } from './runtime';
import { Home } from './home';
import { MatrixScreen, NotAvailable, SettingsScreen, StatusBar, SyncScreen } from './screens';
import type { SettingsProps } from './screens';
import { Body, Button, Card, Page, Text, colours, touchTarget, useLook } from './ui';

type Route = { kind: 'dest'; code: string; id?: string | null } | { kind: 'services' } | { kind: 'sync' } | { kind: 'settings' } | { kind: 'matrix' };

export interface ShellProps {
  runtime: ShellRuntime;
  policy: PolicyView;
  settings: Omit<SettingsProps, 'runtime' | 'state' | 'policy' | 'openSync' | 'openMatrix'>;
  features: readonly OfflineFeature[];
  /** A link from a tapped alert, to be opened once (after the sign-in and the checks the shell is already behind). */
  link: string | null;
  onLinkOpened: () => void;
  now: () => Date;
  updatePrompt: boolean;
  updateText: MessageKey;
  appName: string | null;
}

const ROLE_PERMISSIONS: Record<WorkspaceCode, string> = { manager: 'hrm.team.read', hr: 'hrm.workspace.hr', payroll: 'hrm.workspace.payroll', executive: 'hrm.executive_dashboard.read' };

/** The switch cycles My view, then each workspace the person has, then My view again (MUX-02). */
function next(view: 'my' | WorkspaceCode, available: readonly WorkspaceCode[]): 'my' | WorkspaceCode {
  if (view === 'my') return available[0] ?? 'my';
  return available[available.indexOf(view) + 1] ?? 'my';
}

export function Shell(props: ShellProps) {
  const { t, themeName } = useLook();
  const c = colours(themeName);
  const [state, setState] = useState(props.runtime.state);
  const [route, setRoute] = useState<Route>({ kind: 'dest', code: 'home' });
  const [view, setView] = useState<'my' | WorkspaceCode>('my');
  useEffect(() => props.runtime.subscribe(() => setState(props.runtime.state)), [props.runtime]);

  useEffect(() => {
    props.runtime.onOpen((l) => {
      const parsed = parseDeepLink(l);
      if (!parsed) return;
      // S1.79e: the home's "approve" goes to the person's workspace, which holds the approvals (MUX-03).
      const workspace = parsed.destination.startsWith('workspace.') ? (parsed.destination.slice('workspace.'.length) as WorkspaceCode) : null;
      if (workspace && workspaces(props.policy, props.runtime.screens, [workspace]).length > 0) {
        setView(workspace);
        setRoute({ kind: 'dest', code: 'home' });
      } else setRoute({ kind: 'dest', code: openLink(props.policy, props.runtime.screens, parsed).destination, id: parsed.id });
    });
    return () => props.runtime.onOpen(null);
  }, [props.runtime, props.policy]);

  // MUX-10: a link opens its screen once, and only through the same availability checks as the menu.
  const { link, onLinkOpened, runtime, policy } = props;
  useEffect(() => {
    if (!link) return;
    const parsed = parseDeepLink(link);
    if (parsed) setRoute({ kind: 'dest', code: openLink(policy, runtime.screens, parsed).destination, id: parsed.id });
    onLinkOpened();
  }, [link, onLinkOpened, runtime, policy]);

  const roleWorkspaces = (Object.keys(ROLE_PERMISSIONS) as WorkspaceCode[]).filter((w) => state.permissions.has(ROLE_PERMISSIONS[w]));
  const available = useMemo(() => workspaces(policy, runtime.screens, roleWorkspaces), [policy, runtime, roleWorkspaces]);

  const all: Destination[] = [...TABS, ...SERVICES];
  const dest = route.kind === 'dest' ? all.find((d) => d.code === route.code) : undefined;
  const subScreen = route.kind === 'dest' && !dest && route.code.includes('.') && runtime.screens.has(route.code) ? route : null;
  let content;
  // S1.69d (MUX-02): the role workspace the person switched to; the five tabs stay as they are and a tap on one goes back to My view.
  if (view !== 'my' && available.includes(view) && route.kind === 'dest') content = <Page title={t(`nav.workspace.${view}` as MessageKey)}>{runtime.screens.render(`workspace.${view}`)}</Page>;
  else if (route.kind === 'sync') content = <SyncScreen runtime={runtime} state={state} status={state.sync} now={props.now()} />;
  else if (route.kind === 'matrix') content = <MatrixScreen policy={policy} features={props.features} />;
  else if (route.kind === 'settings') content = <SettingsScreen {...props.settings} runtime={runtime} state={state} policy={policy} openSync={() => setRoute({ kind: 'sync' })} openMatrix={() => setRoute({ kind: 'matrix' })} />;
  else if (route.kind === 'services') {
    content = (
      <Page title={t('nav.services')}>
        {servicesMenu(policy, runtime.screens).map(({ destination, availability: a }) => (
          <Button key={destination.code} label={a === 'ready' ? t(destination.label) : `${t(destination.label)} (${t('shell.na.title')})`} secondary onPress={() => setRoute({ kind: 'dest', code: destination.code })} />
        ))}
      </Page>
    );
  } else if (subScreen) {
    content = <Page>{runtime.screens.render(subScreen.code, subScreen.id ?? null)}</Page>;
  } else if (dest) {
    const a = availability(policy, dest, runtime.screens);
    if (a !== 'ready') content = <NotAvailable destination={dest} state={a} onHome={() => setRoute({ kind: 'dest', code: 'home' })} />;
    else if (dest.code === 'home') content = <Home runtime={runtime} state={state} now={props.now()} />;
    else content = <Page title={t(dest.label)}>{runtime.screens.render(dest.code, route.kind === 'dest' ? route.id ?? null : null) ?? <Card title={t('shell.na.title')}><Body>{t('shell.na.not_built')}</Body></Card>}</Page>;
  } else {
    content = <Home runtime={runtime} state={state} now={props.now()} />;
  }

  const activeTab = route.kind === 'dest' ? route.code : '';
  return (
    <View style={[styles.flex, { backgroundColor: c.colorBg }]}>
      <SystemBar barStyle="light-content" />
      <View style={[styles.topBar, { backgroundColor: c.colorHeader }]}>
        <Text accessibilityRole="header" style={[styles.brand, { color: c.colorOnHeader }]}>{props.appName ?? t('nav.home')}</Text>
        {available.length > 0 ? (
          <Button label={view === 'my' ? t('nav.workspace.switch') : t(`nav.workspace.${view}` as MessageKey)} onHeader onPress={() => setView(next(view, available))} />
        ) : null}
        <Button label={t('nav.services')} onHeader onPress={() => setRoute({ kind: 'services' })} />
        <Button label={t('settings.title')} onHeader onPress={() => setRoute({ kind: 'settings' })} />
      </View>
      {props.updatePrompt ? <Body muted>{t(props.updateText)}</Body> : null}
      <StatusBar status={state.sync} onOpen={() => setRoute({ kind: 'sync' })} />
      {props.runtime.companions.map((x, i) => <Fragment key={i}>{x.bar()}</Fragment>)}
      <View style={styles.flex}>{content}</View>
      <View accessibilityRole="tablist" accessibilityLabel={t('nav.menu_label')} style={[styles.tabs, { backgroundColor: c.colorSurfaceRaised, borderColor: c.colorBorderSubtle }]}>
        {TABS.map((tab) => {
          const selected = activeTab === tab.code;
          return (
            <Pressable key={tab.code} accessibilityRole="tab" accessibilityLabel={t(tab.label)} accessibilityState={{ selected }} onPress={() => { setView('my'); setRoute({ kind: 'dest', code: tab.code }); }} style={[styles.tab, selected && { borderTopColor: c.colorAccentGold }]}>
              <Text style={[styles.tabText, { color: selected ? c.colorPrimary : c.colorTextMuted }, selected && styles.tabSelected]}>{t(tab.label)}</Text>
            </Pressable>
          );
        })}
      </View>
    </View>
  );
}

const styles = StyleSheet.create({
  flex: { flex: 1 },
  topBar: { flexDirection: 'row', alignItems: 'center', gap: theme.scale.space2, padding: theme.scale.space2, flexWrap: 'wrap' },
  brand: { fontSize: theme.scale.fontSizeLg, fontWeight: '600', flexGrow: 1 },
  tabs: { flexDirection: 'row', borderTopWidth: theme.scale.borderWidth },
  tab: { flex: 1, minHeight: touchTarget, justifyContent: 'center', alignItems: 'center', paddingVertical: theme.scale.space2, borderTopWidth: theme.scale.space1, borderTopColor: 'transparent' },
  tabText: { fontSize: theme.scale.fontSizeSm },
  tabSelected: { fontWeight: '700' },
});
