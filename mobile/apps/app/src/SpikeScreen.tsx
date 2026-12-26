// Throwaway screen set of the stack spike (S1.65a item 1): it proves the four capabilities of MD-01 on a phone and shows the time to the first
// screen. Since S1.65b it opens from the setup screen's "Technology check" (the device workflow taps it); since S1.76b it is only in a package built with
// ERP_TECHNOLOGY_CHECK=1 (scripts/features.mjs), so a released app does not hold it (R-2310).
import { useCallback, useState } from 'react';
import { Pressable, ScrollView, StyleSheet, Text, View } from 'react-native';
import * as BackgroundTask from 'expo-background-task';
import { CameraView, useCameraPermissions } from 'expo-camera';
import * as Crypto from 'expo-crypto';
import * as SecureStore from 'expo-secure-store';
import * as SQLite from 'expo-sqlite';
import { translate } from '@erp/mobile-i18n';
import type { Language, MessageKey } from '@erp/mobile-i18n';
import { theme } from '@erp/mobile-theme';
import { SPIKE_TASK, defineSpikeTask } from './spike-task';
import { backgroundProbe, cameraProbe, databaseProbe, secureStoreProbe } from './probes';
import type { ProbeResult } from './probes';

const colours = theme.colours.light;
const language: Language = 'en';
const t = (key: MessageKey, values?: Record<string, string | number>) => translate(language, key, values);
const hex = (bytes: Uint8Array) => Array.from(bytes, (b) => b.toString(16).padStart(2, '0')).join('');

type Row = 'database' | 'secure' | 'camera' | 'background';
const okKey: Record<Row, MessageKey> = { database: 'spike.database.ok', secure: 'spike.secure.ok', camera: 'spike.camera.ok', background: 'spike.background.ok' };
const failKey: Record<Row, MessageKey> = { database: 'spike.database.failed', secure: 'spike.secure.failed', camera: 'spike.camera.denied', background: 'spike.background.failed' };
const titleKey: Record<Row, MessageKey> = { database: 'spike.database.title', secure: 'spike.secure.title', camera: 'spike.camera.title', background: 'spike.background.title' };

export function SpikeScreen({ onClose }: { onClose?: () => void }) {
  const [results, setResults] = useState<Partial<Record<Row, ProbeResult>>>({});
  const [running, setRunning] = useState(false);
  const [permission, requestPermission] = useCameraPermissions();

  const run = useCallback(async () => {
    setRunning(true);
    defineSpikeTask();
    const guard = async (probe: () => Promise<ProbeResult>): Promise<ProbeResult> => {
      try {
        return await probe();
      } catch (error) {
        return { ok: false, reason: error instanceof Error ? error.name : 'error' };
      }
    };
    const key = hex(Crypto.getRandomBytes(32));
    const wrong = hex(Crypto.getRandomBytes(32));
    const next: Partial<Record<Row, ProbeResult>> = {};
    next.database = await guard(() => databaseProbe(async (name) => (await SQLite.openDatabaseAsync(name)) as never, 'spike.db', key, wrong));
    next.secure = await guard(() => secureStoreProbe(SecureStore, hex(Crypto.getRandomBytes(16))));
    next.camera = await guard(() => cameraProbe({ requestPermissionAsync: async () => ({ granted: (await requestPermission()).granted }) }));
    next.background = await guard(() => backgroundProbe({ registerTaskAsync: (name, options) => BackgroundTask.registerTaskAsync(name, options), getStatusAsync: async () => (await BackgroundTask.getStatusAsync()) as number, available: BackgroundTask.BackgroundTaskStatus.Available }, SPIKE_TASK));
    setResults(next);
    setRunning(false);
  }, [requestPermission]);

  return (
    <ScrollView contentContainerStyle={styles.page}>
      <Text accessibilityRole="header" style={styles.title}>{t('spike.title')}</Text>
      <Text style={styles.body}>{t('spike.intro')}</Text>
      <Pressable accessibilityRole="button" accessibilityLabel={t('spike.run')} onPress={run} disabled={running} style={styles.button}>
        <Text style={styles.buttonText}>{running ? t('spike.running') : t('spike.run')}</Text>
      </Pressable>
      {(Object.keys(titleKey) as Row[]).map((row) => {
        const result = results[row];
        return (
          <View key={row} style={styles.card}>
            <Text accessibilityRole="header" style={styles.cardTitle}>{t(titleKey[row])}</Text>
            <Text style={styles.body}>{result ? (result.ok ? t(okKey[row]) : t(failKey[row], { reason: result.reason ?? '' })) : t('common.pending')}</Text>
          </View>
        );
      })}
      {permission?.granted ? <CameraView style={styles.camera} facing="back" /> : null}
      {onClose ? (
        <Pressable accessibilityRole="button" accessibilityLabel={t('spike.close')} onPress={onClose} style={styles.button}>
          <Text style={styles.buttonText}>{t('spike.close')}</Text>
        </Pressable>
      ) : null}
    </ScrollView>
  );
}

const styles = StyleSheet.create({
  page: { padding: theme.scale.space4, gap: theme.scale.space3, backgroundColor: colours.colorBg },
  title: { fontSize: theme.scale.fontSize2xl, color: colours.colorText },
  body: { fontSize: theme.scale.fontSizeLg, color: colours.colorText },
  button: { padding: theme.scale.space3, borderRadius: theme.scale.radiusControl, backgroundColor: colours.colorPrimary, minHeight: theme.scale.space7 },
  buttonText: { color: colours.colorOnPrimary, fontSize: theme.scale.fontSizeLg },
  card: { padding: theme.scale.space3, borderRadius: theme.scale.radiusCard, backgroundColor: colours.colorSurface, gap: theme.scale.space2 },
  cardTitle: { fontSize: theme.scale.fontSizeXl, color: colours.colorText },
  camera: { height: theme.scale.space8 * 3 },
});
