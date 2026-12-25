// "Alumni" (slice S1.25b Build item 6; FR-HRM-ONB-13): people whose exit is complete, with their exit reason, whether they may be hired again, and the rehire note. HR's alone (the server answers 403 to
// anybody without the exit data permission). A row opens the separation.
import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { useNavigate } from 'react-router';
import { useDocumentTitle } from '@erp/engine';
import { Button, EmptyState, ErrorPanel, PageHeader, ScrollRegion, SelectField, Skeleton, TextField } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { separationsApi } from '../../api/separations';
import { useShell } from '../../shell/context';
import { textIn } from './checklists-model';
import { pagesOf } from './separations-model';
import { Pager, useCatalogue, useDay, useLang, useRefusal } from './separations-parts';
import './separations-messages';

const PAGE_SIZE = 25;

export default function AlumniScreen() {
  const { t } = useText();
  const { can } = useShell();
  const refusal = useRefusal();
  const navigate = useNavigate();
  const day = useDay();
  const lang = useLang();
  useDocumentTitle(t('sep.alumni.title'));
  const [kind, setKind] = useState('all');
  const [search, setSearch] = useState('');
  const [page, setPage] = useState(1);
  const allowed = can('hrm.separations.exit_data');
  const catalogue = useCatalogue(allowed);
  const list = useQuery({
    queryKey: ['hrm', 'alumni', kind, search.trim(), page],
    queryFn: ({ signal }) => separationsApi.alumni({ ...(kind !== 'all' ? { kind } : {}), ...(search.trim() ? { search: search.trim() } : {}), page, pageSize: PAGE_SIZE }, signal),
    enabled: allowed,
  });
  if (!allowed) return <div className="erp-page"><PageHeader title={t('sep.alumni.title')} /><EmptyState title={t('sep.denied')} /></div>;
  const items = list.data?.items ?? [];
  const reasonOf = (code: string | null) => (code ? textIn(catalogue.data?.exitReasons.find((r) => r.code === code)?.label, lang) || code : t('sep.reason.none'));
  const kinds = ['resignation', 'termination', 'end_of_contract', 'retirement', 'death', 'absconding', 'other'];
  return (
    <div className="erp-page">
      <PageHeader title={t('sep.alumni.title')} description={t('sep.alumni.description')} />
      <div className="erp-stack">
        <div className="erp-row erp-wrap">
          <SelectField label={t('sep.list.filter.kind')} options={[{ id: 'all', label: t('sep.list.filter.kind.all') }, ...kinds.map((k) => ({ id: k, label: t(`sep.kind.${k}` as MessageKey) }))]} value={kind} onChange={(v) => { setKind(v); setPage(1); }} />
          <TextField label={t('sep.alumni.filter.search')} value={search} onChange={(v) => { setSearch(v); setPage(1); }} />
        </div>
        {list.isPending && <Skeleton />}
        {list.isError && <ErrorPanel title={t('sep.loadError')} message={refusal(list.error)} />}
        {list.data && (items.length === 0 ? <EmptyState title={t('sep.alumni.empty')}>{t('sep.alumni.empty.body')}</EmptyState> : (
          <>
            <ScrollRegion label={t('sep.alumni.region')}>
              <table className="erp-table erp-pos-table">
                <thead><tr>
                  <th scope="col">{t('sep.list.col.employee')}</th><th scope="col">{t('sep.list.col.name')}</th><th scope="col">{t('sep.list.col.kind')}</th><th scope="col">{t('sep.list.col.lastDay')}</th>
                  <th scope="col">{t('sep.fact.exitReason')}</th><th scope="col">{t('sep.alumni.col.rehire')}</th><th scope="col">{t('sep.alumni.col.note')}</th><th scope="col">{t('sep.list.col.actions')}</th>
                </tr></thead>
                <tbody>{items.map((s) => (
                  <tr key={s.id}>
                    <td><bdi>{s.employeeNo}</bdi></td>
                    <td><bdi>{s.employeeName ?? ''}</bdi></td>
                    <td>{t(`sep.kind.${s.kind}` as MessageKey)}</td>
                    <td>{day(s.lastWorkingDay)}</td>
                    <td>{reasonOf(s.exitReasonCode)}</td>
                    <td>{s.isRehireEligible === null || s.isRehireEligible === undefined ? t('sep.notRecorded') : s.isRehireEligible ? t('sep.yes') : t('sep.no')}</td>
                    <td><bdi>{s.rehireNote ?? ''}</bdi></td>
                    <td><Button variant="quiet" aria-label={`${t('sep.list.open')} ${s.employeeNo}`} onPress={() => { void navigate(`/people/separations/${s.id}`); }}>{t('sep.list.open')}</Button></td>
                  </tr>))}</tbody>
              </table>
            </ScrollRegion>
            <Pager page={page} pages={pagesOf(list.data.total, PAGE_SIZE)} onChange={setPage} />
          </>))}
      </div>
    </div>
  );
}
