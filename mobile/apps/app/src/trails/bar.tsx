// The app's own sign that a trail is recorded (slice S1.81e, R-2263): a bar on every screen while a session is open on this phone, also while it is paused or cannot record, and when the company
// waits for the person's answer. The standing notification says the same outside the app.
import { useEffect, useState } from 'react';
import { Pressable, StyleSheet } from 'react-native';
import type { MessageKey } from '@erp/mobile-i18n';
import { theme } from '@erp/mobile-theme';
import { colours, touchTarget, useLook, Text } from '../shell/ui';
import type { TrailMood, TrailsController } from './controller';

export function useTrail(controller: TrailsController): TrailMood {
  const [, setTick] = useState(0);
  useEffect(() => controller.subscribe(() => setTick((n) => n + 1)), [controller]);
  return controller.mood;
}

export function TrailBar({ controller, onOpen }: { controller: TrailsController; onOpen: () => void }) {
  const { t, themeName } = useLook();
  const c = colours(themeName);
  const mood = useTrail(controller);
  if (mood === 'none') return null;
  const text = t(`tr.bar.${mood}` as MessageKey);
  return (
    <Pressable accessibilityRole="button" accessibilityLabel={text} onPress={onOpen} style={[styles.bar, { backgroundColor: mood === 'on' ? c.colorInfoSubtle : c.colorWarningSubtle }]}>
      <Text style={{ color: c.colorText }}>{`${mood === 'on' ? '●' : mood === 'ask' ? '?' : '‖'} ${text}`}</Text>
    </Pressable>
  );
}

const styles = StyleSheet.create({ bar: { minHeight: touchTarget, justifyContent: 'center', paddingHorizontal: theme.scale.space4 } });
