// The small parts the screens of slice S1.71a share: a labelled text field and a row of choices (tabs or options), with the tokens and accessible names of the shell's own.
import { StyleSheet, View } from 'react-native';
import { theme } from '@erp/mobile-theme';
import { Button, colours, useLook, TextInput } from '../shell/ui';

export function Field({ label, value, onChange, multiline, maxLength, onSubmit, confidential }: { label: string; value: string; onChange: (v: string) => void; multiline?: boolean; maxLength?: number; onSubmit?: () => void; /** The keyboard and the phone's form filler are asked not to learn or keep what is typed (S1.71c). */ confidential?: boolean }) {
  const { themeName } = useLook();
  const c = colours(themeName);
  return (
    <TextInput accessibilityLabel={label} placeholder={label} placeholderTextColor={c.colorTextMuted} value={value} onChangeText={onChange} multiline={multiline} maxLength={maxLength} onSubmitEditing={onSubmit}
      {...(confidential ? { autoCorrect: false, spellCheck: false, autoComplete: 'off' as const, importantForAutofill: 'no' as const } : null)}
      style={[styles.input, multiline && styles.tall, { borderColor: c.colorBorder, color: c.colorText }]} />
  );
}

export function Choices<T extends string>({ value, options, onPick }: { value: T | null; options: readonly { code: T; label: string }[]; onPick: (code: T) => void }) {
  return (
    <View accessibilityRole="tablist" style={styles.row}>
      {options.map((o) => <Button key={o.code} label={o.label} secondary={value !== o.code} role="tab" selected={value === o.code} onPress={() => onPick(o.code)} />)}
    </View>
  );
}

export const styles = StyleSheet.create({
  gap: { gap: theme.scale.space3 },
  item: { gap: theme.scale.space1, paddingVertical: theme.scale.space2 },
  row: { flexDirection: 'row', alignItems: 'center', gap: theme.scale.space2, flexWrap: 'wrap' },
  input: { minHeight: theme.density.comfortable.touchTarget, borderWidth: theme.scale.borderWidth, borderRadius: theme.scale.radiusControl, paddingHorizontal: theme.scale.space3, fontSize: theme.scale.fontSizeMd },
  tall: { minHeight: theme.density.comfortable.touchTarget * 2, textAlignVertical: 'top' },
});
