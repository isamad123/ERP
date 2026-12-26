// Help for administrators and the first tour (slice S1.74d2, FR-ADM-UXA-07, R-2084): one searchable page of short answers, each with the page it speaks of, in English and Urdu; the tour is seven of them in the
// order a new administrator needs. Search in either language finds the answer in both.
import { useState } from 'react';
import { useDocumentTitle } from '@erp/engine';
import { Button, Dialog, EmptyState, Link, PageHeader, TextField } from '@erp/ui';
import { useText, webMessages, type MessageKey } from '@erp/i18n';
import './admin-help-messages';
import './configure.css';

/** Every answer and its page, in the order they are shown. */
export const HELP = {
  start: '/setup',
  org: '/organization/companies',
  users: '/admin/users',
  roles: '/admin/roles',
  second: '/approvals',
  settings: '/settings',
  compare: '/settings?compare=1',
  routes: '/settings/approval-routes',
  texts: '/settings/document-templates',
  fields: '/settings/custom-fields',
  imports: '/admin/imports',
  jobs: '/admin/jobs',
  audit: '/admin/audit',
  locked: '/admin/users',
} as const;
export type Topic = keyof typeof HELP;
export const TOPICS = Object.keys(HELP) as Topic[];
const TOUR: readonly Topic[] = ['start', 'org', 'roles', 'users', 'settings', 'second', 'jobs'];

/** The answers that hold every word, in English or in Urdu. */
export function findHelp(text: string): Topic[] {
  const words = text.trim().toLowerCase().split(/\s+/).filter(Boolean);
  return TOPICS.filter((topic) => {
    const all = (['en', 'ur'] as const).map((l) => { const m = webMessages(l); return `${m[`adh.${topic}.title`]} ${m[`adh.${topic}.body`]}`; }).join(' ').toLowerCase();
    return words.every((w) => all.includes(w));
  });
}

export default function AdminHelpScreen() {
  const { t } = useText();
  useDocumentTitle(t('adh.title'));
  const [search, setSearch] = useState('');
  const [tour, setTour] = useState(false);
  const found = findHelp(search);
  return (
    <div className="erp-page">
      <PageHeader title={t('adh.title')} description={t('adh.description')} actions={<Button variant="primary" onPress={() => setTour(true)}>{t('adh.tour')}</Button>} />
      <div role="search"><TextField label={t('adh.search')} value={search} onChange={setSearch} /></div>
      {found.length === 0 ? <EmptyState title={t('adh.none')} /> : found.map((topic) => (
        <section key={topic} className="erp-card erp-config-card" id={topic} aria-labelledby={`adh-${topic}`}>
          <h2 id={`adh-${topic}`} className="erp-h3">{t(`adh.${topic}.title`)}</h2>
          <p>{t(`adh.${topic}.body`)}</p>
          <div><Link href={HELP[topic]} aria-label={`${t('adh.open')}: ${t(`adh.${topic}.title`)}`}>{t('adh.open')}</Link></div>
        </section>
      ))}
      {tour && <Tour onClose={() => setTour(false)} />}
    </div>
  );
}

function Tour({ onClose }: { onClose: () => void }) {
  const { t } = useText();
  const [step, setStep] = useState(0);
  const topic = TOUR[step] ?? 'start';
  const last = step === TOUR.length - 1;
  return (
    <Dialog title={t('adh.tour')} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={() => (
        <>
          {step > 0 && <Button variant="secondary" onPress={() => setStep(step - 1)}>{t('adh.tour.back')}</Button>}
          <Button variant="primary" onPress={() => { if (last) onClose(); else setStep(step + 1); }}>{t(last ? 'adh.tour.end' : 'adh.tour.next')}</Button>
        </>
      )}>
      <div className="erp-stack" aria-live="polite">
        {step === 0 && <p>{t('adh.tour.intro')}</p>}
        <p className="erp-small erp-muted">{t('adh.tour.step', { step: step + 1, count: TOUR.length })}</p>
        <h3 className="erp-h3">{t(`adh.${topic}.title` as MessageKey)}</h3>
        <p>{t(`adh.${topic}.body` as MessageKey)}</p>
        <div><Link href={HELP[topic]} onPress={onClose}>{t('adh.open')}</Link></div>
      </div>
    </Dialog>
  );
}
