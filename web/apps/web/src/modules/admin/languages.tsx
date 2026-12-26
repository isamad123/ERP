// The Languages screen (slice S1.19a Build item 1; FR-ADM-LOC-01): the customer's enabled, default and fallback languages and the
// completeness of each language per kind of text and per module. The figures come from the build's completeness report (the same
// check that fails the build on a gap); the settings themselves are changed in the settings centre, whose guard keeps default
// and fallback among the enabled languages.
import { lazy, Suspense, useMemo, useState } from 'react';
import { Banner, Button, EmptyState, Link, PageHeader, ScrollRegion, Skeleton, StatusChip, Tabs } from '@erp/ui';
import { useDocumentTitle } from '@erp/engine';
import { formatInteger, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { useShell } from '../../shell/context';
import report from '../../../../../packages/i18n/src/generated/completeness.json';
import './languages-messages';

// The customer's own wording (S1.19c) is its own chunk: it loads only when the tab opens, so the shell and this screen keep their size.
const LanguageTexts = lazy(() => import('./language-texts'));
const PreviewTab = lazy(() => import('./configure-preview'));

interface Row { kind: string; module: string; total: number; ur: number }
const KINDS = ['web', 'server', 'labels', 'notifications', 'documents', 'configuration'] as const;

/** Whole percent, rounded down, so a language is never shown as 100 before it is. */
export const percent = (done: number, total: number): number => (total === 0 ? 100 : Math.floor((done * 100) / total));

export function sum(rows: Row[]): { total: number; ur: number } {
  return rows.reduce((a, r) => ({ total: a.total + r.total, ur: a.ur + r.ur }), { total: 0, ur: 0 });
}

export default function LanguagesScreen() {
  const { t } = useText();
  const { can, me } = useShell();
  useDocumentTitle(t('lang.title'));
  const allowed = can('cfg.setting_values.read');
  const [tab, setTab] = useState('completeness');
  const rows = useMemo<Row[]>(() => (report as { catalogues: Row[] }).catalogues ?? [], []);
  const enabled = me.languages?.enabled ?? ['en', 'ur'];
  const name = (code: string) => t(`lang.${code === 'ur' ? 'ur' : 'en'}` as MessageKey);
  return (
    <div className="erp-page">
      <PageHeader title={t('lang.title')} description={t('lang.description')} />
      {!allowed ? <Banner tone="danger">{t('lang.denied')}</Banner> : (
        <Tabs label={t('lang.tabs')} selectedKey={tab} onSelectionChange={setTab} tabs={[
          { id: 'completeness', title: t('lang.tab.completeness'), content: <div className="erp-stack">
          <section className="erp-stack" aria-labelledby="lang-settings">
            <h2 id="lang-settings" className="erp-h3">{t('lang.settings')}</h2>
            <dl className="erp-facts">
              <dt>{t('lang.enabled')}</dt><dd>{enabled.map(name).join(', ')}</dd>
              <dt>{t('lang.default')}</dt><dd>{name(me.languages?.default ?? 'en')}</dd>
              <dt>{t('lang.fallback')}</dt><dd>{name(me.languages?.fallback ?? 'en')}</dd>
            </dl>
            <p className="erp-small erp-muted">{t('lang.week')}</p>
            <div><Link href="/settings"><Button variant="secondary">{t('lang.change')}</Button></Link></div>
          </section>
          {rows.length === 0 ? <EmptyState title={t('lang.empty')} /> : (
            <section className="erp-stack" aria-labelledby="lang-complete">
              <h2 id="lang-complete" className="erp-h3">{t('lang.completeness')}</h2>
              <p className="erp-small erp-muted">{t('lang.completeness.note')}</p>
              <Table title={t('lang.byKind')} first={t('lang.col.kind')}
                lines={[...KINDS.map((k) => ({ id: k, label: t(`lang.kind.${k}` as MessageKey), ...sum(rows.filter((r) => r.kind === k)) })).filter((l) => l.total > 0),
                  { id: 'all', label: t('lang.total'), ...sum(rows) }]} />
              <Table title={t('lang.byModule')} first={t('lang.col.module')}
                lines={[...new Set(rows.map((r) => r.module))].sort().map((m) => ({ id: m, label: m, ...sum(rows.filter((r) => r.module === m)) }))} />
              <p className="erp-small erp-muted">{t('lang.review')}</p>
            </section>
          )}
          </div> },
          ...(can('cfg.text_overrides.read') ? [{ id: 'texts', title: t('lang.tab.texts'), content: <Suspense fallback={<Skeleton lines={4} />}><LanguageTexts /></Suspense> }] : []),
          { id: 'preview', title: t('lang.tab.preview'), content: <Suspense fallback={<Skeleton lines={4} />}><PreviewTab /></Suspense> },
        ]} />
      )}
    </div>
  );
}

function Table({ title, first, lines }: { title: string; first: string; lines: Array<{ id: string; label: string; total: number; ur: number }> }) {
  const { t } = useText();
  const { numbers } = useLocaleSettings();
  const int = (n: number) => formatInteger(n, numbers);
  return (
    <div className="erp-stack">
      <h3 className="erp-h4">{title}</h3>
      <ScrollRegion className="erp-table-scroll" label={title}>
      <table className="erp-table erp-table-stack">
        <caption className="erp-visually-hidden">{title}</caption>
        <thead><tr>
          <th scope="col">{first}</th><th scope="col">{t('lang.col.english')}</th><th scope="col">{t('lang.col.urdu')}</th>
          <th scope="col">{t('lang.col.complete')}</th><th scope="col">{t('lang.col.status')}</th>
        </tr></thead>
        <tbody>
          {lines.map((l) => {
            const p = percent(l.ur, l.total);
            return (
              <tr key={l.id}>
                <th scope="row"><bdi>{l.label}</bdi></th>
                <td>{t('lang.of', { done: int(l.total), total: int(l.total) })}</td>
                <td>{t('lang.of', { done: int(l.ur), total: int(l.total) })}</td>
                <td>{t('lang.percent', { value: int(p) })}</td>
                <td><StatusChip status={p === 100 ? 'active' : 'pending'} label={t(p === 100 ? 'lang.status.complete' : 'lang.status.gaps')} /></td>
              </tr>
            );
          })}
        </tbody>
      </table>
      </ScrollRegion>
    </div>
  );
}
