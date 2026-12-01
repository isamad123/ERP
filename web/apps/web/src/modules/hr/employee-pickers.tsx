// Small pickers of the employee screens (slice S1.21a): a date typed as day, month and year but held as an ISO text, lists of org units, branches and banks of one company, and a lookup of
// employees (a manager, or an existing person for a rehire). The lists are the generated reads, so what a person may pick is what they may read.
import { useCallback, useMemo } from 'react';
import { useQuery } from '@tanstack/react-query';
import { parseDate } from '@internationalized/date';
import { branches as branchApi, orgUnits as unitApi } from '@erp/generated/api/org';
import { banks as bankApi } from '@erp/generated/api/ref';
import { ComboBoxField, DateField, SelectField, type Option } from '@erp/ui';
import { useLocaleSettings } from '@erp/i18n';
import { employeesApi, type EmployeeRow } from '../../api/employees';
import './employees-messages';

/** A date field that holds an ISO text ("" when empty), so forms and drafts keep plain strings. */
export function IsoDateField({ label, value, onChange, error, isRequired }: { label: string; value: string; onChange: (iso: string) => void; error?: string | null; isRequired?: boolean }) {
  let parsed = null;
  try { parsed = value ? parseDate(value) : null; } catch { parsed = null; }
  return <DateField label={label} value={parsed} {...(error ? { error } : {})} {...(isRequired ? { isRequired } : {})} onChange={(v) => onChange(v ? v.toString() : '')} />;
}

export const nameOf = (names: Record<string, string> | null | undefined, lang: string, fallback: string) => names?.[lang] ?? names?.en ?? fallback;

/** Option lists for one company: org units, branches. Empty until a company is chosen. */
export function useCompanyOptions(kind: 'units' | 'branches', companyId: string): { options: Option[]; isPending: boolean } {
  const { locale } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const list = useQuery({
    queryKey: ['hrm', 'pick', kind, companyId],
    enabled: companyId !== '',
    queryFn: async () => (kind === 'units' ? (await unitApi.list({ companyId, isActive: true, limit: 200, sort: 'code' })).items : (await branchApi.list({ companyId, isActive: true, limit: 200, sort: 'code' })).items),
  });
  const options = useMemo(() => (list.data ?? []).map((x) => ({ id: x.id, label: nameOf(x.nameI18n, lang, x.code), detail: x.code })), [list.data, lang]);
  return { options, isPending: companyId !== '' && list.isPending };
}

export function useBankOptions(): Option[] {
  const { locale } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const list = useQuery({ queryKey: ['hrm', 'pick', 'banks'], queryFn: async () => (await bankApi.list({ limit: 200 })).items.filter((b) => b.isActive) });
  return useMemo(() => (list.data ?? []).map((b) => ({ id: b.id, label: nameOf(b.nameI18n, lang, b.code), detail: b.code })), [list.data, lang]);
}

export const personName = (r: EmployeeRow): string => [r.person?.firstName, r.person?.middleName, r.person?.lastName].filter((x) => x && x.trim() !== '').join(' ');

/** Looks employees up by name, number or title; the chosen option's id is the employment (a manager) or the person (a rehire). */
export function EmployeePicker({ label, mode, value, onChange, error, help, isRequired }: {
  label: string; mode: 'employment' | 'person'; value: Option | null; onChange: (option: Option | null) => void; error?: string | null; help?: string; isRequired?: boolean;
}) {
  const search = useCallback(async (text: string, signal: AbortSignal): Promise<Option[]> => {
    if (text.trim().length < 2) return [];
    const page = await employeesApi.list({ search: text.trim(), limit: 15 }, signal);
    return page.items.map((r) => ({ id: mode === 'person' ? r.personId : r.id, label: personName(r) || r.employeeNo, detail: `${r.employeeNo} · ${r.title ?? ''}`.replace(/ · $/, '') }));
  }, [mode]);
  return <ComboBoxField label={label} search={search} value={value} onChange={onChange} {...(error ? { error } : {})} {...(help ? { help } : {})} {...(isRequired ? { isRequired } : {})} />;
}

/** A select over a catalogue of codes with names in two languages. */
export function CatalogueSelect({ label, items, value, onChange, error, isRequired }: {
  label: string; items: { code: string; name: Record<string, string> }[]; value: string; onChange: (code: string) => void; error?: string | null; isRequired?: boolean;
}) {
  const { locale } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  return <SelectField label={label} options={items.map((i) => ({ id: i.code, label: nameOf(i.name, lang, i.code) }))} value={value} onChange={onChange} {...(error ? { error } : {})} {...(isRequired ? { isRequired } : {})} />;
}
