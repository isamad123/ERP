// Pickers of the performance screens (slice S1.49a): an employee of the company (the one employee picker, gap part G2) and an organisation unit of the company.
import { useMemo } from 'react';
import { useQuery } from '@tanstack/react-query';
import { type Option } from '@erp/ui';
import { useLocaleSettings } from '@erp/i18n';
import { nameOf, type Names } from '../../api/workflow';
import { everyRow } from '../../api/every-page';
import { EmployeePicker } from '../hr/employee-pickers';
import { RecordPicker } from '../organization/org-record-picker';

export function EmploymentPicker({ companyId, label, help, error, value, onChange, isRequired }: {
  companyId: string; label: string; help?: string; error?: string | null; value: Option | null; onChange: (option: Option | null) => void; isRequired?: boolean;
}) {
  return <EmployeePicker label={label} mode="employment" listsOnOpen companyId={companyId} {...(help ? { help } : {})} error={error ?? null} {...(isRequired ? { isRequired } : {})} value={value} onChange={onChange} />;
}

/** The organisation units of a company as options (code and name). */
export const useUnits = (companyId: string, enabled = true): Option[] => useUnitList(companyId, enabled).units;

/** The units with the word that they could not be loaded, for a page that must not offer a short list as if it were whole. */
export function useUnitList(companyId: string, enabled = true): { units: Option[]; failed: boolean; retry: () => void } {
  const { locale } = useLocaleSettings();
  const list = useQuery({
    queryKey: ['hrm', 'policy-records', 'unit', companyId],
    queryFn: () => everyRow<{ id: string; code: string; nameI18n: Names }>(`/api/org/org-units?companyId=${encodeURIComponent(companyId)}&sort=code`),
    enabled: enabled && !!companyId, staleTime: 60_000,
  });
  const units = useMemo(() => (list.data ?? []).map((r) => ({ id: r.id, label: nameOf(r.nameI18n, locale) || r.code, detail: r.code })), [list.data, locale]);
  return { units, failed: list.isError && !list.data, retry: () => { void list.refetch(); } };
}

export function UnitPicker({ companyId, label, value, onChange, error }: { companyId: string; label: string; value: string; onChange: (id: string) => void; error?: string | null }) {
  const options = useUnits(companyId);
  return <RecordPicker label={label} options={options} value={value || null} onChange={onChange} error={error ?? null} />;
}
