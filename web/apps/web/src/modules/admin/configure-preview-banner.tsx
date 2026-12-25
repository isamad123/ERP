// The banner over every screen during a preview (S1.74d2; FR-ADM-LOC-06), in the person's own language whatever is previewed.
import en from '@erp/i18n/messages/configure-changes.en.json';
import ur from '@erp/i18n/messages/configure-changes.ur.json';
import { Button } from '@erp/ui';
import { useDisplay } from '../../app/display-context';

export default function PreviewBanner() {
  const { ownLanguage, preview, setPreview } = useDisplay();
  if (!preview) return null;
  const texts = ownLanguage === 'ur' ? ur : en;
  return (
    <div className="erp-env-banner" data-env="uat" role="region" aria-label={texts['preview.tab']} lang={ownLanguage} dir={ownLanguage === 'ur' ? 'rtl' : 'ltr'}>
      <strong>{texts['preview.banner'].replace('{language}', texts[`preview.lang.${preview.language}`]).replace('{direction}', texts[`preview.direction.${preview.direction}`])}</strong>
      <Button variant="secondary" onPress={() => setPreview(null)}>{texts['preview.end']}</Button>
    </div>
  );
}
