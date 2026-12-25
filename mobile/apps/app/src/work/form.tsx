// One question of a company form rendered natively (S1.71b's review form, shared since S1.71c with the exit form): the server's block with its label, help and control. A missing mandatory
// answer is said in words beside the question.
import { View } from 'react-native';
import type { ReviewAnswerValue, ReviewBlock } from '@erp/mobile-api-client';
import { formatNumber } from '@erp/mobile-i18n';
import type { Language } from '@erp/mobile-i18n';
import { Body, Button, colours, useLook, TextInput } from '../shell/ui';
import { styles } from './ui';

const pick = (name: Record<string, string>, language: Language, fallback = '') => name[language] ?? name.en ?? Object.values(name)[0] ?? fallback;

export function FormField({ block, language, value, readOnly, invalid, onChange }: { block: ReviewBlock; language: Language; value: ReviewAnswerValue | undefined; readOnly: boolean; invalid: boolean; onChange: (v: ReviewAnswerValue) => void }) {
  const { t, themeName } = useLook();
  const c = colours(themeName);
  const label = `${pick(block.label, language)}${block.mandatory ? ' *' : ''}`;
  if (block.kind === 'section') return <Body>{pick(block.label, language)}</Body>;
  const input = (multiline: boolean, numeric: boolean) => (
    <TextInput accessibilityLabel={label} value={typeof value === 'string' ? value : value === null || value === undefined ? '' : String(value)} editable={!readOnly} multiline={multiline}
      keyboardType={numeric ? 'decimal-pad' : 'default'} onChangeText={(v) => onChange(numeric ? (v.trim() === '' ? null : Number.isNaN(Number(v)) ? v : Number(v)) : v)}
      style={[styles.input, multiline ? styles.tall : null, { borderColor: invalid ? c.colorDanger : c.colorBorder, color: c.colorText }]} />
  );
  const choices = (items: { id: string; label: string }[], isOn: (id: string) => boolean, press: (id: string) => void) => (
    <View style={styles.row}>{items.map((o) => <Button key={o.id} label={o.label} secondary={!isOn(o.id)} role="tab" selected={isOn(o.id)} onPress={() => { if (!readOnly) press(o.id); }} />)}</View>
  );
  const range = block.scale;
  const scale = range ? Array.from({ length: range.max - range.min + 1 }, (_, i) => ({ id: String(range.min + i), label: formatNumber(language, range.min + i) })) : [];
  let control;
  if (block.kind === 'text') control = input(false, false);
  else if (block.kind === 'long_text') control = input(true, false);
  else if (block.kind === 'number') control = input(false, true);
  else if (block.kind === 'yes_no') control = choices([{ id: 'yes', label: t('prf.yes') }, { id: 'no', label: t('prf.no') }], (id) => (id === 'yes') === value && typeof value === 'boolean', (id) => onChange(id === 'yes'));
  else if (block.kind === 'choice') control = choices(block.options.map((o) => ({ id: o.code, label: pick(o.label, language, o.code) })), (id) => value === id, (id) => onChange(id));
  else if (block.kind === 'multi_choice') {
    const picked = Array.isArray(value) ? value : [];
    control = choices(block.options.map((o) => ({ id: o.code, label: pick(o.label, language, o.code) })), (id) => picked.includes(id), (id) => onChange(picked.includes(id) ? picked.filter((x) => x !== id) : [...picked, id]));
  } else if (block.kind === 'rating') control = choices(scale, (id) => value === Number(id), (id) => onChange(Number(id)));
  else {
    const cv = typeof value === 'object' && value !== null && !Array.isArray(value) ? value : { rating: null, comment: '' };
    control = (
      <View style={styles.gap}>
        {choices(scale, (id) => cv.rating === Number(id), (id) => onChange({ rating: Number(id), comment: cv.comment ?? '' }))}
        <TextInput accessibilityLabel={t('prf.form.comment', { name: pick(block.label, language) })} placeholder={t('prf.form.comment', { name: pick(block.label, language) })} value={cv.comment ?? ''} editable={!readOnly} multiline
          onChangeText={(v) => onChange({ rating: cv.rating ?? null, comment: v })} style={[styles.input, styles.tall, { borderColor: c.colorBorder, color: c.colorText }]} />
      </View>
    );
  }
  return (
    <View style={styles.item}>
      <Body>{label}</Body>
      {pick(block.help, language) ? <Body muted>{pick(block.help, language)}</Body> : null}
      {control}
      {invalid ? <Body>{t('prf.form.required')}</Body> : null}
    </View>
  );
}
