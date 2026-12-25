// The staff directory (slice S1.72f over S1.71a, R-1651; FR-HRM-ERL-06, FR-HRM-MOB-141): colleagues of one's own company with name, job title, unit, work telephone and work e-mail.
// Nothing else is shown here even where the server answers more to HR. Who appears, which details and whether the company keeps the directory on are the server's decisions; searching
// is what the server supports (start of a word of a name, or the job title). Nothing is kept in browser storage.
import { useDeferredValue, useState } from 'react';
import { keepPreviousData, useQuery } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Banner, EmptyState, ErrorPanel, PageHeader, ScrollRegion, SelectField, Skeleton, TextField } from '@erp/ui';
import { useText } from '@erp/i18n';
import { engagementApi } from '../../api/engagement';
import { useShell } from '../../shell/context';
import { ENGAGEMENT_KEY, useFormat, useRefusal } from './engagement-parts';
import { useCompanyChoice } from './live-parts';

const MIN_SEARCH = 2;
const MAX_SEARCH = 60;

export default function DirectoryScreen() {
  const { t } = useText();
  const { can } = useShell();
  useDocumentTitle(t('eng.dir.title'));
  if (!can('hrm.directory.read')) return <div className="erp-page"><PageHeader title={t('eng.dir.title')} /><EmptyState title={t('eng.denied')} /></div>;
  return (
    <div className="erp-page">
      <PageHeader title={t('eng.dir.title')} description={t('eng.dir.description')} />
      <People />
    </div>
  );
}

function People() {
  const { t } = useText();
  const f = useFormat();
  const refusal = useRefusal();
  const { company, setCompany, options } = useCompanyChoice();
  const [text, setText] = useState('');
  const [ownless, setOwnless] = useState(false);
  const typed = useDeferredValue(text.trim());
  const search = typed.length >= MIN_SEARCH ? typed : '';
  // The server answers for the reader's own company. Only a reader without an employment (an HR account) is asked which company.
  const asked = ownless ? company : '';
  const list = useQuery({
    queryKey: [...ENGAGEMENT_KEY, 'directory', asked, search],
    queryFn: ({ signal }) => engagementApi.directory(asked, search, signal),
    placeholderData: keepPreviousData,
    gcTime: 0,
  });
  if (!ownless && list.data && list.data.companyId === null) setOwnless(true);
  const data = list.data;
  if (data && !data.enabled) return <Banner tone="info" title={t('eng.dir.off')}>{null}</Banner>;
  const name = (p: { name: string | null; nameLocal: string | null }) => (f.lang === 'ur' ? p.nameLocal ?? p.name : p.name ?? p.nameLocal) ?? t('eng.dir.noName');
  return (
    <div className="erp-stack">
      {ownless && options.length > 1 && <SelectField label={t('eng.company')} options={options} value={company} onChange={setCompany} />}
      <TextField label={t('eng.dir.search')} help={t('eng.dir.search.help')} value={text} onChange={setText} maxLength={MAX_SEARCH} autoComplete="off" />
      {list.isPending && <Skeleton lines={5} />}
      {list.isError && <ErrorPanel title={t('eng.loadError')} message={refusal(list.error)} />}
      {data && data.people.length === 0 && <EmptyState title={search ? t('eng.dir.noMatch') : t('eng.dir.empty')} />}
      {data && data.people.length > 0 && (
        <ScrollRegion label={t('eng.dir.title')}>
          <table className="erp-table erp-eng-table">
            <caption className="erp-visually-hidden">{t('eng.dir.title')}</caption>
            <thead><tr>
              <th scope="col">{t('eng.dir.col.name')}</th><th scope="col">{t('eng.dir.col.title')}</th><th scope="col">{t('eng.dir.col.unit')}</th>
              <th scope="col">{t('eng.dir.col.phone')}</th><th scope="col">{t('eng.dir.col.email')}</th>
            </tr></thead>
            <tbody>{data.people.map((p) => (
              <tr key={p.employmentId}>
                <th scope="row"><bdi>{name(p)}</bdi></th>
                <td><bdi>{p.title}</bdi></td>
                <td><bdi>{p.unit ? p.unit.name[f.lang] ?? p.unit.name.en ?? p.unit.code : ''}</bdi></td>
                <td>{p.workPhone && <a href={`tel:${p.workPhone.replace(/[^0-9+]/g, '')}`}><bdi dir="ltr">{p.workPhone}</bdi></a>}</td>
                <td>{p.workEmail && <a href={`mailto:${encodeURIComponent(p.workEmail).replace('%40', '@')}`}><bdi dir="ltr">{p.workEmail}</bdi></a>}</td>
              </tr>))}</tbody>
          </table>
        </ScrollRegion>
      )}
      {data?.more && <p className="erp-small erp-muted">{t('eng.dir.more')}</p>}
    </div>
  );
}
