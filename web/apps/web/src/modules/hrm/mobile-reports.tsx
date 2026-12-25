// The mobile application reports for administrators (slice S1.69d item 19; FR-HRM-RPT-07, spec 06a section 13A.3): phones, usage, sign-in trends, synchronisation, failed synchronisation events and
// message delivery over a window of whole days. Counts only: no row names a person, an address or a token. The server decides who may open them (`hrm.reports.mobile.read`); the export is the
// export centre's, of exactly the window shown.
import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { EngineProvider, ExportButton, useDocumentTitle, type EngineApi } from '@erp/engine';
import { Button, DateField, EmptyState, ErrorPanel, PageHeader, ScrollRegion, SelectField, Skeleton } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { ApiProblem, requestJson, sendText } from '../../api/client';
import { useShell } from '../../shell/context';
import { useRefusal } from './requests-forms';
import { isDenied, useNumberText } from './live-parts';
import { dayOf } from './hr-dashboard-model';
import './mobile-reports-messages';

const exportApi: EngineApi = { send: sendText };
const CODES = ['devices', 'usage', 'sign_ins', 'sync_status', 'sync_failures', 'notifications'] as const;
const PAGE = 100;
type Row = Record<string, string | number | null>;
interface Answer { code: string; columns: string[]; from: string; to: string; items: Row[]; next: number | null; total: number; summary: Record<string, string | number> }

export default function MobileReportsScreen() {
  const { t, server } = useText();
  const { can } = useShell();
  const refusal = useRefusal();
  const text = useNumberText();
  const allowed = can('hrm.reports.mobile.read');
  const [code, setCode] = useState<(typeof CODES)[number]>('devices');
  const [from, setFrom] = useState('');
  const [to, setTo] = useState('');
  const [offset, setOffset] = useState(0);
  useDocumentTitle(t('mobRep.title'));
  const query = new URLSearchParams({ limit: String(PAGE), offset: String(offset), ...(from ? { from } : {}), ...(to ? { to } : {}) }).toString();
  const report = useQuery({ queryKey: ['hrm', 'mobile-reports', code, from, to, offset], queryFn: () => requestJson<Answer>('GET', `/api/hrm/mobile-reports/${code}?${query}`), enabled: allowed });
  if (!allowed) return <div className="erp-page"><PageHeader title={t('mobRep.title')} /><EmptyState title={t('mobRep.denied')} /></div>;
  const name = server(`reports.mob.${code}.name`) ?? code;
  const data = report.data;
  const problem = report.error instanceof ApiProblem && report.error.status === 400 ? Object.values(report.error.fieldErrors).flat().map((k) => server(k) ?? k).join(' ') : null;
  const label = (c: string) => t(`mobRep.col.${c}` as MessageKey);
  const cell = (c: string, v: string | number | null): string => (v === null ? '' : typeof v === 'number' ? text.count(v) : c === 'day' ? text.date(v) : v);
  const exportQuery = { ...(from ? { from } : {}), ...(to ? { to } : {}) };
  const set = <T,>(setter: (v: T) => void) => (v: T) => { setter(v); setOffset(0); };
  return (
    <div className="erp-page">
      <PageHeader title={t('mobRep.title')} description={t('mobRep.description')} />
      <div className="erp-stack">
        <form className="erp-row" role="search" aria-label={t('mobRep.report')} onSubmit={(e) => e.preventDefault()}>
          <SelectField label={t('mobRep.report')} options={CODES.map((c) => ({ id: c, label: server(`reports.mob.${c}.name`) ?? c }))} value={code} onChange={(v) => set(setCode)(v as (typeof CODES)[number])} />
          <DateField label={t('mobRep.from')} value={dayOf(from)} onChange={(v) => set(setFrom)(v ? v.toString() : '')} />
          <DateField label={t('mobRep.to')} value={dayOf(to)} onChange={(v) => set(setTo)(v ? v.toString() : '')} />
          {can('itg.exports.run') && data && (
            <EngineProvider api={exportApi}>
              <ExportButton source={`hrm.rpt_mob_${code}`} title={name} companyId={null} columns={data.columns.map((c) => ({ field: c, label: label(c) }))} query={exportQuery} search={null} />
            </EngineProvider>
          )}
        </form>
        <p className="erp-muted">{server(`reports.mob.${code}.description`) ?? ''}</p>
        {report.isPending && report.fetchStatus !== 'idle' && <Skeleton lines={5} />}
        {report.isError && (isDenied(report.error)
          ? <EmptyState title={t('mobRep.denied')} />
          : <ErrorPanel title={t('mobRep.loadError')} message={problem ?? refusal(report.error)} action={<Button variant="primary" onPress={() => { void report.refetch(); }}>{t('common.retry')}</Button>} />)}
        {data && Object.keys(data.summary).length > 0 && (
          <dl className="erp-hrd-summary" aria-label={t('mobRep.summary')}>
            {Object.entries(data.summary).map(([k, v]) => <div key={k} className="erp-card erp-hrd-summary-item"><dt>{t(`mobRep.sum.${k}` as MessageKey)}</dt><dd>{typeof v === 'number' ? text.count(v) : v}</dd></div>)}
          </dl>
        )}
        {data && (data.items.length === 0 ? <EmptyState title={t('mobRep.empty')}>{t('mobRep.empty.body')}</EmptyState> : (
          <>
            <ScrollRegion className="erp-hrd-scroll" label={t('mobRep.table', { name })}>
              <table className="erp-table erp-hrd-table">
                <caption className="erp-visually-hidden">{name}</caption>
                <thead><tr>{data.columns.map((c) => <th key={c} scope="col">{label(c)}</th>)}</tr></thead>
                <tbody>{data.items.map((row, i) => <tr key={i}>{data.columns.map((c) => <td key={c}><bdi>{cell(c, row[c] ?? null)}</bdi></td>)}</tr>)}</tbody>
              </table>
            </ScrollRegion>
            <div className="erp-row">
              <span className="erp-muted">{t('mobRep.page', { from: text.count(offset + 1), to: text.count(offset + data.items.length) })} · {t('mobRep.total', { count: text.count(data.total) })}</span>
              {offset > 0 && <Button variant="secondary" onPress={() => setOffset(Math.max(0, offset - PAGE))}>{t('mobRep.previous')}</Button>}
              {data.next !== null && <Button variant="secondary" onPress={() => setOffset(data.next as number)}>{t('mobRep.next')}</Button>}
            </div>
          </>
        ))}
      </div>
    </div>
  );
}
