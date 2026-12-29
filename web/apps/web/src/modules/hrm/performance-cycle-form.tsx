// The set-up and detail page of a review cycle (slice S1.49a; FR-HRM-PRF-01): name, company, type, period, appraisal form, review types, the five phase deadlines and the eligibility rule, with
// Save and the actions Open (draft only), Advance and Close (each after a confirmation). Once the cycle is open only the name and the deadlines change; a closed cycle is read only.
import { useMemo, useState } from 'react';
import { useNavigate, useParams } from 'react-router';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { parseDate } from '@internationalized/date';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, CheckboxField, DateField, Dialog, EmptyState, ErrorPanel, PageHeader, SelectField, Skeleton, TextField, useToast } from '@erp/ui';
import { useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { formsApi } from '../../api/forms';
import { performanceApi, type Cycle, type CycleStatus, type PhaseKey, type ReviewType } from '../../api/performance';
import { policiesApi, type RuleNames } from '../../api/policies';
import { nameOf } from '../../api/workflow';
import { companyName, useShell } from '../../shell/context';
import { RuleEditor } from '../hr/policy-assignments';
import {
  CYCLE_TYPES, PHASE_KEYS, REVIEW_TYPES, RULE_ATTRIBUTES, checkCycle, cycleActions, cycleBody, cycleDraftOf, cycleFieldOf, cycleFieldOpen, emptyCycle, type CycleDraft, type CycleErrors,
} from './performance-model';
import { CycleChip, PERF, isForbidden, isMissing, usePerfMessage, usePerfRefusal, type Refused } from './performance-parts';
import { Participants } from './performance-participants';
import './performance.css';
import './performance-messages';

export function CycleFormScreen() {
  const { id } = useParams();
  const { t } = useText();
  const { can } = useShell();
  const navigate = useNavigate();
  const message = usePerfMessage();
  const allowed = can('hrm.review_cycles.read');
  const title = id ? t('perf.cycle.editTitle') : t('perf.cycle.newTitle');
  useDocumentTitle(title);
  const back = <Button variant="quiet" onPress={() => { void navigate(`${PERF}/cycles`); }}>{t('perf.cycle.back')}</Button>;
  const heading = <PageHeader title={title} description={t('perf.cycle.description')} actions={back} />;
  const detail = useQuery({ queryKey: ['hrm', 'performance', 'cycle', id ?? ''], queryFn: ({ signal }) => performanceApi.cycle(id as string, signal), enabled: allowed && !!id });
  if (!allowed || (!id && !can('hrm.review_cycles.manage'))) return <div className="erp-page">{heading}<EmptyState title={t('perf.denied')}>{t('perf.denied.body')}</EmptyState></div>;
  if (id && detail.isPending) return <div className="erp-page">{heading}<Skeleton lines={8} /></div>;
  if (id && detail.isError) {
    return (
      <div className="erp-page">{heading}
        {isForbidden(detail.error) ? <EmptyState title={t('perf.denied')}>{t('perf.denied.body')}</EmptyState>
          : isMissing(detail.error) ? <EmptyState title={t('perf.cycle.gone')}>{t('perf.cycle.gone.body')}</EmptyState>
            : <ErrorPanel title={t('perf.cycle.error')} message={message(detail.error)} action={<Button onPress={() => { void detail.refetch(); }}>{t('perf.retry')}</Button>} />}
      </div>);
  }
  const cycle = detail.data?.cycle;
  return (
    <div className="erp-page">
      {heading}
      <div className="erp-stack">
        <CycleForm key={cycle?.rowVersion ?? 'new'} cycle={cycle} minRespondents={detail.data?.minRespondents} />
        {cycle && <Participants cycle={cycle} />}
      </div>
    </div>
  );
}

export function CycleForm({ cycle, minRespondents }: { cycle: Cycle | undefined; minRespondents?: number | undefined }) {
  const { t } = useText();
  const { me, can, writable, activeCompany } = useShell();
  const { locale } = useLocaleSettings();
  const navigate = useNavigate();
  const toast = useToast();
  const refusal = usePerfRefusal();
  const queryClient = useQueryClient();
  const companies = useMemo(() => me.companies.map((c) => ({ id: c.id, label: companyName(c, locale), detail: c.code })), [me.companies, locale]);
  const initial = useMemo(() => (cycle ? cycleDraftOf(cycle) : emptyCycle(activeCompany?.id ?? me.defaultCompanyId ?? companies[0]?.id ?? '')), [cycle, activeCompany, me.defaultCompanyId, companies]);
  const [draft, setDraft] = useState<CycleDraft>(initial);
  const [tried, setTried] = useState(false);
  const [problem, setProblem] = useState<Refused | null>(null);
  const [confirming, setConfirming] = useState<'open' | 'advance' | 'close' | null>(null);
  const status: CycleStatus | null = cycle?.status ?? null;
  const dirty = JSON.stringify(draft) !== JSON.stringify(initial);
  const patch = (change: Partial<CycleDraft>) => setDraft((d) => ({ ...d, ...change }));
  const canManage = writable && can('hrm.review_cycles.manage');
  const closed = status === 'closed';
  const open = (field: 'name' | 'phases' | 'other') => canManage && cycleFieldOpen(status, field);
  const local: CycleErrors = tried ? checkCycle(draft, status ?? 'draft') : {};
  const fromServer: CycleErrors = {};
  for (const [name, text] of Object.entries(problem?.fields ?? {})) { const field = cycleFieldOf(name); if (field && !fromServer[field]) fromServer[field] = text; }
  const ruleError = Object.entries(problem?.fields ?? {}).find(([name]) => name.startsWith('eligibilityRule'))?.[1] ?? null;
  const say = (field: keyof CycleErrors): string | null => (local[field] ? t(local[field] as MessageKey) : (fromServer[field] ?? null));
  const forms = useQuery({ queryKey: ['hrm', 'performance', 'forms', draft.companyId], queryFn: () => formsApi.list(draft.companyId), enabled: !!draft.companyId });
  const names = useQuery({ queryKey: ['hrm', 'performance', 'rule-names'], queryFn: () => policiesApi.types(), staleTime: 60_000 });
  const ruleNames: RuleNames = { records: {}, customFields: [], employeeTypes: names.data?.employeeTypes ?? [] };
  const formOptions = (forms.data ?? []).filter((f) => f.purpose === 'appraisal' && (f.isActive || f.id === draft.formId)).map((f) => ({ id: f.id, label: nameOf(f.nameI18n, locale) || f.code, detail: f.code }));
  const save = useMutation({
    mutationFn: () => (cycle ? performanceApi.updateCycle(cycle.id, cycleBody(draft, status, cycle.rowVersion)) : performanceApi.createCycle(cycleBody(draft, null))),
    onSuccess: async (saved) => {
      toast.success(cycle ? t('perf.cycle.saved', { name: draft.name }) : t('perf.cycle.created', { name: draft.name }));
      await queryClient.invalidateQueries({ queryKey: ['hrm', 'performance'] });
      if (!cycle) void navigate(`${PERF}/cycles/${saved.id}`);
    },
    onError: (e) => setProblem(refusal(e)),
  });
  const act = useMutation({
    mutationFn: (action: 'open' | 'advance' | 'close') => performanceApi.cycleAction((cycle as Cycle).id, action, (cycle as Cycle).rowVersion),
    onSuccess: async (_saved, action) => { setConfirming(null); toast.success(t(`perf.cycle.done.${action}` as MessageKey)); await queryClient.invalidateQueries({ queryKey: ['hrm', 'performance'] }); },
    onError: (e) => { setConfirming(null); setProblem(refusal(e)); },
  });
  const submit = () => {
    setTried(true);
    if (Object.keys(checkCycle(draft, status ?? 'draft')).length > 0) { setProblem({ message: t('perf.fix'), fields: {} }); return; }
    setProblem(null);
    save.mutate();
  };
  const date = (field: 'periodStart' | 'periodEnd', label: string) => (
    <DateField label={label} isRequired isDisabled={!open('other')} value={draft[field] ? parseDate(draft[field]) : null} onChange={(v) => patch({ [field]: v ? v.toString() : '' })} error={say(field)} />);
  const phase = (key: PhaseKey) => (
    <DateField key={key} label={t(`perf.phase.${key}` as MessageKey)} isRequired isDisabled={!open('phases')} value={draft.phases[key] ? parseDate(draft.phases[key]) : null}
      onChange={(v) => patch({ phases: { ...draft.phases, [key]: v ? v.toString() : '' } })} error={say(key)} />);
  const toggleReview = (type: ReviewType, on: boolean) => patch({ reviewTypes: REVIEW_TYPES.filter((r) => (r === type ? on : draft.reviewTypes.includes(r))) });
  // B158: without the customer's smallest number the answers of peers and 360 raters are collected and never shown to anybody.
  const neverShown = !closed && minRespondents === 0 && draft.reviewTypes.some((r) => r === 'peer' || r === '360');
  const actions = cycle && canManage ? cycleActions(cycle.status) : [];
  return (
    <div className="erp-perf-form">
      {problem && <Banner tone="danger" title={problem.message}>{null}</Banner>}
      {cycle && (
        <div className="erp-row erp-wrap">
          <CycleChip status={cycle.status} />
          {closed && <span className="erp-muted">{t('perf.cycle.closedHelp')}</span>}
          {!closed && cycle.status !== 'draft' && <span className="erp-muted">{t('perf.cycle.lockedHelp')}</span>}
        </div>)}
      <div className="erp-perf-fields">
        {companies.length > 1 && <SelectField label={t('perf.field.company')} isRequired isDisabled={!!cycle || !open('other')} value={draft.companyId} onChange={(v) => patch({ companyId: v, formId: '' })} options={companies} error={say('company')} />}
        <TextField label={t('perf.field.name')} isRequired maxLength={200} isDisabled={!open('name')} value={draft.name} onChange={(v) => patch({ name: v })} error={say('name')} />
        <SelectField label={t('perf.field.cycleType')} isRequired isDisabled={!open('other')} value={draft.cycleType || null} onChange={(v) => patch({ cycleType: v as CycleDraft['cycleType'] })} error={say('cycleType')}
          options={CYCLE_TYPES.map((c) => ({ id: c, label: t(`perf.cycle.type.${c}` as MessageKey) }))} />
        {date('periodStart', t('perf.field.periodStart'))}
        {date('periodEnd', t('perf.field.periodEnd'))}
        <div className="erp-perf-wide">
          <SelectField label={t('perf.field.form')} help={forms.isError ? t('perf.form.loadError') : t('perf.form.help')} isRequired isDisabled={!open('other')} value={draft.formId || null} onChange={(v) => patch({ formId: v })}
            options={formOptions} error={say('formId')} />
        </div>
      </div>
      <fieldset className="erp-fieldset">
        <legend className="erp-label">{t('perf.field.reviewTypes')}</legend>
        <div className="erp-row erp-wrap">
          {REVIEW_TYPES.map((r) => <CheckboxField key={r} label={t(`perf.review.${r}` as MessageKey)} isDisabled={!open('other')} isSelected={draft.reviewTypes.includes(r)} onChange={(on) => toggleReview(r, on)} />)}
        </div>
        {say('reviewTypes') && <p role="alert" className="erp-field-error">{say('reviewTypes')}</p>}
        {neverShown && <Banner tone="warning" title={t('perf.minimum.notSet')}>{t('perf.minimum.notSet.body')}</Banner>}
      </fieldset>
      <fieldset className="erp-fieldset">
        <legend className="erp-label">{t('perf.field.phases')}</legend>
        <p className="erp-small erp-muted">{t('perf.phases.help')}</p>
        <div className="erp-perf-fields">{PHASE_KEYS.map(phase)}</div>
      </fieldset>
      <section className="erp-stack" aria-label={t('perf.field.eligibility')}>
        <h2>{t('perf.field.eligibility')}</h2>
        <p className="erp-small erp-muted">{t('perf.eligibility.help')}</p>
        {open('other')
          ? <RuleEditor type={{ attributes: RULE_ATTRIBUTES }} companyId={draft.companyId} names={ruleNames} conditions={draft.conditions} error={ruleError}
            onChange={(conditions) => patch({ conditions: conditions.filter((c) => c.attribute !== 'custom').map((c) => ({ attribute: c.attribute as CycleDraft['conditions'][number]['attribute'], field: '', operator: c.operator, values: c.values.map(String), subUnits: c.subUnits })) })} />
          : <p>{draft.conditions.length === 0 ? t('perf.eligibility.everyone') : t('perf.eligibility.count', { count: draft.conditions.length })}</p>}
      </section>
      <div className="erp-row erp-wrap">
        {!closed && canManage && <Button variant="primary" isPending={save.isPending} onPress={submit}>{t('perf.save')}</Button>}
        {actions.map((a) => (
          <Button key={a} variant={a === 'close' ? 'danger' : 'secondary'} isDisabled={dirty || !canManage} onPress={() => setConfirming(a)}>{t(`perf.cycle.action.${a}` as MessageKey)}</Button>))}
        {cycle && dirty && actions.length > 0 && <span className="erp-small erp-muted">{t('perf.cycle.saveFirst')}</span>}
      </div>
      {confirming && (
        <Dialog title={t(`perf.cycle.confirm.${confirming}.title` as MessageKey)} isOpen onOpenChange={(o) => { if (!o) setConfirming(null); }}
          actions={(close) => <>
            <Button variant="quiet" onPress={close}>{t('perf.cancel')}</Button>
            <Button variant={confirming === 'close' ? 'danger' : 'primary'} isPending={act.isPending} onPress={() => act.mutate(confirming)}>{t(`perf.cycle.confirm.${confirming}.ok` as MessageKey)}</Button>
          </>}>
          <p>{t(`perf.cycle.confirm.${confirming}.body` as MessageKey, { name: cycle?.name ?? '' })}</p>
          {confirming !== 'close' && neverShown && <Banner tone="warning" title={t('perf.minimum.notSet')}>{t('perf.minimum.notSet.body')}</Banner>}
        </Dialog>)}
    </div>
  );
}
