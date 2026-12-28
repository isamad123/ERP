// The kinds of case a company uses (slice S1.72e; FR-HRM-ERL-01, -02; permission hrm.case_types.manage): the list and the editor. A change is always a new version, and a case
// keeps the version it was opened with. No deadline, outcome or template is suggested: they are the company's own procedure (AS-4). While the setting asks for it, a change waits
// for a second person, since the people named here receive everybody's grievances.
import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { useNavigate, useParams } from 'react-router';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, CheckboxField, EmptyState, ErrorPanel, Link, PageHeader, ScrollRegion, SelectField, Skeleton, StatusChip, TextAreaField, TextField } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { CASE_KINDS, CASE_LEVELS, OUTCOME_ACTIONS, caseTypesApi, type CaseTypeDetail, type TypeAnswer } from '../../api/cases';
import { NotFoundPage } from '../../pages/errors';
import { useShell } from '../../shell/context';
import { ActionDialog, CASES_KEY, LevelChip, MAX_REASON, PeopleField, isDenied, isMissing, useCaseFormat, useCaseRefusal } from './cases-parts';
import { RAISED_BY_EMPLOYEES, REPORTED_ANONYMOUSLY, draftOf, emptyDraft, emptyOutcome, emptyStage, nobodyTakesIn, problemsOf, withKind, writeOf, type OutcomeDraft, type StageDraft, type TypeDraft } from './cases-model';
import { useCompanyChoice } from './live-parts';

const HOME = '/people/case-types';
const TYPES_KEY = [...CASES_KEY, 'types'] as const;
const held = (a: TypeAnswer): a is { held: true; requestId: string } => 'held' in a;

export default function CaseTypesScreen() {
  const { t } = useText();
  const f = useCaseFormat();
  const refusal = useCaseRefusal();
  const { me, writable } = useShell();
  const navigate = useNavigate();
  const { company, setCompany } = useCompanyChoice();
  const [retired, setRetired] = useState(false);
  useDocumentTitle(t('cty.title'));
  const list = useQuery({ queryKey: [...TYPES_KEY, company, retired], queryFn: ({ signal }) => caseTypesApi.list(company, retired, signal), enabled: company !== '', retry: false });
  return (
    <div className="erp-page">
      <PageHeader title={t('cty.title')} description={t('cty.description')} actions={<Button variant="primary" isDisabled={!writable} onPress={() => { void navigate(`${HOME}/new?company=${company}`); }}>{t('cty.new')}</Button>} />
      <div className="erp-case-filters">
        {me.companies.length > 1 && <SelectField label={t('cas.company')} options={me.companies.map((c) => ({ id: c.id, label: f.name(c.name, c.code) }))} value={company} onChange={setCompany} />}
        <CheckboxField label={t('cty.showRetired')} isSelected={retired} onChange={setRetired} />
      </div>
      {list.isPending && <Skeleton lines={4} />}
      {list.isError && <ErrorPanel title={t('cas.loadError')} message={isDenied(list.error) ? t('cas.denied') : refusal(list.error)} action={<Button onPress={() => { void list.refetch(); }}>{t('common.retry')}</Button>} />}
      {list.data && (list.data.length === 0 ? <EmptyState title={t('cty.empty')} /> : (
        <ScrollRegion label={t('cty.title')}>
          <table className="erp-table erp-case-table">
            <caption className="erp-visually-hidden">{t('cty.title')}</caption>
            <thead><tr><th scope="col">{t('cty.name')}</th><th scope="col">{t('cty.kind')}</th><th scope="col">{t('cas.col.level')}</th><th scope="col">{t('cty.doors')}</th><th scope="col">{t('cty.version')}</th><th scope="col">{t('cas.col.status')}</th></tr></thead>
            <tbody>{list.data.map((x) => (
              <tr key={x.id}>
                <th scope="row"><Link href={`${HOME}/${x.id}`}>{f.name(x.name, x.code)}</Link></th><td>{t(`cas.kind.${x.kind}` as MessageKey)}</td><td><LevelChip level={x.confidentiality} /></td>
                <td>{[t('cty.door.hr'), x.employeeMayRaise ? t('cty.door.employee') : '', x.anonymousAllowed ? t('cty.door.anonymous') : ''].filter(Boolean).join(', ')}</td>
                <td>{f.count(x.versionNo)}</td><td><StatusChip status={x.status === 'active' ? 'active' : 'inactive'} label={t(x.status === 'active' ? 'cty.active' : 'cty.retired')} /></td>
              </tr>))}</tbody>
          </table>
        </ScrollRegion>))}
    </div>
  );
}

export function CaseTypeScreen() {
  const { id = '' } = useParams();
  const { t } = useText();
  const refusal = useCaseRefusal();
  const { me } = useShell();
  const fresh = id === 'new';
  useDocumentTitle(t(fresh ? 'cty.new' : 'cty.edit'));
  const { company } = useCompanyChoice();
  const asked = new URLSearchParams(window.location.search).get('company');
  const type = useQuery({ queryKey: [...TYPES_KEY, 'one', id], queryFn: ({ signal }) => caseTypesApi.get(id, signal), enabled: !fresh, gcTime: 0, retry: false });
  if (fresh) return <Editor key="new" companyId={me.companies.some((c) => c.id === asked) ? asked ?? company : company} />;
  if (isMissing(type.error)) return <NotFoundPage />;
  if (type.isError) return <div className="erp-page"><PageHeader title={t('cty.edit')} /><ErrorPanel title={t('cas.loadError')} message={isDenied(type.error) ? t('cas.denied') : refusal(type.error)} /></div>;
  if (!type.data) return <div className="erp-page"><PageHeader title={t('cty.edit')} /><Skeleton lines={6} /></div>;
  return <Editor key={`${type.data.id}:${type.data.rowVersion}`} companyId={type.data.companyId} type={type.data} />;
}

function Editor({ companyId, type }: { companyId: string; type?: CaseTypeDetail }) {
  const { t } = useText();
  const f = useCaseFormat();
  const navigate = useNavigate();
  const { writable } = useShell();
  const [d, setDraft] = useState<TypeDraft>(() => (type
    ? draftOf(type, (userId) => { const p = type.people.find((x) => x.userId === userId); return { id: userId, label: [p?.name, p?.employeeNo].filter(Boolean).join(' · ') || t('cas.someone'), available: p?.available ?? false }; })
    : emptyDraft()));
  const [key, setKey] = useState(100);
  const [doing, setDoing] = useState<'save' | 'retire' | null>(null);
  const set = (part: Partial<TypeDraft>) => setDraft((x) => ({ ...x, ...part }));
  const editable = writable && (!type || type.status === 'active');
  const problems = problemsOf(d);
  const stage = (k: number, part: Partial<StageDraft>) => set({ stages: d.stages.map((s) => (s.key === k ? { ...s, ...part } : s)) });
  const outcome = (k: number, part: Partial<OutcomeDraft>) => set({ outcomes: d.outcomes.map((o) => (o.key === k ? { ...o, ...part } : o)) });
  const move = (i: number, by: number) => { const next = [...d.stages]; const [row] = next.splice(i, 1); if (row) next.splice(i + by, 0, row); set({ stages: next }); };
  const finished = (a: TypeAnswer) => { void a; void navigate(HOME); };
  const title = type ? f.name(type.name, type.code) : t('cty.new');
  return (
    <div className="erp-page">
      <PageHeader title={title} breadcrumbs={[{ label: t('cty.title'), href: HOME }, { label: title }]} description={type ? t('cty.edit.help', { version: f.count(type.versionNo) }) : t('cty.new.help')} />
      {type && type.status !== 'active' && <Banner tone="info">{t('cty.notActive')}</Banner>}
      <fieldset className="erp-stack" disabled={!editable} style={{ border: 0, margin: 0, padding: 0, minInlineSize: 0 }}>
        <legend className="erp-visually-hidden">{title}</legend>
        <section className="erp-stack" aria-labelledby="cty-basic">
          <h2 id="cty-basic">{t('cty.basic')}</h2>
          <div className="erp-case-grid">
            <TextField label={t('cty.code')} isRequired isCode isReadOnly={!!type} help={t('cty.code.help')} value={d.code} onChange={(code) => set({ code })} maxLength={40} />
            <TextField label={t('cty.nameEn')} isRequired value={d.en} onChange={(en) => set({ en })} maxLength={200} />
            <TextField label={t('cty.nameUr')} isRequired value={d.ur} onChange={(ur) => set({ ur })} maxLength={200} />
            <SelectField label={t('cty.kind')} isRequired isDisabled={!editable} options={CASE_KINDS.map((k) => ({ id: k, label: t(`cas.kind.${k}` as MessageKey) }))} value={d.kind} onChange={(k) => setDraft((x) => withKind(x, k))} />
            <SelectField label={t('cas.col.level')} isRequired isDisabled={!editable || d.kind === 'harassment'} help={d.confidentiality ? t(`cas.level.${d.confidentiality}.help` as MessageKey) : t('cty.level.help')} options={CASE_LEVELS.map((l) => ({ id: l, label: t(`cas.level.${l}` as MessageKey) }))}
              value={d.confidentiality} onChange={(confidentiality) => set({ confidentiality, ...(confidentiality === 'standard' ? {} : { lineManagerSees: false }) })} />
          </div>
        </section>

        <section className="erp-stack" aria-labelledby="cty-doors">
          <h2 id="cty-doors">{t('cty.doors')}</h2>
          <CheckboxField label={t('cty.employeeMayRaise')} help={t('cty.employeeMayRaise.help')} isDisabled={!editable || !RAISED_BY_EMPLOYEES.includes(d.kind)} isSelected={d.employeeMayRaise} onChange={(employeeMayRaise) => set({ employeeMayRaise })} />
          <CheckboxField label={t('cty.anonymousAllowed')} help={t('cty.anonymousAllowed.help')} isDisabled={!editable || !REPORTED_ANONYMOUSLY.includes(d.kind)} isSelected={d.anonymousAllowed} onChange={(anonymousAllowed) => set({ anonymousAllowed })} />
          {d.anonymousAllowed && <Banner tone="info">{t('cty.anonymousAllowed.where', { address: `${window.location.origin}/report` })}</Banner>}
        </section>

        <section className="erp-stack" aria-labelledby="cty-people">
          <h2 id="cty-people">{t('cty.people')}</h2>
          {nobodyTakesIn(d) && <Banner tone="warning">{t('cty.nobody')}</Banner>}
          {d.anonymousAllowed && <Banner tone="warning">{t('cty.independent')}</Banner>}
          <PeopleField label={t('cty.intake')} help={t('cty.intake.help')} companyId={companyId} people={d.intake} onChange={(intake) => set({ intake })} isDisabled={!editable} />
          <PeopleField label={t('cty.committee')} help={t('cty.committee.help')} companyId={companyId} people={d.committee} onChange={(committee) => set({ committee })} isDisabled={!editable} />
          <CheckboxField label={t('cty.lineManagerSees')} help={t('cty.lineManagerSees.help')} isDisabled={!editable || d.confidentiality !== 'standard'} isSelected={d.lineManagerSees} onChange={(lineManagerSees) => set({ lineManagerSees })} />
          <CheckboxField label={t('cty.secondStep')} help={t('cty.secondStep.help')} isDisabled={!editable} isSelected={d.secondStep} onChange={(secondStep) => set({ secondStep })} />
        </section>

        <section className="erp-stack" aria-labelledby="cty-stages">
          <h2 id="cty-stages">{t('cty.stages')}</h2>
          <p className="erp-muted">{t('cty.stages.help')}</p>
          <div className="erp-case-list">
            {d.stages.map((s, i) => {
              const n = f.count(i + 1);
              return (
                <div key={s.key} className="erp-card erp-case-card" role="group" aria-label={t('cty.stage.no', { n })}>
                  <div className="erp-case-row"><h3>{t('cty.stage.no', { n })}</h3>
                    {editable && (<>
                      <Button variant="quiet" isDisabled={i === 0} onPress={() => move(i, -1)}>{t('cty.up')} <span className="erp-visually-hidden">{t('cty.stage.no', { n })}</span></Button>
                      <Button variant="quiet" isDisabled={i === d.stages.length - 1} onPress={() => move(i, 1)}>{t('cty.down')} <span className="erp-visually-hidden">{t('cty.stage.no', { n })}</span></Button>
                      <Button variant="quiet" isDisabled={d.stages.length === 1} onPress={() => set({ stages: d.stages.filter((x) => x.key !== s.key) })}>{t('cty.remove')} <span className="erp-visually-hidden">{t('cty.stage.no', { n })}</span></Button>
                    </>)}
                  </div>
                  <div className="erp-case-grid">
                    <TextField label={t('cty.code')} isRequired isCode value={s.code} onChange={(code) => stage(s.key, { code })} maxLength={40} />
                    <TextField label={t('cty.nameEn')} isRequired value={s.en} onChange={(en) => stage(s.key, { en })} maxLength={200} />
                    <TextField label={t('cty.nameUr')} isRequired value={s.ur} onChange={(ur) => stage(s.key, { ur })} maxLength={200} />
                    <TextField label={t('cty.days')} inputMode="numeric" value={s.days} onChange={(days) => stage(s.key, { days })} maxLength={4} />
                    <SelectField label={t('cty.basis')} isDisabled={!editable} options={[{ id: '', label: t('cty.basis.none') }, { id: 'calendar', label: t('cty.basis.calendar') }, { id: 'working', label: t('cty.basis.working') }]} value={s.basis} onChange={(basis) => stage(s.key, { basis })} />
                    <TextField label={t('cty.templates')} isCode value={s.templates} onChange={(templates) => stage(s.key, { templates })} maxLength={500} />
                  </div>
                  <div className="erp-case-row">
                    <CheckboxField label={t('cty.isDecision')} isDisabled={!editable} isSelected={s.decision} onChange={(decision) => stage(s.key, { decision })} />
                    <CheckboxField label={t('cty.isAppeal')} isDisabled={!editable || i === 0} isSelected={s.appeal} onChange={(appeal) => stage(s.key, { appeal })} />
                  </div>
                </div>);
            })}
          </div>
          {editable && <div><Button variant="secondary" isDisabled={d.stages.length >= 30} onPress={() => { set({ stages: [...d.stages, emptyStage(key)] }); setKey(key + 1); }}>{t('cty.stage.add')}</Button></div>}
        </section>

        <section className="erp-stack" aria-labelledby="cty-outcomes">
          <h2 id="cty-outcomes">{t('cty.outcomes')}</h2>
          <p className="erp-muted">{t('cty.outcomes.help')}</p>
          <div className="erp-case-list">
            {d.outcomes.map((o, i) => {
              const n = f.count(i + 1);
              return (
                <div key={o.key} className="erp-card erp-case-card" role="group" aria-label={t('cty.outcome.no', { n })}>
                  <div className="erp-case-grid">
                    <TextField label={t('cty.code')} isRequired isCode value={o.code} onChange={(code) => outcome(o.key, { code })} maxLength={40} />
                    <TextField label={t('cty.nameEn')} isRequired value={o.en} onChange={(en) => outcome(o.key, { en })} maxLength={200} />
                    <TextField label={t('cty.nameUr')} isRequired value={o.ur} onChange={(ur) => outcome(o.key, { ur })} maxLength={200} />
                    <SelectField label={t('cty.action')} isDisabled={!editable} options={[{ id: '', label: t('cty.action.none') }, ...OUTCOME_ACTIONS.map((a) => ({ id: a, label: t(`cas.action.${a}` as MessageKey) }))]} value={o.action} onChange={(action) => outcome(o.key, { action })} />
                  </div>
                  {editable && <div><Button variant="quiet" isDisabled={d.outcomes.length === 1} onPress={() => set({ outcomes: d.outcomes.filter((x) => x.key !== o.key) })}>{t('cty.remove')} <span className="erp-visually-hidden">{t('cty.outcome.no', { n })}</span></Button></div>}
                </div>);
            })}
          </div>
          {editable && <div><Button variant="secondary" isDisabled={d.outcomes.length >= 30} onPress={() => { set({ outcomes: [...d.outcomes, emptyOutcome(key)] }); setKey(key + 1); }}>{t('cty.outcome.add')}</Button></div>}
        </section>
      </fieldset>

      {editable && (<>
        {problems.length > 0 && (
          <section role="status" aria-label={t('cty.problems')} className="erp-stack">
            <p>{t('cty.problems')}</p>
            <ul>{problems.map((p) => <li key={p}>{t(`cty.problem.${p}` as MessageKey)}</li>)}</ul>
          </section>)}
        <div className="erp-case-row">
          <Button variant="primary" isDisabled={problems.length > 0} onPress={() => setDoing('save')}>{t(type ? 'cty.saveVersion' : 'cty.save')}</Button>
          {type && <Button variant="danger" onPress={() => setDoing('retire')}>{t('cty.retire')}</Button>}
        </div>
      </>)}
      {doing === 'save' && (
        <ActionDialog title={t(type ? 'cty.saveVersion' : 'cty.save')} submit={t(type ? 'cty.saveVersion' : 'cty.save')} onClose={() => setDoing(null)} onDone={finished}
          done={(a: TypeAnswer) => t(held(a) ? 'cty.held' : 'cty.saved')}
          send={() => (type ? caseTypesApi.newVersion(type.id, writeOf(d, companyId, type.rowVersion)) : caseTypesApi.create(writeOf(d, companyId)))}>
          <p>{t(type ? 'cty.saveVersion.body' : 'cty.save.body')}</p>
          <TextAreaField label={t('cty.reason')} help={t('cty.reason.help')} value={d.reason} onChange={(reason) => set({ reason })} maxLength={MAX_REASON} />
        </ActionDialog>)}
      {doing === 'retire' && type && (
        <ActionDialog title={t('cty.retire')} submit={t('cty.retire')} danger onClose={() => setDoing(null)} onDone={finished} done={(a: TypeAnswer) => t(held(a) ? 'cty.held' : 'cty.retired.done')} send={() => caseTypesApi.retire(type.id, type.rowVersion)}>
          <p>{t('cty.retire.body')}</p>
        </ActionDialog>)}
    </div>
  );
}
