// The screens of the signed-in shell (S1.65c items 12 to 18). They render the runtime's state and call its actions; no rule lives here. All text is from the catalogues
// (English and Urdu); amounts are never shown; a loading, empty, error and "not available" state exists for each.
import { useCallback, useEffect, useState } from 'react';
import { ActivityIndicator, Alert, Pressable, StyleSheet, View } from 'react-native';
import { minutesSince, plainReason, refusedWords } from '@erp/mobile-api-client';
import type { OutboxItem, PolicyView, SyncStatus } from '@erp/mobile-api-client';
import { formatDateTime, hasMessage } from '@erp/mobile-i18n';
import type { MessageKey } from '@erp/mobile-i18n';
import { theme } from '@erp/mobile-theme';
import { confirmSignOut } from '../auth/screens';
import type { Availability, Destination } from './navigation';
import { offlineMatrix, shellOfflineFeatures } from './offlineMatrix';
import type { OfflineFeature } from './offlineMatrix';
import type { RuntimeState, ShellRuntime } from './runtime';
import { freshnessMinutes } from './widgets';
import type { MobileWidget, WidgetState } from './widgets';
import { Body, Button, Card, Chip, Page, colours, touchTarget, useLook, Text, TextInput } from './ui';

// ------------------------------------------------------------------ the status bar and not available
export function StatusBar({ status, onOpen }: { status: SyncStatus | null; onOpen: () => void }) {
  const { t, themeName } = useLook();
  const c = colours(themeName);
  if (!status) return null;
  const reason = status.reasons[0] ?? 'idle';
  let text: string;
  let tone: 'ok' | 'wait' | 'bad' = 'wait';
  if (status.reasons.includes('locked')) { text = t('status.locked'); tone = 'bad'; }
  else if (status.reasons.includes('shut')) { text = t('errors.tenant.locked'); tone = 'bad'; }
  else if (status.reasons.includes('session') || status.reasons.includes('update_required')) { text = t(reason === 'session' ? 'status.session' : 'sync.reason.update_required'); tone = 'bad'; }
  else if (status.reasons.includes('offline')) { text = t('status.offline'); tone = 'wait'; }
  else if (status.failing > 0) { text = t('status.failing'); tone = 'bad'; }
  else if (status.rejected > 0) { text = t('status.rejected', { count: status.rejected }); tone = 'bad'; }
  else if (status.waiting > 0) { text = t('status.waiting', { count: status.waiting }); tone = 'wait'; }
  else { text = t('status.up_to_date'); tone = 'ok'; }
  const fill = { ok: c.colorSuccessSubtle, wait: c.colorWarningSubtle, bad: c.colorDangerSubtle }[tone];
  const mark = { ok: '✓', wait: '…', bad: '!' }[tone];
  return (
    <Pressable accessibilityRole="button" accessibilityLabel={`${text}. ${t('status.open')}`} onPress={onOpen} style={[styles.statusBar, { backgroundColor: fill }]}>
      <Text importantForAccessibility="no" style={[styles.statusMark, { color: c.colorText }]}>{mark}</Text>
      <Text style={[styles.statusText, { color: c.colorText }]}>{text}</Text>
    </Pressable>
  );
}

export function NotAvailable({ destination, state, onHome }: { destination: Destination; state: Exclude<Availability, 'ready'>; onHome: () => void }) {
  const { t } = useLook();
  const key: MessageKey = { not_licensed: 'shell.na.not_licensed', not_built: 'shell.na.not_built', needs_trust: 'shell.na.needs_trust' }[state] as MessageKey;
  return (
    <Page title={t(destination.label)}>
      <Card title={t('shell.na.title')}>
        <Body>{t(key)}</Body>
      </Card>
      <Button label={t('shell.na.back')} secondary onPress={onHome} />
    </Page>
  );
}

// ------------------------------------------------------------------ home
function WidgetBody({ widget, state, now }: { widget: MobileWidget; state: WidgetState; now: Date }) {
  const { t, language } = useLook();
  const data = state.data;
  if (data === null) {
    return <Body muted>{state.error === 'errors.client.offline' ? t('widget.offline') : state.error ? t('widget.error') : t('home.never')}</Body>;
  }
  switch (widget.code) {
    case 'notifications': {
      const items = (data.items as { id: string; title: string }[] | undefined) ?? [];
      return items.length === 0 ? <Body muted>{t('widget.notifications.empty')}</Body> : (
        <View style={styles.list}>
          <Body muted>{t('widget.notifications.unread', { count: Number(data.unread ?? 0) })}</Body>
          {items.map((i) => <Body key={i.id}>{i.title}</Body>)}
        </View>
      );
    }
    case 'payslip_notice':
      return (
        <View style={styles.list}>
          <Body>{data.available ? t('widget.payslip.available') : t('widget.payslip.none')}</Body>
          {typeof data.latest === 'string' ? <Body muted>{t('widget.payslip.latest', { period: data.latest })}</Body> : null}
        </View>
      );
    case 'pending_sync':
      return <Body>{t('widget.pending.body', { waiting: Number(data.waiting ?? 0) })}</Body>;
    case 'last_synced':
      return <Body>{typeof data.at === 'string' ? t('sync.last', { minutes: minutesSince(data.at, now) ?? 0 }) : t('widget.synced.never')}</Body>;
    default:
      return <Body muted>{formatDateTime(language, now, 'UTC')}</Body>;
  }
}

export function Home({ runtime, state, now }: { runtime: ShellRuntime; state: RuntimeState; now: Date }) {
  const { t } = useLook();
  return (
    <Page title={t('home.title')}>
      <Button label={state.syncing ? t('sync.syncing') : t('home.refresh')} secondary busy={state.syncing} onPress={() => void runtime.syncNow(true)} />
      {state.widgets.length === 0 ? <Body muted>{t('home.empty')}</Body> : null}
      {state.widgets.map(({ widget, state: w }) => {
        const age = freshnessMinutes(w, now);
        return (
          <Card key={widget.code} title={t(widget.title)}>
            <WidgetBody widget={widget} state={w} now={now} />
            {widget.offline !== 'local' ? <Body muted>{age === null ? t('home.never') : t('home.freshness', { minutes: age })}</Body> : null}
          </Card>
        );
      })}
    </Page>
  );
}

// ------------------------------------------------------------------ sync status
const tone = (state: OutboxItem['state']): 'ok' | 'wait' | 'bad' | 'info' => ({ captured: 'wait', uploading: 'wait', accepted: 'ok', rejected: 'bad', in_review: 'info' } as const)[state];

export function SyncScreen({ runtime, state, status, now }: { runtime: ShellRuntime; state: RuntimeState; status: SyncStatus | null; now: Date }) {
  const { t, language, themeName } = useLook();
  const [items, setItems] = useState<OutboxItem[] | null>(null);
  const [explain, setExplain] = useState<Record<string, string>>({});
  const load = useCallback(async () => setItems(await runtime.items()), [runtime]);
  useEffect(() => {
    void load();
  }, [load, status]);
  const reasonText = (item: OutboxItem) => (item.reason ? t(plainReason(item, hasMessage) as MessageKey) : null);
  return (
    <Page title={t('sync.title')}>
      <Button label={state.syncing ? t('sync.syncing') : t('sync.now')} busy={state.syncing} onPress={() => void runtime.syncNow(true)} />
      {status?.lastSyncedAt ? <Body muted>{t('sync.last', { minutes: minutesSince(status.lastSyncedAt, now) ?? 0 })}</Body> : <Body muted>{t('sync.never')}</Body>}
      {status?.reasons.filter((r) => r !== 'idle').map((r) => <Card key={r} title={t((r === 'shut' ? 'errors.tenant.locked' : `sync.reason.${r}`) as MessageKey)}>{r === 'clock' && status.clockSkewSeconds !== null ? <Body>{t('sync.clock_skew', { minutes: Math.max(1, Math.round(status.clockSkewSeconds / 60)) })}</Body> : null}</Card>)}
      {items === null ? <ActivityIndicator accessibilityLabel={t('sync.syncing')} /> : items.length === 0 ? <Body muted>{t('sync.empty')}</Body> : items.map((item) => (
        <Card key={item.key} title={item.command} label={`${item.command}. ${t(`sync.state.${item.state}` as MessageKey)}`}>
          <Chip label={t(`sync.state.${item.state}` as MessageKey)} tone={tone(item.state)} />
          <Body muted>{t('sync.item.captured', { time: formatDateTime(language, new Date(item.capturedAt), state.timeZone) })}</Body>
          {item.failures > 0 ? <Body muted>{t('sync.item.failures', { count: item.failures })}</Body> : null}
          {reasonText(item) ? <Body>{reasonText(item)}</Body> : null}
          {refusedWords(item).map((words, i) => <Text key={i} selectable accessibilityLabel={`${t('sync.item.words')}: ${words}`} style={{ color: colours(themeName).colorText }}>{words}</Text>)}
          {item.conflict ? (
            <View style={styles.list}>
              <Body>{t('sync.conflict.explain')}</Body>
              <TextInput accessibilityLabel={t('sync.conflict.explanation')} value={explain[item.key] ?? ''} onChangeText={(v) => setExplain({ ...explain, [item.key]: v })} style={[styles.input, { borderColor: colours('light').colorBorder }]} />
              <Button label={t('sync.conflict.resubmit')} onPress={() => void runtime.resubmit(item.key, explain[item.key]).then(load)} />
              <Button label={t('sync.conflict.keep_server')} secondary onPress={() => void runtime.discard(item.key).then(load)} />
            </View>
          ) : item.state === 'rejected' ? <Button label={t('sync.discard')} secondary onPress={() => void runtime.discard(item.key).then(load)} /> : null}
        </Card>
      ))}
      {state.uploads.length > 0 ? (
        <Card title={t('sync.uploads.title')}>
          {state.uploads.map((u) => (
            <View key={u.name} style={styles.list}>
              <Body>{t('sync.upload.progress', { sent: u.sent, total: u.total })}</Body>
              {u.failures > 0 ? <Button label={t('sync.upload.retry')} secondary onPress={() => void runtime.syncNow(true)} /> : null}
            </View>
          ))}
        </Card>
      ) : null}
    </Page>
  );
}

// ------------------------------------------------------------------ what works offline
export function MatrixScreen({ policy, features }: { policy: PolicyView; features: readonly OfflineFeature[] }) {
  const { t } = useLook();
  const rows = offlineMatrix(policy, [...shellOfflineFeatures, ...features]);
  return (
    <Page title={t('matrix.title')}>
      <Body>{t('matrix.intro')}</Body>
      {policy.maxOfflineHours === null ? <Card title={t('matrix.off_notice')}><View /></Card> : null}
      {rows.map((r) => (
        <Card key={r.code} title={t(r.label)}>
          <Chip label={t(`matrix.mode.${r.mode}` as MessageKey)} tone={r.mode === 'online_only' ? 'bad' : r.mode === 'queue' ? 'wait' : 'ok'} />
        </Card>
      ))}
    </Page>
  );
}

// ------------------------------------------------------------------ settings
export interface SettingsProps {
  runtime: ShellRuntime;
  state: RuntimeState;
  host: string;
  appVersion: string;
  policy: PolicyView;
  biometricOn: boolean;
  biometricAvailable: boolean;
  appearance: string;
  setAppearance: (value: 'system' | 'light' | 'dark' | 'contrast') => void;
  setLanguage: (language: 'en' | 'ur') => void;
  chooseBiometric: (enable: boolean) => void;
  managed: boolean;
  changeHost: () => void;
  openSync: () => void;
  openMatrix: () => void;
  helpUrl: string | null;
  openUrl: (url: string) => void;
}

interface PhoneRow { id: string; label: string | null; model: string | null; current: boolean }

export function SettingsScreen(p: SettingsProps) {
  const { t, language } = useLook();
  const [phones, setPhones] = useState<PhoneRow[] | null>(null);
  const [phoneError, setPhoneError] = useState(false);
  const [types, setTypes] = useState<{ group: string; enabled: boolean; mandatory: boolean }[]>([]);
  useEffect(() => {
    void p.runtime.pushTypes().then(setTypes);
  }, [p.runtime, p.state.push]);
  const toggleType = (group: string, enabled: boolean) => {
    setTypes((all) => all.map((x) => (x.group === group ? { ...x, enabled } : x)));
    void p.runtime.setPushType(group, enabled).catch(() => void p.runtime.pushTypes().then(setTypes));
  };
  const loadPhones = useCallback(async () => {
    try {
      const body = (await p.runtime.apiForSettings()?.json<unknown>('GET', '/api/iam/me/devices'))?.body;
      const rows = (Array.isArray(body) ? body : (body as { items?: unknown[] } | undefined)?.items ?? []) as { id: string; label?: string | null; model?: string | null; current?: boolean; isCurrent?: boolean }[];
      setPhones(rows.map((r) => ({ id: r.id, label: r.label ?? null, model: r.model ?? null, current: r.current === true || r.isCurrent === true })));
    } catch {
      setPhones([]);
    }
  }, [p.runtime]);
  useEffect(() => {
    void loadPhones();
  }, [loadPhones]);
  const signOutPhone = async (id: string) => {
    try {
      await p.runtime.apiForSettings()?.json('POST', `/api/iam/me/devices/${id}/revoke`, {});
      setPhoneError(false);
      await loadPhones();
    } catch {
      setPhoneError(true);
    }
  };
  const signOut = async () => {
    const unsent = await p.runtime.unsent();
    if (unsent === null) return confirmSignOut(p.runtime, t);
    if (unsent === 0) return void p.runtime.signOut();
    Alert.alert(t('settings.sign_out'), t('settings.sign_out.warning', { count: unsent }), [
      { text: t('settings.sign_out.sync_first'), onPress: () => p.openSync() },
      { text: t('settings.sign_out.anyway'), style: 'destructive', onPress: () => void p.runtime.signOut() },
      { text: t('settings.sign_out.cancel'), style: 'cancel' },
    ]);
  };
  const pushKey = p.state.push === 'unknown' ? null : (`settings.push.${p.state.push}` as MessageKey);
  const pushOn = p.state.push === 'registered';
  return (
    <Page title={t('settings.title')}>
      <Card title={t('settings.language')}>
        {p.state.languages.map((l) => <Button key={l} label={t(`settings.language.${l}` as MessageKey)} secondary={l !== language} onPress={() => p.setLanguage(l as 'en' | 'ur')} />)}
      </Card>
      <Card title={t('settings.appearance')}>
        {(['system', 'light', 'dark', 'contrast'] as const).map((a) => <Button key={a} label={t(`settings.appearance.${a}` as MessageKey)} secondary={p.appearance !== a} onPress={() => p.setAppearance(a)} />)}
      </Card>
      <Card title={t('settings.notifications')}>
        <Body>{t('settings.push')}</Body>
        {pushKey ? <Body muted>{t(pushKey)}</Body> : null}
        <Button label={pushOn ? t('settings.push.off') : t('settings.push.permission')} secondary={pushOn} onPress={() => void (pushOn ? p.runtime.turnPushOff() : p.runtime.registerPush(true))} />
        {types.length === 0 ? <Body muted>{t('settings.push.types_none')}</Body> : (
          <View style={styles.list} accessibilityLabel={t('settings.push.types')}>
            <Body>{t('settings.push.types')}</Body>
            {types.map((x) => (
              <Button key={x.group} label={`${x.group}: ${x.enabled ? t('settings.biometric.on') : t('settings.biometric.off')}${x.mandatory ? ` (${t('settings.push.type_required')})` : ''}`} secondary={!x.enabled} busy={x.mandatory} onPress={() => toggleType(x.group, !x.enabled)} />
            ))}
          </View>
        )}
      </Card>
      <Card title={t('settings.security')}>
        {p.policy.biometric === 'required' ? <Body>{t('settings.biometric.required')}</Body> : null}
        {p.biometricAvailable && p.policy.biometric !== 'off' ? (
          <Button label={`${t('settings.biometric')}: ${p.biometricOn ? t('settings.biometric.on') : t('settings.biometric.off')}`} secondary onPress={() => p.chooseBiometric(!p.biometricOn)} />
        ) : <Body muted>{t('settings.biometric.unavailable')}</Body>}
        <Body>{t('settings.session.server', { host: p.host })}</Body>
        <Body muted>{t('settings.session.lock', { minutes: p.policy.inactivityLockMinutes })}</Body>
      </Card>
      <Card title={t('settings.devices')}>
        {phones === null ? <ActivityIndicator accessibilityLabel={t('sync.syncing')} /> : phones.length === 0 ? <Body muted>{t('settings.devices.none')}</Body> : phones.map((ph) => (
          <View key={ph.id} style={styles.list}>
            <Body>{ph.current ? `${ph.label ?? ph.model ?? ''} (${t('settings.devices.this')})` : (ph.label ?? ph.model ?? '')}</Body>
            {!ph.current ? <Button label={t('settings.devices.signout')} secondary onPress={() => void signOutPhone(ph.id)} /> : null}
          </View>
        ))}
        {phoneError ? <Body>{t('settings.devices.failed')}</Body> : null}
      </Card>
      <Card title={t('settings.privacy')}>
        <Body>{t('settings.privacy.text')}</Body>
        {p.helpUrl ? <Button label={t('settings.help')} secondary onPress={() => p.openUrl(p.helpUrl as string)} /> : null}
      </Card>
      <Card title={t('settings.version', { version: p.appVersion })}>
        <Body muted>{p.policy.update === 'prompt' ? t('settings.update.prompt') : t('settings.update.none')}</Body>
      </Card>
      <Button label={t('settings.matrix')} secondary onPress={p.openMatrix} />
      <Button label={t('settings.sync')} secondary onPress={p.openSync} />
      {!p.managed ? <Button label={t('settings.change_host')} secondary onPress={p.changeHost} /> : null}
      <Button label={t('settings.sign_out')} secondary danger onPress={() => void signOut()} />
    </Page>
  );
}

const styles = StyleSheet.create({
  statusBar: { minHeight: touchTarget, flexDirection: 'row', alignItems: 'center', gap: theme.scale.space2, paddingHorizontal: theme.scale.space4 },
  statusMark: { fontSize: theme.scale.fontSizeLg, fontWeight: 'bold' },
  statusText: { fontSize: theme.scale.fontSizeSm, flexShrink: 1 },
  list: { gap: theme.scale.space2 },
  input: { minHeight: touchTarget, borderWidth: theme.scale.borderWidth, borderRadius: theme.scale.radiusControl, paddingHorizontal: theme.scale.space2, fontSize: theme.scale.fontSizeMd },
});
