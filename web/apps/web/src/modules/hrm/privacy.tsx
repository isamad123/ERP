// Privacy requests (slice S1.89 part b; FR-ADM-SEC-06, FR-HRM-PRV-04, FR-XM-32) at `/people/privacy`, where the approvals of these requests lead: the requests of people for a copy of their data or for its erasure
// and the retention runs, with their state; and how long each kind of data is kept. A new request is `/people/privacy/new`, one request `/people/privacy/:id`.
import { useState } from 'react';
import { Route, Routes, useNavigate } from 'react-router';
import { useInfiniteQuery, useQuery } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Button, EmptyState, Link, PageHeader, SelectField, Skeleton, Tabs } from '@erp/ui';
import { useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { REQUEST_STATUSES, privacyApi } from '../../api/privacy';
import { companyName, useShell } from '../../shell/context';
import PrivacyCase from './privacy-case';
import PrivacyNew from './privacy-new';
import { CONFIDENTIAL, Facts, PRIVACY_KEY, PRIVACY_PATH, PrivacyProblem, RequestChip, useNames, usePrivacyFormat } from './privacy-parts';

export default function PrivacyScreen() {
  return <Routes><Route index element={<Overview />} /><Route path="new" element={<PrivacyNew />} /><Route path=":id" element={<PrivacyCase />} /></Routes>;
}

function Overview() {
  const { t } = useText();
  const { can, writable } = useShell();
  const navigate = useNavigate();
  useDocumentTitle(t('prv.title'));
  const manage = can('hrm.privacy_requests.manage');
  return (
    <div className="erp-page">
      <PageHeader title={t('prv.title')} description={t('prv.description')}
        actions={manage ? <Button variant="primary" isDisabled={!writable} onPress={() => { void navigate(`${PRIVACY_PATH}/new`); }}>{t('prv.new')}</Button> : undefined} />
      {manage ? <Tabs label={t('prv.title')} tabs={[{ id: 'requests', title: t('prv.tab.requests'), content: <Requests /> }, { id: 'kept', title: t('prv.tab.kept'), content: <Kept /> }]} /> : <Requests />}
    </div>
  );
}

function useCompanies(permission: string) {
  const { me, can, activeCompany } = useShell();
  const { locale } = useLocaleSettings();
  const options = me.companies.filter((c) => can(permission, c.id)).map((c) => ({ id: c.id, label: companyName(c, locale) }));
  return { options, first: options.find((c) => c.id === activeCompany?.id)?.id ?? options[0]?.id ?? '' };
}

function Requests() {
  const { t } = useText();
  const f = usePrivacyFormat();
  const { options } = useCompanies('hrm.privacy_requests.read');
  const [company, setCompany] = useState('');
  const [status, setStatus] = useState('');
  const list = useInfiniteQuery({
    queryKey: [...PRIVACY_KEY, 'list', company, status], initialPageParam: '', ...CONFIDENTIAL, queryFn: ({ pageParam, signal }) => privacyApi.list({ companyId: company, status, after: pageParam }, signal),
    getNextPageParam: (last) => last.next ?? undefined,
  });
  const rows = list.data?.pages.flatMap((p) => p.items) ?? [];
  const name = useNames(rows.slice(0, 100).map((r) => r.employmentId));
  const all = { id: '-', label: t('prv.all') };
  return (
    <section className="erp-stack" aria-label={t('prv.tab.requests')}>
      <div className="erp-case-filters">
        <SelectField label={t('prv.col.status')} value={status || '-'} onChange={(v) => setStatus(v === '-' ? '' : v)} options={[all, ...REQUEST_STATUSES.map((s) => ({ id: s, label: t(`prv.status.${s}` as MessageKey) }))]} />
        {options.length > 1 && <SelectField label={t('prv.company')} value={company || '-'} onChange={(v) => setCompany(v === '-' ? '' : v)} options={[all, ...options]} />}
      </div>
      {list.isPending && <Skeleton lines={4} />}
      {list.isError && <PrivacyProblem error={list.error} retry={() => { void list.refetch(); }} />}
      {list.isSuccess && rows.length === 0 && <EmptyState title={t(status || company ? 'prv.empty.filter' : 'prv.empty')} />}
      {rows.length > 0 && (
        <Facts label={t('prv.tab.requests')} head={[t('prv.col.no'), t('prv.col.kind'), t('prv.col.person'), t('prv.col.received'), t('prv.col.status')]}>
          {rows.map((r) => (
            <tr key={r.id}>
              <th scope="row"><Link href={`${PRIVACY_PATH}/${r.id}`}><bdi>{r.requestNo}</bdi></Link></th><td>{t(`prv.kind.${r.kind}` as MessageKey)}</td>
              <td>{r.kind === 'retention' ? t('prv.people', { count: f.count(r.plan?.subjects?.length ?? 0) }) : <bdi>{name(r.employmentId) || r.plan?.subjects?.[0]?.personNo}</bdi>}</td>
              <td>{f.day(r.receivedOn)}</td><td><RequestChip status={r.status} /></td>
            </tr>))}
        </Facts>)}
      {list.hasNextPage && <div className="erp-row"><Button isPending={list.isFetchingNextPage} onPress={() => { void list.fetchNextPage(); }}>{t('prv.more')}</Button></div>}
    </section>
  );
}

/** Every kind of data the product keeps about people, what an erasure does with it and how long the company keeps it. No period is built in: it is a setting a second person approves. */
function Kept() {
  const { t } = useText();
  const f = usePrivacyFormat();
  const { can } = useShell();
  const { options, first } = useCompanies('hrm.privacy_requests.manage');
  const [chosen, setChosen] = useState('');
  const company = chosen || first;
  const kinds = useQuery({ queryKey: [...PRIVACY_KEY, 'kinds', company], queryFn: ({ signal }) => privacyApi.categories(company, signal), enabled: company !== '', retry: false });
  return (
    <section className="erp-stack" aria-label={t('prv.tab.kept')}>
      <p className="erp-muted">{t('prv.kept.help')} {can('cfg.setting_values.read') && <Link href="/settings">{t('prv.kept.settings')}</Link>}</p>
      {options.length > 1 && <SelectField label={t('prv.company')} value={company} onChange={setChosen} options={options} />}
      {kinds.isPending && company !== '' && <Skeleton lines={5} />}
      {kinds.isError && <PrivacyProblem error={kinds.error} retry={() => { void kinds.refetch(); }} />}
      {kinds.data && (
        <Facts label={t('prv.tab.kept')} head={[t('prv.col.data'), t('prv.kept.erasure'), t('prv.kept.period'), t('prv.kept.note')]}>
          {kinds.data.map((k) => (
            <tr key={k.code}>
              <th scope="row">{f.category(k.code)}</th><td>{t(`prv.rule.${k.action}` as MessageKey)}</td>
              <td>{k.retentionMonths ? t('prv.kept.months', { count: k.retentionMonths }) : t('prv.kept.notSet')}</td>
              <td>{k.keepReason && <div>{f.reason(k.keepReason)}</div>}{k.warnings.map((w) => <div key={w} className="erp-muted">{f.reason(w)}</div>)}</td>
            </tr>))}
        </Facts>)}
    </section>
  );
}
