// Pieces shared by the talent and planning screens (slice S1.73e): the server's words for a refusal, the page frame with its denied state, the states of a query, the person pickers and the names of codes.
// The pickers only offer people the server already shows the caller: the team (line managers), the employee list (the caller's data scope) or the staff directory (colleagues of the own company).
import { useCallback, type ReactNode } from 'react';
import { useDocumentTitle } from '@erp/engine';
import { Button, ComboBoxField, EmptyState, ErrorPanel, PageHeader, Skeleton, type Option } from '@erp/ui';
import { formatDate, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { employeesApi } from '../../api/employees';
import { talentApi } from '../../api/talent';
import { teamApi } from '../../api/team';
import { personName } from '../hr/employee-pickers';
import './talent.css';
import './talent-messages';

export function useRefusal(): (error: unknown) => string {
  const { t, server } = useText();
  return (error) => {
    if (!(error instanceof ApiProblem)) return t('tal.error.generic');
    if (error.status === 0) return t('tal.error.network');
    const key = error.key ?? Object.values(error.fieldErrors)[0]?.[0] ?? error.errors[0];
    return (key ? server(key) : null) ?? t('tal.error.generic');
  };
}

/** The first server text of each refused field, by field name. */
export function useFieldErrors(): (error: unknown) => Record<string, string> {
  const { server } = useText();
  return (error) => (error instanceof ApiProblem ? Object.fromEntries(Object.entries(error.fieldErrors).map(([k, v]) => [k, server(v[0] ?? '') ?? v[0] ?? ''])) : {});
}

export const isForbidden = (error: unknown): boolean => error instanceof ApiProblem && error.status === 403;

export function Frame({ name, intro, allowed, actions, children }: { name: MessageKey; intro: MessageKey; allowed: boolean; actions?: ReactNode; children: ReactNode }) {
  const { t } = useText();
  useDocumentTitle(t(name));
  return (
    <div className="erp-page">
      <PageHeader title={t(name)} description={t(intro)} {...(allowed && actions ? { actions } : {})} />
      {allowed ? <div className="erp-stack">{children}</div> : <EmptyState title={t('tal.denied')}>{t('tal.denied.body')}</EmptyState>}
    </div>
  );
}

/** Loading, permission-denied and error states of one query; the children show the answer. */
export function Loaded<T>({ query, children }: { query: { isPending: boolean; isError: boolean; error: unknown; data: T | undefined; refetch: () => unknown }; children: (data: T) => ReactNode }) {
  const { t } = useText();
  const refusal = useRefusal();
  if (query.isError) {
    return isForbidden(query.error) ? <EmptyState title={t('tal.denied')}>{t('tal.denied.body')}</EmptyState>
      : <ErrorPanel title={t('tal.error.load')} message={refusal(query.error)} action={<Button onPress={() => { void query.refetch(); }}>{t('tal.retry')}</Button>} />;
  }
  if (query.data === undefined) return <Skeleton lines={6} />;
  return <>{children(query.data)}</>;
}

/** A date without a time (ISO text) as the person reads it. */
export function useDay(): (iso: string) => string {
  const { locale, numbers } = useLocaleSettings();
  return (iso) => formatDate(`${iso}T12:00:00Z`, locale === 'ur' ? 'ur' : 'en', 'UTC', numbers);
}

export const who = (p: { employeeNo?: string | null; name?: string | null }): string => `${p.employeeNo ?? ''} ${p.name ?? ''}`.trim();

export type PickFrom = 'employees' | 'team' | 'colleagues';

/**
 * A person lookup. `team` searches the caller's team and falls back to the employee list when the team portal is not theirs; `colleagues` searches the company's colleagues and falls back the same way when
 * that is closed to them. The chosen option's id is the employment.
 */
export function PersonPicker({ label, help, from, companyId, value, onChange, error, isRequired, isDisabled }: { label: string; help?: string; from: PickFrom; companyId?: string; value: Option | null; onChange: (option: Option | null) => void; error?: string | null; isRequired?: boolean; isDisabled?: boolean }) {
  const search = useCallback(async (text: string, signal: AbortSignal): Promise<Option[]> => {
    const term = text.trim();
    if (term.length < 2) return [];
    const employees = async () => (await employeesApi.list({ search: term, limit: 15, ...(companyId ? { companyId } : {}) }, signal)).items
      .map((r) => ({ id: r.id, label: personName(r) || r.employeeNo, detail: r.employeeNo }));
    try {
      if (from === 'team') return (await teamApi.members({ search: term, pageSize: 15 }, signal)).items.map((m) => ({ id: m.employmentId, label: m.name ?? m.employeeNo, detail: m.employeeNo }));
      if (from === 'colleagues') {
        // Gap part G2 (B55): the performance module's own colleague lookup, so the staff directory's licence is not needed.
        const found = await talentApi.colleagues(term, signal);
        if (found.enabled) return found.people.map((p) => ({ id: p.employmentId, label: p.name ?? p.employeeNo ?? '', detail: p.employeeNo ?? '' })).filter((p) => p.label !== '');
      }
      return await employees();
    } catch (problem) {
      if (from !== 'employees' && problem instanceof ApiProblem && (problem.status === 403 || problem.status === 404)) return employees();
      throw problem;
    }
  }, [from, companyId]);
  return <ComboBoxField label={label} search={search} value={value} onChange={onChange} {...(error ? { error } : {})} {...(isRequired ? { isRequired } : {})} {...(help ? { help } : {})} {...(isDisabled ? { isDisabled } : {})} />;
}
