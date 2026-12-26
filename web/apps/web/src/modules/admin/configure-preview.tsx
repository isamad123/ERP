// Any screen in a chosen language and direction (S1.74d2; FR-ADM-LOC-06): chosen on the Languages screen, seen on every screen of this
// tab until it is ended. The banner speaks the person's own language, since the previewed one may be one they do not read.
import { useState } from 'react';
import { useText } from '@erp/i18n';
import { Button, SelectField } from '@erp/ui';
import { useDisplay } from '../../app/display-context';
import { useShell } from '../../shell/context';
import './configure-changes-messages';

export type Direction = 'auto' | 'ltr' | 'rtl';

/** The direction a preview is drawn in: the chosen one, or the language's own. */
export const directionFor = (language: string, chosen: Direction): 'ltr' | 'rtl' => (chosen === 'auto' ? (language === 'ur' ? 'rtl' : 'ltr') : chosen);

export function DirectionField({ value, onChange }: { value: Direction; onChange: (direction: Direction) => void }) {
  const { t } = useText();
  return <SelectField label={t('preview.direction')} value={value} onChange={(v) => onChange(v as Direction)} options={(['auto', 'ltr', 'rtl'] as const).map((id) => ({ id, label: t(`preview.direction.${id}`) }))} />;
}

export function LanguageField({ value, languages, onChange }: { value: string; languages: readonly string[]; onChange: (language: 'en' | 'ur') => void }) {
  const { t } = useText();
  return <SelectField label={t('preview.language')} value={value} onChange={(v) => onChange(v === 'ur' ? 'ur' : 'en')} options={(['en', 'ur'] as const).filter((id) => languages.includes(id)).map((id) => ({ id, label: t(`preview.lang.${id}`) }))} />;
}

export default function PreviewTab() {
  const { t } = useText();
  const { me } = useShell();
  const { display, preview, setPreview } = useDisplay();
  const enabled = me.languages?.enabled ?? ['en', 'ur'];
  const [language, setLanguage] = useState<'en' | 'ur'>(enabled.includes('ur') && display.language === 'en' ? 'ur' : 'en');
  const [direction, setDirection] = useState<Direction>('auto');
  return (
    <section className="erp-stack" aria-labelledby="lang-preview">
      <h2 id="lang-preview" className="erp-h3">{t('preview.title')}</h2>
      <p>{t('preview.body')}</p>
      <LanguageField value={language} languages={enabled} onChange={setLanguage} />
      <DirectionField value={direction} onChange={setDirection} />
      <div className="erp-row erp-wrap">
        <Button variant="primary" onPress={() => setPreview({ language, direction: directionFor(language, direction) })}>{t('preview.start')}</Button>
        {preview && <Button variant="secondary" onPress={() => setPreview(null)}>{t('preview.end')}</Button>}
      </div>
    </section>
  );
}
