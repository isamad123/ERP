// What the announcement, poll and survey screens share (slice S1.72f): the refusal in the server's words, dates and numbers, the audience editor (the policy assignments'
// rule editor, the same rule language the server applies) and the confirm dialog of an action that cannot be taken back.
import { useCallback } from 'react';
import { useQueryClient, type QueryKey } from '@tanstack/react-query';
import { Banner, Button, Dialog, SelectField, useToast } from '@erp/ui';
import { formatDate, formatDecimal, formatInteger, useLocaleSettings, useText } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import type { PolicyType } from '../../api/policies';
import type { RuleConditions } from '../../api/engagement';
import { useAnswerWords, useChange } from '../../app/answer';
import { useShell } from '../../shell/context';
import { RuleEditor } from '../hr/policy-assignments';
import { useTypes } from '../hr/policies-common';
import { toInputs, type DraftCondition } from '../hr/policies-model';
import { useCompanyChoice } from './live-parts';
import './engagement-messages';
import './engagement.css';

export const ENGAGEMENT_KEY = ['hrm', 'engagement'] as const;
const ATTRIBUTES: PolicyType['attributes'] = ['unit', 'location', 'branch', 'grade', 'employee_type'];

export function useRefusal(): (error: unknown) => string {
  const { t, server } = useText();
  return useCallback((error: unknown) => {
    if (!(error instanceof ApiProblem)) return t('eng.error.generic');
    if (error.status === 0) return t('eng.error.network');
    if (error.status === 404) return t('eng.error.gone');
    const key = Object.values(error.fieldErrors)[0]?.[0] ?? error.key;
    return server(key) ?? server(error.key) ?? t('eng.error.generic');
  }, [t, server]);
}

export function useFormat() {
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  return {
    lang, timeZone,
    day: (at: string | null | undefined) => (at ? formatDate(at, lang, timeZone, numbers) : ''),
    /** A plain calendar day (yyyy-mm-dd): no time zone may move it. */
    date: (day: string | null | undefined) => (day ? formatDate(`${day}T12:00:00Z`, lang, 'UTC', numbers) : ''),
    count: (n: number) => formatInteger(n, numbers),
    exact: (value: string) => formatDecimal(value, numbers),
  };
}

export function useCompanyField() {
  const { t } = useText();
  const { company, setCompany, options } = useCompanyChoice();
  return { company, field: options.length > 1 ? <SelectField label={t('eng.company')} options={options} value={company} onChange={setCompany} /> : null };
}

export const draftsOf = (rule: RuleConditions | null | undefined): DraftCondition[] =>
  (rule?.conditions ?? []).map((c) => ({ attribute: c.attribute as DraftCondition['attribute'], field: c.field ?? '', operator: c.operator as DraftCondition['operator'], values: c.values as DraftCondition['values'], subUnits: !!c.subUnits }));

export const conditionsOf = (drafts: DraftCondition[]): NonNullable<RuleConditions['conditions']> =>
  (toInputs([{ key: 'rule', policyId: '', precedence: 1, conditions: drafts }])[0]?.rule.conditions ?? []) as NonNullable<RuleConditions['conditions']>;

export function AudienceField({ legend, companyId, conditions, onChange }: { legend: string; companyId: string; conditions: DraftCondition[]; onChange: (c: DraftCondition[]) => void }) {
  const types = useTypes();
  const names = { records: {}, customFields: [], employeeTypes: types.data?.employeeTypes ?? [] };
  return (
    <fieldset className="erp-fieldset">
      <legend className="erp-label">{legend}</legend>
      <RuleEditor type={{ attributes: ATTRIBUTES } as PolicyType} companyId={companyId} names={names} conditions={conditions} error={null} onChange={onChange} />
    </fieldset>
  );
}

/** Asks before an action that cannot be taken back (publish, withdraw, open, close) and shows a refusal in place. */
export function Confirm<T>({ title, text, confirm, send, done, invalidate, onClose }: {
  title: string; text: string; confirm: string; send: () => Promise<T>; done: string; invalidate: QueryKey; onClose: () => void;
}) {
  const { t } = useText();
  const { writable } = useShell();
  const toast = useToast();
  const client = useQueryClient();
  const words = useAnswerWords(t('eng.error.generic'));
  const reread = () => client.invalidateQueries({ queryKey: invalidate });
  const change = useChange(words, reread);
  const run = () => void change.run(send, async () => { toast.success(done); await reread(); onClose(); });
  return (
    <Dialog title={title} isOpen onOpenChange={(open) => { if (!open && !change.busy) onClose(); }} role="alertdialog"
      actions={(close) => (<>
        <Button variant="quiet" isDisabled={change.busy} onPress={close}>{t('eng.cancel')}</Button>
        <Button variant="primary" isPending={change.busy} isDisabled={!writable} onPress={run}>{confirm}</Button>
      </>)}>
      {change.problem && <Banner tone="danger" title={change.problem}>{null}</Banner>}
      <p>{text}</p>
    </Dialog>
  );
}
