// The case work list (slice S1.72e; FR-HRM-ERL-01, BR-14): the cases whose team the person is on, the standard cases a line manager may follow, and for a designated auditor
// every case of the audited companies; above them the invitations that wait for a declaration of no conflict, and for HR's intake the opening of a case. The list shows numbers,
// kinds, stages and dates only. The menu opens it for everybody the same way, so the menu never tells who is on a case team (R-1684).
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useNavigate } from 'react-router';
import { useDocumentTitle } from '@erp/engine';
import { Button, CheckboxField, EmptyState, ErrorPanel, Link, PageHeader, ScrollRegion, SelectField, Skeleton, Tabs, TextAreaField, useToast, type Option } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { CASE_STATUSES, caseTypesApi, casesApi, type CaseView, type Invitation } from '../../api/cases';
import { useShell } from '../../shell/context';
import { PersonPicker } from '../admin/users-parts';
import { ActionDialog, CASES_KEY, CONFIDENTIAL, CaseStatusChip, EmploymentField, LevelChip, MAX_REASON, MAX_TEXT, useTeamSearch, isDenied, useCaseFormat, useCaseRefusal } from './cases-parts';
import { useCompanyChoice } from './live-parts';

const PAGE = 50;

export default function CasesScreen() {
  const { t } = useText();
  const { can, writable } = useShell();
  const [view, setView] = useState<CaseView>('member');
  const [opening, setOpening] = useState(false);
  useDocumentTitle(t('cas.title'));
  const tabs: { id: CaseView; title: string; content: React.ReactNode }[] = [
    { id: 'member', title: t('cas.tab.member'), content: <CaseList view="member" /> },
    { id: 'manager', title: t('cas.tab.manager'), content: <CaseList view="manager" /> },
    ...(can('hrm.cases.audit') ? [{ id: 'auditor' as const, title: t('cas.tab.auditor'), content: <CaseList view="auditor" /> }] : []),
  ];
  return (
    <div className="erp-page">
      <PageHeader title={t('cas.title')} description={t('cas.description')}
        actions={can('hrm.cases.create') ? <Button variant="primary" isDisabled={!writable} onPress={() => setOpening(true)}>{t('cas.open')}</Button> : undefined} />
      <Invitations />
      <Tabs label={t('cas.tabs')} selectedKey={view} onSelectionChange={(k) => setView(k as CaseView)} tabs={tabs} />
      {opening && <OpenCase onClose={() => setOpening(false)} />}
    </div>
  );
}

function CaseList({ view }: { view: CaseView }) {
  const { t } = useText();
  const f = useCaseFormat();
  const refusal = useCaseRefusal();
  const { me } = useShell();
  const [company, setCompany] = useState('');
  const [status, setStatus] = useState('');
  const [page, setPage] = useState(0);
  const list = useQuery({
    queryKey: [...CASES_KEY, 'list', view, company, status, page],
    queryFn: ({ signal }) => casesApi.list({ view, ...(company ? { companyId: company } : {}), ...(status ? { status } : {}), limit: PAGE, offset: page * PAGE }, signal),
    gcTime: 0, retry: false,
  });
  const companies: Option[] = [{ id: '', label: t('cas.filter.all') }, ...me.companies.map((c) => ({ id: c.id, label: f.name(c.name, c.code) }))];
  const statuses: Option[] = [{ id: '', label: t('cas.filter.all') }, ...CASE_STATUSES.map((s) => ({ id: s, label: t(`cas.status.${s}` as MessageKey) }))];
  const caption = t(`cas.tab.${view}` as MessageKey);
  return (
    <section className="erp-stack" aria-label={caption}>
      <p className="erp-muted">{t(`cas.tab.${view}.help` as MessageKey)}</p>
      <div className="erp-case-filters">
        <SelectField label={t('cas.col.status')} options={statuses} value={status} onChange={(v) => { setStatus(v); setPage(0); }} />
        {me.companies.length > 1 && <SelectField label={t('cas.company')} options={companies} value={company} onChange={(v) => { setCompany(v); setPage(0); }} />}
      </div>
      {list.isPending && <Skeleton lines={4} />}
      {list.isError && <ErrorPanel title={t('cas.loadError')} message={isDenied(list.error) ? t('cas.denied') : refusal(list.error)} action={<Button onPress={() => { void list.refetch(); }}>{t('common.retry')}</Button>} />}
      {list.data && (list.data.items.length === 0 ? <EmptyState title={t(`cas.empty.${view}` as MessageKey)} /> : (<>
        <ScrollRegion label={caption}>
          <table className="erp-table erp-case-table">
            <caption className="erp-visually-hidden">{caption}</caption>
            <thead><tr>
              <th scope="col">{t('cas.col.no')}</th><th scope="col">{t('cas.col.type')}</th><th scope="col">{t('cas.col.level')}</th><th scope="col">{t('cas.col.status')}</th>
              <th scope="col">{t('cas.col.due')}</th><th scope="col">{t('cas.col.opened')}</th>
            </tr></thead>
            <tbody>{list.data.items.map((c) => (
              <tr key={c.id}>
                <th scope="row"><Link href={`/cases/${c.id}`}><bdi>{c.caseNo}</bdi></Link></th>
                <td>{f.name(c.type.name, c.type.code)}</td><td><LevelChip level={c.confidentiality} /></td><td><CaseStatusChip status={c.status} /></td>
                <td>{f.lastDay(c.stageDueAt)}</td><td>{f.entered(c.openedAt)}</td>
              </tr>))}</tbody>
          </table>
        </ScrollRegion>
        <div className="erp-case-row">
          <span className="erp-muted">{t('cas.count', { from: f.count(page * PAGE + 1), to: f.count(page * PAGE + list.data.items.length), total: f.count(list.data.total) })}</span>
          {page > 0 && <Button variant="quiet" onPress={() => setPage(page - 1)}>{t('cas.previous')}</Button>}
          {(page + 1) * PAGE < list.data.total && <Button variant="quiet" onPress={() => setPage(page + 1)}>{t('cas.next')}</Button>}
        </div>
      </>))}
    </section>
  );
}

/** Teams the person was asked to join: who the parties are, so a conflict can be recognised, and the declaration that opens (or ends) their access. */
function Invitations() {
  const { t } = useText();
  const f = useCaseFormat();
  const refusal = useCaseRefusal();
  const toast = useToast();
  const client = useQueryClient();
  const { writable } = useShell();
  const [conflict, setConflict] = useState<Invitation | null>(null);
  const [reason, setReason] = useState('');
  const list = useQuery({ queryKey: [...CASES_KEY, 'invitations'], queryFn: ({ signal }) => casesApi.invitations(signal), ...CONFIDENTIAL });
  const clear = useMutation({
    mutationFn: (i: Invitation) => casesApi.declare(i.caseId, { noConflict: true }),
    onSuccess: async () => { toast.success(t('cas.invite.accepted')); await client.invalidateQueries({ queryKey: CASES_KEY }); },
    onError: (e) => toast.error(refusal(e)),
  });
  if (list.isPending) return null;
  if (list.isError) return <ErrorPanel title={t('cas.invite.title')} message={refusal(list.error)} />;
  if (list.data.length === 0) return null;
  return (
    <section className="erp-stack" aria-labelledby="case-invitations">
      <h2 id="case-invitations">{t('cas.invite.title')}</h2>
      <p>{t('cas.invite.body')}</p>
      <ul className="erp-case-list">
        {list.data.map((i) => (
          <li key={i.caseId} className="erp-card erp-case-card">
            <div className="erp-case-row"><strong><bdi>{i.caseNo}</bdi></strong><span>{f.name(i.type.name)}</span><LevelChip level={i.confidentiality} /></div>
            <dl className="erp-case-facts">
              <div><dt>{t('cas.invite.role')}</dt><dd>{i.roles.map((r) => t(`cas.role.${r}` as MessageKey)).join(', ')}</dd></div>
              {i.parties.map((p) => <div key={p.role}><dt>{t(`cas.party.${p.role}` as MessageKey)}</dt><dd><bdi>{f.party(p)}</bdi></dd></div>)}
              {i.parties.length === 0 && <div><dt>{t('cas.parties')}</dt><dd>{t('cas.party.none')}</dd></div>}
            </dl>
            <div className="erp-case-row">
              <Button variant="primary" isDisabled={!writable} isPending={clear.isPending && clear.variables?.caseId === i.caseId} onPress={() => clear.mutate(i)}>{t('cas.invite.noConflict')}</Button>
              <Button variant="secondary" isDisabled={!writable} onPress={() => { setReason(''); setConflict(i); }}>{t('cas.invite.conflict')}</Button>
            </div>
          </li>))}
      </ul>
      {conflict && (
        <ActionDialog title={t('cas.invite.conflict')} submit={t('cas.invite.conflict.send')} isDisabled={reason.trim() === ''} done={t('cas.invite.declined')} onClose={() => setConflict(null)}
          send={() => casesApi.declare(conflict.caseId, { noConflict: false, reason: reason.trim() })}>
          <p>{t('cas.invite.conflict.body')}</p>
          <TextAreaField label={t('cas.reason')} isRequired value={reason} onChange={setReason} maxLength={MAX_REASON} />
        </ActionDialog>)}
    </section>
  );
}

function OpenCase({ onClose }: { onClose: () => void }) {
  const { t } = useText();
  const f = useCaseFormat();
  const refusal = useCaseRefusal();
  const navigate = useNavigate();
  const { me } = useShell();
  const { company, setCompany } = useCompanyChoice();
  const [typeId, setTypeId] = useState('');
  const [complainant, setComplainant] = useState<Option | null>(null);
  const [respondent, setRespondent] = useState<Option | null>(null);
  const [owner, setOwner] = useState<Option | null>(null);
  const [mine, setMine] = useState(true);
  const [clear, setClear] = useState(false);
  const [summary, setSummary] = useState('');
  const findTeam = useTeamSearch(company);
  const types = useQuery({ queryKey: [...CASES_KEY, 'openable', company], queryFn: ({ signal }) => caseTypesApi.openable(company, signal), enabled: company !== '', retry: false });
  const choose = (id: string) => { setCompany(id); setTypeId(''); setComplainant(null); setRespondent(null); };
  const ready = company !== '' && typeId !== '' && summary.trim() !== '' && (mine ? clear : owner !== null);
  return (
    <ActionDialog title={t('cas.open')} submit={t('cas.open.send')} isDisabled={!ready} onClose={onClose}
      send={() => casesApi.open({
        companyId: company, typeId, summary: summary.trim(), declareNoConflict: mine && clear, ...(complainant ? { complainantEmploymentId: complainant.id } : {}),
        ...(respondent ? { respondentEmploymentId: respondent.id } : {}), ...(!mine && owner ? { ownerUserId: owner.id } : {}),
      })}
      done={(c) => t(mine ? 'cas.open.done' : 'cas.open.handed', { no: c.caseNo })} onDone={(c) => { if (mine) void navigate(`/cases/${c.id}`); }}>
      {me.companies.length > 1 && <SelectField label={t('cas.company')} isRequired options={me.companies.map((c) => ({ id: c.id, label: f.name(c.name, c.code) }))} value={company} onChange={choose} />}
      {types.isError && <ErrorPanel title={t('cas.loadError')} message={refusal(types.error)} />}
      {types.data?.length === 0 && <p role="status">{t('cas.open.noTypes')}</p>}
      <SelectField label={t('cas.col.type')} isRequired isDisabled={!types.isSuccess} options={(types.data ?? []).map((x) => ({ id: x.id, label: f.name(x.name, x.code) }))} value={typeId} onChange={setTypeId} />
      <EmploymentField key={`c-${company}`} label={t('cas.party.complainant')} help={t('cas.party.help')} companyId={company} value={complainant} onChange={setComplainant} />
      <EmploymentField key={`r-${company}`} label={t('cas.party.respondent')} companyId={company} value={respondent} onChange={setRespondent} />
      <TextAreaField label={t('cas.summary')} isRequired help={t('cas.open.summary.help')} value={summary} onChange={setSummary} maxLength={MAX_TEXT} />
      <CheckboxField label={t('cas.open.mine')} isSelected={mine} onChange={setMine} />
      {mine ? <CheckboxField label={t('cas.open.noConflict')} help={t('cas.open.noConflict.help')} isSelected={clear} onChange={setClear} />
        : <PersonPicker label={t('cas.role.owner')} help={t('cas.open.owner.help')} isRequired value={owner} onChange={setOwner} find={findTeam} />}
    </ActionDialog>
  );
}
