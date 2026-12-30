// What the profile screens share (slices S1.68c, G4): the loading states, the plain words of a refusal, the look of an input and the measures.
import { useEffect, useState } from 'react';
import { StyleSheet } from 'react-native';
import { profileReasonCode } from '@erp/mobile-api-client';
import type { Language } from '@erp/mobile-i18n';
import { theme } from '@erp/mobile-theme';
import { Body, Button, Card, colours, useLook } from '../shell/ui';
import type { Translate } from '../shell/ui';
import type { Loaded } from '../leave/controller';
import { textOf } from '../leave/screens';

export const textFor = textOf;

export const nameOf = (name: Record<string, string>, language: Language, fallback: string) => name[language] ?? name.en ?? Object.values(name)[0] ?? fallback;

export function useLoaded<T>(load: () => Promise<Loaded<T>>, deps: readonly unknown[]): { state: Loaded<T> | null; reload: () => void } {
  const [state, setState] = useState<Loaded<T> | null>(null);
  const [tick, setTick] = useState(0);
  useEffect(() => {
    let live = true;
    setState(null);
    void load().then((v) => { if (live) setState(v); });
    return () => { live = false; };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [...deps, tick]);
  return { state, reload: () => setTick((n) => n + 1) };
}

export const reasonText = (t: Translate, code: string | null) => textFor(t, `pf.reason.${profileReasonCode(code)}`, 'pf.reason.generic');

export function LoadState({ state, onRetry }: { state: Loaded<unknown> | null; onRetry: () => void }) {
  const { t } = useLook();
  if (state === null) return <Body muted>{t('pf.loading')}</Body>;
  if (state.kind === 'offline') {
    return (
      <Card title={t('pf.tab.overview')}>
        <Body muted>{t('pf.needs_connection')}</Body>
        <Button label={t('pf.retry')} secondary onPress={onRetry} />
      </Card>
    );
  }
  if (state.kind === 'error') return <Body>{reasonText(t, state.code)}</Body>;
  return null;
}

export function useInput() {
  const { themeName } = useLook();
  const c = colours(themeName);
  return [styles.input, { borderColor: c.colorBorder, color: c.colorText }];
}

export const styles = StyleSheet.create({
  gap: { gap: theme.scale.space3 },
  row: { flexDirection: 'row', alignItems: 'center', gap: theme.scale.space2, flexWrap: 'wrap' },
  listRow: { gap: theme.scale.space1, paddingVertical: theme.scale.space1 },
  input: { borderWidth: theme.scale.borderWidth, borderRadius: theme.scale.radiusControl, padding: theme.scale.space3, fontSize: theme.scale.fontSizeMd },
  bad: { borderWidth: theme.scale.focusWidth },
  photo: { width: theme.scale.space8 * 2.5, height: theme.scale.space8 * 2.5, borderRadius: theme.scale.radiusControl },
});
