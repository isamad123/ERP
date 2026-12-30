// What a candidate wrote about their education, experience and skills (G15, CR-245, B127; FR-HRM-REC-04), shown as they wrote it, to whoever the server gives it to.
import { useText } from '@erp/i18n';
import type { Candidate } from '../../api/recruitment';
import './recruitment-messages';

export function ProfileLines({ profile }: { profile: Candidate['profile'] | undefined }) {
  const { t } = useText();
  const parts = (['education', 'experience', 'skills'] as const).map((k) => ({ k, lines: (profile?.[k] ?? []).filter((x) => typeof x === 'string' && x.trim()) })).filter((x) => x.lines.length > 0);
  if (parts.length === 0) return null;
  return <>{parts.map(({ k, lines }) => <section key={k} aria-label={t(`car.${k}`)}><h4>{t(`car.${k}`)}</h4><ul>{lines.map((x, i) => <li key={i}><bdi>{x}</bdi></li>)}</ul></section>)}</>;
}
