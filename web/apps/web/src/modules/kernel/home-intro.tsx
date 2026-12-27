// The welcome text and quick links of a role's home set-up (slice S1.91, R-2743, R-2744). The text is drawn as text, never as HTML; a link shows only
// when its screen is one the person may open (the menu of the server and their permissions decide), and the screen still checks for itself.
import { Link } from '@erp/ui';
import { registerMessages, useLocaleSettings, useText } from '@erp/i18n';
import en from '@erp/i18n/messages/homeSetup.en.json';
import ur from '@erp/i18n/messages/homeSetup.ur.json';
import type { HomeWelcome } from '../../api/home';
import { decide, hrefOf } from '../../navigation/screens';
import { useShell } from '../../shell/context';
import { useServedScreens } from '../../shell/screens-query';

registerMessages({ en, ur });

export default function HomeIntro({ welcome, links }: { welcome: HomeWelcome | null; links: readonly string[] }) {
  const { t } = useText();
  const { locale } = useLocaleSettings();
  const { facts } = useShell();
  const served = useServedScreens(links.length > 0);
  const text = welcome ? (locale === 'ur' ? welcome.ur : welcome.en) : '';
  const screens = links.map((id) => served.data?.find((s) => s.id === id)).filter((s): s is NonNullable<typeof s> => s !== undefined && decide(s, facts) === 'show');
  if (!text && screens.length === 0) return null;
  return (
    <section className="erp-stack" aria-label={t('home.intro.label')}>
      {text && <p className="erp-home-welcome" dir="auto">{text}</p>}
      {screens.length > 0 && (
        <nav className="erp-row erp-wrap" aria-label={t('home.links')}>
          {screens.map((s) => <Link key={s.id} href={hrefOf(s)}>{t(s.labelKey)}</Link>)}
        </nav>
      )}
    </section>
  );
}
