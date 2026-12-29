// Small pickers of the employee screens (slice S1.21a): a date typed as day, month and year but held as an ISO text, lists of org units, branches and banks of one company, and a lookup of
// employees (a manager, or an existing person for a rehire). The lists are the generated reads, so what a person may pick is what they may read.
import { useCallback, useMemo } from 'react';
import { useQuery } from '@tanstack/react-query';
import { parseDate } from '@internationalized/date';
import { branches as branchApi, orgUnits as unitApi } from '@erp/generated/api/org';
import { banks as bankApi } from '@erp/generated/api/ref';
import { payGroups as payGroupApi } from '@erp/generated/api/hrm';
import { Banner, ComboBoxField, DateField, SelectField, type Option } from '@erp/ui';
import { useLocaleSettings, useText } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { employeesApi, type EmployeeRow } from '../../api/employees';
import { everyPage } from '../../api/every-page';
import { directoryApi } from '../../api/talent';
import { useShell } from '../../shell/context';
import './employees-messages';

/** A date field that holds an ISO text ("" when empty), so forms and drafts keep plain strings. */
export function IsoDateField({ label, value, onChange, error, isRequired, help }: { label: string; value: string; onChange: (iso: string) => void; error?: string | null; isRequired?: boolean; help?: string }) {
  let parsed = null;
  try { parsed = value ? parseDate(value) : null; } catch { parsed = null; }
  return <DateField label={label} value={parsed} {...(error ? { error } : {})} {...(help ? { help } : {})} {...(isRequired ? { isRequired } : {})} onChange={(v) => onChange(v ? v.toString() : '')} />;
}

export const nameOf = (names: Record<string, string> | null | undefined, lang: string, fallback: string) => names?.[lang] ?? names?.en ?? fallback;

/** Option lists for one company: org units, branches. Empty until a company is chosen. */
export function useCompanyOptions(kind: 'units' | 'branches', companyId: string): { options: Option[]; isPending: boolean } {
  const { locale } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const list = useQuery({
    queryKey: ['hrm', 'pick', kind, companyId],
    enabled: companyId !== '',
    queryFn: () => everyPage<{ id: string; code: string; nameI18n?: Record<string, string> | null }>((page) => (kind === 'units' ? unitApi : branchApi).list({ companyId, isActive: true, sort: 'code', ...page })),
  });
  const options = useMemo(() => (list.data ?? []).map((x) => ({ id: x.id, label: nameOf(x.nameI18n, lang, x.code), detail: x.code })), [list.data, lang]);
  return { options, isPending: companyId !== '' && list.isPending };
}

/** The pay groups of a company the person may see; a switched-off group is only found by its id (an earlier change may name it). */
export function usePayGroups(companyId: string): { may: boolean; options: Option[]; nameOfGroup: (id: string) => string; isPending: boolean } {
  const { can } = useShell();
  const { locale } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const may = companyId !== '' && can('hrm.pay_groups.read', companyId);
  const list = useQuery({ queryKey: ['hrm', 'pick', 'pay-groups', companyId], enabled: may, queryFn: () => everyPage((page) => payGroupApi.list({ companyId, sort: 'code', ...page })) });
  return useMemo(() => {
    const all = (list.data ?? []).map((g) => ({ id: g.id, label: nameOf(g.nameI18n, lang, g.code), detail: g.code, isActive: g.isActive }));
    return { may, isPending: may && list.isPending, options: all.filter((g) => g.isActive).map(({ id, label, detail }) => ({ id, label, detail })), nameOfGroup: (id: string) => all.find((g) => g.id === id)?.label ?? id };
  }, [list.data, list.isPending, lang, may]);
}

const NO_GROUP = '__none';
/**
 * The pay group of a new employment or of a change (slice S1.87, R-2541): never required, and never silently missing. A new employment without one is said to be paid by nobody; a change says which group the
 * person is in now and leaves it when nothing is chosen. A correction keeps what the
 * earlier change recorded (`recorded`) unless another one is chosen, so it offers no way to take a group away, and names the recorded one also when it is switched off by now.
 */
export function PayGroupField({ companyId, value, onChange, error, fresh = false, present, recorded }: { companyId: string; value: string; onChange: (id: string) => void; error?: string | null; fresh?: boolean; present?: string | null; recorded?: string | undefined }) {
  const { t } = useText();
  const groups = usePayGroups(companyId);
  if (companyId === '') return null;
  if (!groups.may) return fresh && value === '' ? <p className="erp-muted">{t('emp.payGroup.denied')}</p> : null;
  const first: Option = recorded ? { id: recorded, label: groups.nameOfGroup(recorded) } : { id: NO_GROUP, label: t(fresh ? 'emp.payGroup.none' : 'emp.payGroup.keep') };
  return (
    <div className="erp-stack">
      <SelectField label={t('emp.field.payGroup')} options={[first, ...groups.options.filter((g) => g.id !== first.id)]} value={value || NO_GROUP} onChange={(v) => onChange(v === NO_GROUP ? '' : v)} error={error ?? null} isDisabled={groups.isPending}
        {...(fresh || recorded !== undefined || present === undefined ? {} : { help: present ? t('emp.payGroup.now', { group: groups.nameOfGroup(present) }) : t('emp.payGroup.nowNone') })} />
      {fresh && value === '' && !groups.isPending && <Banner tone="warning">{t(groups.options.length === 0 ? 'emp.payGroup.noGroups' : 'emp.payGroup.warning')}</Banner>}
    </div>
  );
}

export function useBankOptions(): Option[] {
  const { locale } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const list = useQuery({ queryKey: ['hrm', 'pick', 'banks'], queryFn: async () => (await everyPage((page) => bankApi.list(page))).filter((b) => b.isActive) });
  return useMemo(() => (list.data ?? []).map((b) => ({ id: b.id, label: nameOf(b.nameI18n, lang, b.code), detail: b.code })), [list.data, lang]);
}

export const personName = (r: EmployeeRow): string => [r.person?.firstName, r.person?.middleName, r.person?.lastName].filter((x) => x && x.trim() !== '').join(' ');

/**
 * The one employee picker (gap part G2): it asks the server as the person types, so anybody the caller's data scope covers can be found, however large the company is. It shows the name and the
 * number only. The chosen option's id is the employment (a manager) or the person (a rehire); its `detail` is the employee number where the label is a name (else the label is the number).
 */
export function EmployeePicker({ label, mode, value, onChange, error, help, isRequired, isDisabled, companyId, listsOnOpen = false, colleagues }: {
  label: string; mode: 'employment' | 'person'; value: Option | null; onChange: (option: Option | null) => void; error?: string | null; help?: string; isRequired?: boolean; isDisabled?: boolean;
  /** Only people of this company. */
  companyId?: string;
  /** Offer the first people by number before anything is typed, on the pages whose list always did. */
  listsOnOpen?: boolean;
  /** What a function answers to somebody who reads no employee records (it must not change between renders); without it the staff directory is asked. */
  colleagues?: (text: string, signal: AbortSignal) => Promise<Option[]>;
}) {
  const search = useCallback(async (text: string, signal: AbortSignal): Promise<Option[]> => {
    const term = text.trim();
    // The box shows the chosen person: looking again for that text would offer nobody else.
    if ((term.length < 2 && !(listsOnOpen && term === '')) || term === value?.label) return value ? [value] : [];
    let page;
    try { page = await employeesApi.list({ ...(term ? { search: term } : { sort: 'employeeNo' }), limit: 25, ...(companyId ? { companyId } : {}) }, signal); } catch (problem) {
      // A recruiter reads no employee records: colleagues are found in the staff directory (R-3266). It names employments only, so a person's record is not picked from it.
      if (mode !== 'employment' || !(problem instanceof ApiProblem) || problem.status !== 403) throw problem;
      if (term.length < 2) return [];
      if (colleagues) return colleagues(term, signal);
      return (await directoryApi.search(term, signal)).people.map((p) => ({ id: p.employmentId, label: p.name ?? p.employeeNo ?? p.title ?? '', ...(p.name && p.employeeNo ? { detail: p.employeeNo } : {}) })).filter((p) => p.label !== '');
    }
    return page.items.map((r) => ({ id: mode === 'person' ? r.personId : r.id, label: personName(r) || r.employeeNo, ...(personName(r) ? { detail: r.employeeNo } : {}) }));
  }, [mode, companyId, value, listsOnOpen, colleagues]);
  return <ComboBoxField label={label} search={search} value={value} onChange={onChange} {...(error ? { error } : {})} {...(help ? { help } : {})} {...(isRequired ? { isRequired } : {})} {...(isDisabled ? { isDisabled } : {})} />;
}

/** A select over a catalogue of codes with names in two languages. */
export function CatalogueSelect({ label, items, value, onChange, error, isRequired }: {
  label: string; items: { code: string; name: Record<string, string> }[]; value: string; onChange: (code: string) => void; error?: string | null; isRequired?: boolean;
}) {
  const { locale } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  return <SelectField label={label} options={items.map((i) => ({ id: i.code, label: nameOf(i.name, lang, i.code) }))} value={value} onChange={onChange} {...(error ? { error } : {})} {...(isRequired ? { isRequired } : {})} />;
}
