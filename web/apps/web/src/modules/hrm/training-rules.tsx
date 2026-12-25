// The "Rules" tab (slice S1.50b; FR-HRM-LND-04): the mandatory training rules with their counts; HR can create, edit, switch off and apply a rule now. The "applies to" part is the same rule editor
// the policy assignments and review cycles use.
import { useMemo, useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { parseDate } from '@internationalized/date';
import { Banner, Button, DateField, Dialog, EmptyState, ErrorPanel, ScrollRegion, SelectField, Skeleton, StatusChip, TextField, useToast } from '@erp/ui';
import { formatInteger, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { learningApi } from '../../api/learning';
import { policiesApi, type RuleNames } from '../../api/policies';
import { trainingApi, type TrainingRule } from '../../api/training';
import { useShell } from '../../shell/context';
import { RuleEditor } from '../hr/policy-assignments';
import { nameIn } from './learning-model';
import { isForbidden, useLearningRefusal, useWhen } from './learning-parts';
import { RULE_ATTRIBUTES, type ConditionDraft } from './performance-model';
import { checkRule, emptyRule, ruleBody, ruleDraftOf, type RuleDraft } from './training-model';
import './learning.css';
import './training-messages';

export function RulesTab() {
  const { t } = useText();
  const { can, writable } = useShell();
  const { locale, numbers } = useLocaleSettings();
  const when = useWhen();
  const toast = useToast();
  const refusal = useLearningRefusal();
  const queryClient = useQueryClient();
  const [editing, setEditing] = useState<TrainingRule | 'new' | null>(null);
  const manage = can('hrm.mandatory_training_rules.manage');
  const list = useQuery({ queryKey: ['hrm', 'training', 'rules'], queryFn: ({ signal }) => trainingApi.rules({}, signal), placeholderData: (p) => p });
  const refresh = () => queryClient.invalidateQueries({ queryKey: ['hrm', 'training'] });
  const apply = useMutation({
    mutationFn: (r: TrainingRule) => trainingApi.applyRule(r.id),
    onSuccess: async (done) => { toast.success(t('trn.rules.applied', { created: formatInteger(done.created, numbers), completed: formatInteger(done.completed, numbers) })); await refresh(); },
    onError: (e) => toast.error(refusal(e)),
  });
  const deactivate = useMutation({
    mutationFn: (r: TrainingRule) => trainingApi.deactivateRule(r.id, r.rowVersion),
    onSuccess: async (done) => { toast.success(t('trn.rules.deactivated', { waived: formatInteger(done.waived, numbers) })); await refresh(); },
    onError: (e) => toast.error(refusal(e)),
  });
  return (
    <div className="erp-stack">
      {manage && <div className="erp-row erp-wrap"><Button variant="primary" isDisabled={!writable} onPress={() => setEditing('new')}>{t('trn.rules.new')}</Button></div>}
      {list.isPending && <Skeleton lines={6} />}
      {list.isError && <ErrorPanel title={t('trn.rules.error')} message={isForbidden(list.error) ? t('trn.denied.body') : refusal(list.error)} action={<Button onPress={() => { void list.refetch(); }}>{t('trn.retry')}</Button>} />}
      {list.data && list.data.length === 0 && <EmptyState title={t('trn.rules.empty')}>{t('trn.rules.empty.body')}</EmptyState>}
      {list.data && list.data.length > 0 && (
        <ScrollRegion label={t('trn.rules.title')}>
          <table className="erp-table erp-lrn-table">
            <caption className="erp-visually-hidden">{t('trn.rules.title')}</caption>
            <thead><tr>
              <th scope="col">{t('trn.rules.col.course')}</th><th scope="col">{t('trn.rules.col.applies')}</th><th scope="col">{t('trn.rules.col.due')}</th><th scope="col">{t('trn.rules.col.repeat')}</th>
              <th scope="col">{t('trn.rules.col.start')}</th><th scope="col">{t('trn.rules.col.counts')}</th><th scope="col">{t('trn.rules.col.status')}</th>
              {manage && <th scope="col"><span className="erp-visually-hidden">{t('trn.col.actions')}</span></th>}
            </tr></thead>
            <tbody>
              {list.data.map((r) => {
                const course = `${r.courseCode} ${nameIn(r.courseName, locale)}`.trim();
                const active = r.status === 'active';
                const n = r.appliesRule.conditions.length;
                return (
                  <tr key={r.id}>
                    <th scope="row"><bdi>{course}</bdi></th>
                    <td>{n === 0 ? t('trn.rules.everyone') : t('trn.rules.conditions', { count: formatInteger(n, numbers) })}</td>
                    <td>{formatInteger(r.dueWithinDays, numbers)}</td>
                    <td>{r.recurrenceMonths === null ? <span className="erp-muted">{t('trn.rules.noRepeat')}</span> : formatInteger(r.recurrenceMonths, numbers)}</td>
                    <td>{r.startsOn ? when.day(r.startsOn) : ''}</td>
                    <td>{t('trn.rules.counts', { due: formatInteger(r.counts.due, numbers), overdue: formatInteger(r.counts.overdue, numbers), completed: formatInteger(r.counts.completed, numbers), waived: formatInteger(r.counts.waived, numbers) })}</td>
                    <td><StatusChip status={active ? 'active' : 'inactive'} label={active ? t('trn.rules.active') : t('trn.rules.inactive')} /></td>
                    {manage && (
                      <td>
                        <div className="erp-row erp-wrap">
                          <Button variant="quiet" isDisabled={!writable} aria-label={t('trn.rules.edit.for', { course })} onPress={() => setEditing(r)}>{t('trn.rules.edit')}</Button>
                          {active && <Button variant="quiet" isDisabled={!writable} isPending={apply.isPending && apply.variables?.id === r.id} aria-label={t('trn.rules.apply.for', { course })} onPress={() => apply.mutate(r)}>{t('trn.rules.apply')}</Button>}
                          {active && <Button variant="quiet" isDisabled={!writable} isPending={deactivate.isPending && deactivate.variables?.id === r.id} aria-label={t('trn.rules.deactivate.for', { course })} onPress={() => deactivate.mutate(r)}>{t('trn.rules.deactivate')}</Button>}
                        </div>
                      </td>)}
                  </tr>);
              })}
            </tbody>
          </table>
        </ScrollRegion>)}
      {editing && <RuleDialog rule={editing === 'new' ? undefined : editing} onClose={() => setEditing(null)} />}
    </div>
  );
}

export function RuleDialog({ rule, onClose }: { rule?: TrainingRule | undefined; onClose: () => void }) {
  const { t } = useText();
  const { me, activeCompany } = useShell();
  const { locale } = useLocaleSettings();
  const toast = useToast();
  const refusal = useLearningRefusal();
  const queryClient = useQueryClient();
  const companyId = rule?.companyId ?? activeCompany?.id ?? me.defaultCompanyId ?? me.companies[0]?.id ?? '';
  const [draft, setDraft] = useState<RuleDraft>(() => (rule ? ruleDraftOf(rule) : emptyRule(companyId)));
  const [tried, setTried] = useState(false);
  const [message, setMessage] = useState<string | null>(null);
  const courses = useQuery({ queryKey: ['hrm', 'learning', 'courses'], queryFn: ({ signal }) => learningApi.courses(signal), enabled: !rule, staleTime: 60_000 });
  const names = useQuery({ queryKey: ['hrm', 'performance', 'rule-names'], queryFn: () => policiesApi.types(), staleTime: 60_000 });
  const ruleNames: RuleNames = useMemo(() => ({ records: {}, customFields: [], employeeTypes: names.data?.employeeTypes ?? [] }), [names.data]);
  const patch = (change: Partial<RuleDraft>) => setDraft((d) => ({ ...d, ...change }));
  const errors = tried ? checkRule(draft, !!rule) : {};
  const say = (key: string | undefined) => (key ? t(key as MessageKey) : null);
  const save = useMutation({
    mutationFn: () => (rule ? trainingApi.updateRule(rule.id, ruleBody(draft, rule.rowVersion)) : trainingApi.createRule(ruleBody(draft))),
    onSuccess: async (done) => {
      const created = (done as { created?: number } | undefined)?.created;
      toast.success(created === undefined ? t('trn.rules.saved') : t('trn.rules.created', { created }));
      await queryClient.invalidateQueries({ queryKey: ['hrm', 'training'] });
      onClose();
    },
    onError: (e) => setMessage(refusal(e)),
  });
  const submit = () => {
    setTried(true);
    if (Object.keys(checkRule(draft, !!rule)).length > 0) { setMessage(t('trn.fix')); return; }
    setMessage(null);
    save.mutate();
  };
  return (
    <Dialog title={rule ? t('trn.rule.title.edit') : t('trn.rule.title.new')} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => <>
        <Button variant="quiet" onPress={close}>{t('trn.cancel')}</Button>
        <Button variant="primary" isPending={save.isPending} onPress={submit}>{t('trn.rule.save')}</Button>
      </>}>
      {message && <Banner tone="danger" title={message}>{null}</Banner>}
      <div className="erp-lrn-fields">
        {rule
          ? <div className="erp-lrn-wide"><p><bdi>{rule.courseCode}</bdi> {nameIn(rule.courseName, locale)}</p></div>
          : <div className="erp-lrn-wide"><SelectField label={t('trn.rule.course')} isRequired placeholder={t('trn.rule.course.pick')} value={draft.courseId || null} onChange={(v) => patch({ courseId: v })} error={say(errors.course)}
            options={(courses.data ?? []).filter((c) => c.isActive).map((c) => ({ id: c.id, label: `${c.code} ${nameIn(c.nameI18n, locale)}`.trim() }))} /></div>}
        <TextField label={t('trn.rule.dueDays')} help={t('trn.rule.dueDays.help')} isRequired isCode inputMode="numeric" value={draft.dueDays} onChange={(v) => patch({ dueDays: v })} error={say(errors.dueDays)} />
        <TextField label={t('trn.rule.recurrence')} help={t('trn.rule.recurrence.help')} isCode inputMode="numeric" value={draft.recurrence} onChange={(v) => patch({ recurrence: v })} error={say(errors.recurrence)} />
        <DateField label={t('trn.rule.startsOn')} help={t('trn.rule.startsOn.help')} value={draft.startsOn ? parseDate(draft.startsOn) : null} onChange={(v) => patch({ startsOn: v ? v.toString() : '' })} error={say(errors.startsOn)} />
      </div>
      <section className="erp-stack" aria-label={t('trn.rule.applies')}>
        <h3>{t('trn.rule.applies')}</h3>
        <p className="erp-small erp-muted">{t('trn.rule.applies.help')}</p>
        <RuleEditor type={{ attributes: RULE_ATTRIBUTES }} companyId={draft.companyId} names={ruleNames} conditions={draft.conditions} error={null}
          onChange={(conditions) => patch({ conditions: conditions.filter((c) => c.attribute !== 'custom').map((c): ConditionDraft => ({ attribute: c.attribute as ConditionDraft['attribute'], field: '', operator: c.operator, values: c.values.map(String), subUnits: c.subUnits })) })} />
      </section>
    </Dialog>
  );
}
