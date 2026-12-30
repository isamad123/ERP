// "Grievances and cases" for everybody (slice S1.72e; FR-HRM-ERL-01, -03, BR-14): the grievances and complaints the person raised, with their number, status and stage and nothing
// of the team's work (a party never sees their own case, so nothing here opens it), raising a new one, and the door to the case work list. The door is the same for everybody, so
// it never tells who is on a team (R-1684).
import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, EmptyState, ErrorPanel, Link, PageHeader, RadioGroupField, ScrollRegion, SelectField, Skeleton, TextAreaField, type Option } from '@erp/ui';
import { useText } from '@erp/i18n';
import { requestJson } from '../../api/client';
import { caseTypesApi, casesApi } from '../../api/cases';
import { meApi } from '../../api/me';
import { directoryApi } from '../../api/talent';
import { useShell } from '../../shell/context';
import { ActionDialog, CASES_KEY, CONFIDENTIAL, CaseStatusChip, EmploymentField, MAX_TEXT, useCaseFormat, useCaseRefusal } from './cases-parts';

export default function MyCasesScreen() {
  const { t } = useText();
  const f = useCaseFormat();
  const refusal = useCaseRefusal();
  const { can, writable } = useShell();
  const raise = can('hrm.cases.raise');
  const [raising, setRaising] = useState(false);
  useDocumentTitle(t('cas.my.title'));
  const list = useQuery({ queryKey: [...CASES_KEY, 'raised'], queryFn: ({ signal }) => casesApi.raised(signal), enabled: raise, ...CONFIDENTIAL });
  return (
    <div className="erp-page">
      <PageHeader title={t('cas.my.title')} description={t('cas.my.description')}
        actions={raise ? <Button variant="primary" isDisabled={!writable} onPress={() => setRaising(true)}>{t('cas.raise')}</Button> : undefined} />
      {raise && (
        <section className="erp-stack" aria-labelledby="my-cases">
          <h2 id="my-cases">{t('cas.my.raised')}</h2>
          {list.isPending && <Skeleton lines={3} />}
          {list.isError && <ErrorPanel title={t('cas.loadError')} message={refusal(list.error)} action={<Button onPress={() => { void list.refetch(); }}>{t('common.retry')}</Button>} />}
          {list.data && (list.data.length === 0 ? <EmptyState title={t('cas.my.empty')} /> : (
            <ScrollRegion label={t('cas.my.raised')}>
              <table className="erp-table erp-case-table">
                <caption className="erp-visually-hidden">{t('cas.my.raised')}</caption>
                <thead><tr>
                  <th scope="col">{t('cas.col.no')}</th><th scope="col">{t('cas.col.type')}</th><th scope="col">{t('cas.col.status')}</th><th scope="col">{t('cas.col.stage')}</th><th scope="col">{t('cas.col.sent')}</th>
                </tr></thead>
                <tbody>{list.data.map((c) => (
                  <tr key={c.id}>
                    <th scope="row"><bdi>{c.caseNo}</bdi></th><td>{f.name(c.type.name, c.type.code)}</td><td><CaseStatusChip status={c.status} /></td>
                    <td>{c.status === 'open' || c.status === 'decision_pending' ? f.name(c.stage.name, c.stage.code) : ''}</td><td>{f.day(c.openedAt)}</td>
                  </tr>))}</tbody>
              </table>
            </ScrollRegion>))}
        </section>)}
      <section className="erp-stack" aria-labelledby="case-work">
        <h2 id="case-work">{t('cas.title')}</h2>
        <p>{t('cas.my.work')}</p>
        <div><Link href="/cases">{t('cas.my.workLink')}</Link></div>
      </section>
      {raising && <RaiseCase onClose={() => setRaising(false)} />}
    </div>
  );
}

interface Manager { employmentId: string; employeeNo: string; name: string }
/** Whoever raises a matter reads no employee records: a colleague is found in the staff directory (G1, R-3266). */
const findColleague = async (text: string, signal: AbortSignal): Promise<Option[]> => (text.trim().length < 2 ? []
  : (await directoryApi.search(text.trim(), signal)).people.map((p) => ({ id: p.employmentId, label: p.name ?? p.title ?? '', detail: [p.employeeNo, p.title].filter(Boolean).join(' · ') })).filter((p) => p.label !== ''));

type About = 'manager' | 'hr' | 'other' | 'none';

function RaiseCase({ onClose }: { onClose: () => void }) {
  const { t } = useText();
  const f = useCaseFormat();
  const refusal = useCaseRefusal();
  const [typeId, setTypeId] = useState('');
  const [chosen, setChosen] = useState('');
  const [picked, setAbout] = useState<About | ''>('');
  const [other, setOther] = useState<Option | null>(null);
  const [summary, setSummary] = useState('');
  const types = useQuery({ queryKey: [...CASES_KEY, 'raisable'], queryFn: ({ signal }) => caseTypesApi.raisable(signal), retry: false });
  const employments = useQuery({ queryKey: ['hrm', 'me', 'employments'], queryFn: ({ signal }) => meApi.employments(signal), retry: false });
  const type = types.data?.find((x) => x.id === typeId);
  // The matter is about the person's employment in the type's company; the choice shows only for somebody with more than one there.
  const own = (employments.data ?? []).filter((e) => !type || e.companyId === type.companyId);
  const employmentId = own.some((e) => e.id === chosen) ? chosen : own[0]?.id;
  const manager = useQuery({
    queryKey: ['hrm', 'me', 'manager', employmentId], enabled: employmentId !== undefined, retry: false,
    queryFn: async ({ signal }) => (await requestJson<{ job: { manager: Manager | null } | null }>('GET', `/api/hrm/me/profile/summary?employmentId=${encodeURIComponent(employmentId ?? '')}`, { signal })).job?.manager ?? null,
  });
  const boss = manager.data ?? null;
  const hr = useQuery({ queryKey: [...CASES_KEY, 'hr-people', employmentId], enabled: employmentId !== undefined, queryFn: ({ signal }) => casesApi.hrPeople(employmentId ?? '', signal), ...CONFIDENTIAL });
  const [pickedHr, setHr] = useState('');
  const hrId = hr.data?.some((p) => p.employmentId === pickedHr) ? pickedHr : '';
  // "My line manager" stands only while the manager is known: after a change to another company's kind of case the person chooses again, so nothing goes without them (review part e L3).
  const about = picked === 'manager' && !boss ? '' : picked;
  const respondent = about === 'manager' ? boss?.employmentId : about === 'hr' ? hrId : about === 'other' ? other?.id : undefined;
  const choices: Option[] = [
    ...(boss ? [{ id: 'manager', label: t('cas.raise.about.manager', { name: boss.name || boss.employeeNo }) }] : []),
    { id: 'hr', label: t('cas.raise.about.hr') },
    { id: 'other', label: t('cas.raise.about.other') }, { id: 'none', label: t('cas.raise.about.none') },
  ];
  return (
    <ActionDialog title={t('cas.raise')} submit={t('cas.raise.send')} isDisabled={!type || about === '' || (about === 'hr' && !hrId) || summary.trim() === ''} onClose={onClose}
      send={() => casesApi.raise({ typeId, summary: summary.trim(), ...(employmentId ? { employmentId } : {}), ...(respondent ? { respondentEmploymentId: respondent } : {}) })}
      done={(c) => t('cas.raise.done', { no: c.caseNo })}>
      <p>{t('cas.raise.body')}</p>
      {types.isPending && <Skeleton lines={2} />}
      {types.isError && <ErrorPanel title={t('cas.loadError')} message={refusal(types.error)} />}
      {types.data?.length === 0 && <Banner tone="info">{t('cas.raise.noTypes')}</Banner>}
      {types.data && types.data.length > 0 && (<>
        <SelectField label={t('cas.col.type')} isRequired options={types.data.map((x) => ({ id: x.id, label: f.name(x.name, x.code) }))} value={typeId} onChange={setTypeId} />
        {own.length > 1 && <SelectField label={t('cas.raise.employment')} isRequired options={own.map((e) => ({ id: e.id, label: e.employeeNo }))} value={employmentId ?? ''} onChange={setChosen} />}
        <RadioGroupField label={t('cas.raise.about')} isRequired options={choices} value={about} onChange={(v) => setAbout(v as About)} />
        {about === 'hr' && hr.isError && <ErrorPanel title={t('cas.loadError')} message={refusal(hr.error)} action={<Button onPress={() => { void hr.refetch(); }}>{t('common.retry')}</Button>} />}
        {about === 'hr' && hr.data?.length === 0 && <Banner tone="info">{t('cas.raise.hr.none')}</Banner>}
        {about === 'hr' && hr.data && hr.data.length > 0 && <SelectField label={t('cas.raise.hr')} help={t('cas.raise.hr.help')} isRequired
          options={hr.data.map((p) => ({ id: p.employmentId, label: p.name || p.employeeNo, detail: p.employeeNo }))} value={hrId || null} onChange={setHr} />}
        {about === 'other' && type && <EmploymentField label={t('cas.raise.person')} help={t('cas.raise.person.help')} companyId={type.companyId} value={other} onChange={setOther} find={findColleague} />}
        {about === 'other' && !other && <Banner tone="info">{t('cas.raise.nobodyKeptOut')}</Banner>}
        {type?.lineManagerSees && about !== '' && about !== 'manager' && <Banner tone="warning" title={t('cas.raise.managerSees.title')}>{t('cas.raise.managerSees')}</Banner>}
        <TextAreaField label={t('cas.raise.summary')} isRequired help={t('cas.raise.summary.help')} value={summary} onChange={setSummary} maxLength={MAX_TEXT} />
      </>)}
    </ActionDialog>
  );
}
