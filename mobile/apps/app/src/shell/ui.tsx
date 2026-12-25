// Building blocks of the shell screens (S1.65c items 14, 15; MUX-05, MUX-06, MUX-07, MUX-08). Tokens only, logical properties only (start/end), every control has an accessible name,
// the touch target is at least the design system's, text scales with the person's font size, and status is always text plus a mark, never colour alone.
import { createContext, useContext, useMemo } from 'react';
import type { ReactNode } from 'react';
import { Pressable, ScrollView, StyleSheet, Text as NativeText, TextInput as NativeTextInput, View } from 'react-native';
import type { TextInputProps, TextProps } from 'react-native';
import { isRtl, translate } from '@erp/mobile-i18n';
import type { Language, MessageKey } from '@erp/mobile-i18n';
import { theme } from '@erp/mobile-theme';
import type { ThemeName } from '@erp/mobile-theme';

export type Translate = (key: MessageKey, values?: Record<string, string | number>) => string;

export interface Look {
  language: Language;
  themeName: ThemeName;
  /** The company's colour when it passed the contrast check (branding), else null. */
  primary: string | null;
  t: Translate;
  rtl: boolean;
}

const LookContext = createContext<Look | null>(null);

export function LookProvider({ language, themeName, primary, children }: { language: Language; themeName: ThemeName; primary: string | null; children: ReactNode }) {
  const look = useMemo<Look>(() => ({ language, themeName, primary, t: (key, values) => translate(language, key, values), rtl: isRtl(language) }), [language, themeName, primary]);
  // Right-to-left mirrors every start/end style and row of the subtree through the layout engine's direction; no restart is needed when the language changes (MUX-07, MUX-08).
  return (
    <LookContext.Provider value={look}>
      <View style={[styles.flex, { direction: look.rtl ? 'rtl' : 'ltr' }]}>{children}</View>
    </LookContext.Provider>
  );
}

export function useLook(): Look {
  const look = useContext(LookContext);
  if (!look) throw new Error('LookProvider is missing');
  return look;
}

export const colours = (name: ThemeName) => theme.colours[name];
export const touchTarget = theme.density.comfortable.touchTarget;

// S1.79d: the faces bundled with the app (app.json, expo-font). Inter for English and numbers, Naskh for Urdu; Nastaliq only for the large sign-in heading.
export const FACE = { en: 'Inter', ur: 'NotoNaskhArabic', nastaliq: 'NotoNastaliqUrdu' } as const;

/** Every text of the app: the face follows the language; a screen's own style still wins. */
export function Text({ style, ...props }: TextProps) {
  const { language } = useLook();
  return <NativeText {...props} style={[{ fontFamily: FACE[language] }, style]} />;
}

/** Every entry box of the app: the colours and the face of the theme, so no screen is left with the platform's own in dark or high contrast. */
export function TextInput({ style, ...props }: TextInputProps) {
  const { language, themeName } = useLook();
  const c = colours(themeName);
  return <NativeTextInput placeholderTextColor={c.colorTextMuted} {...props} style={[{ fontFamily: FACE[language], color: c.colorText, borderColor: c.colorBorder, backgroundColor: c.colorSurfaceRaised }, style]} />;
}

export function Page({ title, children, footer }: { title?: string; children: ReactNode; footer?: ReactNode }) {
  const { themeName } = useLook();
  const c = colours(themeName);
  return (
    <View style={[styles.flex, { backgroundColor: c.colorBg }]}>
      <ScrollView contentContainerStyle={styles.page} keyboardShouldPersistTaps="handled">
        {title ? <Text accessibilityRole="header" style={[styles.title, { color: c.colorText }]}>{title}</Text> : null}
        {children}
      </ScrollView>
      {footer}
    </View>
  );
}

export function Card({ title, children, label }: { title: string; children: ReactNode; label?: string }) {
  const { themeName } = useLook();
  const c = colours(themeName);
  return (
    <View accessible accessibilityLabel={label ?? title} style={[styles.card, { backgroundColor: c.colorSurfaceRaised, borderColor: c.colorBorderSubtle }]}>
      <Text accessibilityRole="header" style={[styles.cardTitle, { color: c.colorText }]}>{title}</Text>
      {children}
    </View>
  );
}

export function Body({ children, muted }: { children: ReactNode; muted?: boolean }) {
  const { themeName } = useLook();
  const c = colours(themeName);
  return <Text style={[styles.body, { color: muted ? c.colorTextMuted : c.colorText }]}>{children}</Text>;
}

/**
 * The buttons of the design: blue for the action, outlined for the others, red solid only for the final step of a reject or delete (`danger` without `secondary`),
 * red outline for the step that leads to it. `onHeader` is for the navy top bar.
 */
export function Button({ label, onPress, secondary, busy, danger, onHeader, role, selected }: { label: string; onPress: () => void; secondary?: boolean; busy?: boolean; danger?: boolean; onHeader?: boolean; role?: 'button' | 'tab'; selected?: boolean }) {
  const { themeName, primary } = useLook();
  const c = colours(themeName);
  const look = onHeader ? { fill: c.colorHeaderRaised, edge: c.colorOnHeaderMuted, ink: c.colorOnHeader }
    : danger ? (secondary ? { fill: c.colorSurfaceRaised, edge: c.colorDanger, ink: c.colorDanger } : { fill: c.colorDangerSolid, edge: c.colorDangerSolid, ink: c.colorOnDangerSolid })
      : secondary ? { fill: c.colorSurfaceRaised, edge: c.colorBorder, ink: c.colorText }
        : { fill: primary ?? c.colorPrimary, edge: primary ?? c.colorPrimary, ink: c.colorOnPrimary };
  return (
    <Pressable
      accessibilityRole={role ?? 'button'}
      accessibilityLabel={label}
      accessibilityState={{ busy: busy === true, disabled: busy === true, ...(role === 'tab' ? { selected: selected === true } : {}) }}
      disabled={busy}
      onPress={onPress}
      style={[styles.button, { backgroundColor: look.fill, borderColor: look.edge }]}
    >
      <Text style={[styles.buttonText, { color: look.ink }]}>{label}</Text>
    </Pressable>
  );
}

/** Keeps the refusing button well away from the approving one: it goes to the far end of its row, or to a line of its own on a narrow screen. */
export function Apart({ children }: { children: ReactNode }) {
  return <View style={styles.apart}>{children}</View>;
}

/** A status chip: a mark and the word together, so it never depends on colour alone (MUX-05). */
export function Chip({ label, tone }: { label: string; tone: 'ok' | 'wait' | 'bad' | 'info' }) {
  const { themeName } = useLook();
  const c = colours(themeName);
  const palette = { ok: [c.colorSuccessSubtle, c.colorSuccess, '✓'], wait: [c.colorWarningSubtle, c.colorWarning, '…'], bad: [c.colorDangerSubtle, c.colorDanger, '!'], info: [c.colorInfoSubtle, c.colorInfo, 'i'] }[tone];
  return (
    <View accessible accessibilityLabel={label} style={[styles.chip, { backgroundColor: palette[0] }]}>
      <Text importantForAccessibility="no" style={[styles.chipMark, { color: palette[1] }]}>{palette[2]}</Text>
      <Text style={[styles.chipText, { color: palette[1] }]}>{label}</Text>
    </View>
  );
}

export function Row({ children }: { children: ReactNode }) {
  return <View style={styles.row}>{children}</View>;
}

export const styles = StyleSheet.create({
  flex: { flex: 1 },
  page: { padding: theme.scale.space4, gap: theme.scale.space3, flexGrow: 1 },
  title: { fontSize: theme.scale.fontSize2xl, fontWeight: 'bold' },
  card: { padding: theme.scale.space4, gap: theme.scale.space2, borderWidth: theme.scale.borderWidth, borderRadius: theme.scale.radiusDialog },
  cardTitle: { fontSize: theme.scale.fontSizeLg, fontWeight: 'bold' },
  body: { fontSize: theme.scale.fontSizeMd },
  button: { minHeight: touchTarget, paddingHorizontal: theme.scale.space4, justifyContent: 'center', alignItems: 'center', borderWidth: theme.scale.borderWidth, borderRadius: theme.scale.radiusControl },
  buttonText: { fontSize: theme.scale.fontSizeLg, fontWeight: '600' },
  apart: { marginStart: 'auto', paddingStart: theme.scale.space5 },
  chip: { flexDirection: 'row', alignItems: 'center', gap: theme.scale.space1, paddingHorizontal: theme.scale.space2, paddingVertical: theme.scale.space1, borderRadius: theme.scale.radiusPill, alignSelf: 'flex-start' },
  chipMark: { fontSize: theme.scale.fontSizeSm, fontWeight: 'bold' },
  chipText: { fontSize: theme.scale.fontSizeSm },
  row: { flexDirection: 'row', alignItems: 'center', gap: theme.scale.space2, flexWrap: 'wrap' },
});
