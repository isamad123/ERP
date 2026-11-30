// Pickers of the performance screens (slice S1.49a): an employment by its number (the company's current employments, filtered as the person types) and an organisation unit of the company.
import { useCallback, useMemo } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { ComboBoxField, SelectField, type Option } from '@erp/ui';
import { useLocaleSettings } from '@erp/i18n';
import { requestJson } from '../../api/client';
import { policiesApi } from '../../api/policies';
import { nameOf, type Names } from '../../api/workflow';

export function EmploymentPicker({ companyId, label, help, error, value, onChange, isRequired }: {
  companyId: string; label: string; help?: string; error?: string | null; value: Option | null; onChange: (option: Option | null) => void; isRequired?: boolean;
}) {
  const queryClient = useQueryClient();
  const search = useCallback(async (text: string): Promise<Option[]> => {
    const list = await queryClient.fetchQuery({ queryKey: ['hrm', 'policy-employments', companyId], queryFn: () => policiesApi.employments(companyId), staleTime: 60_000 });
    const needle = text.trim().toLowerCase();
    return list.filter((e) => needle === '' || e.employeeNo.toLowerCase().includes(needle)).slice(0, 50).map((e) => ({ id: e.id, label: e.employeeNo }));
  }, [queryClient, companyId]);
  return <ComboBoxField label={label} {...(help ? { help } : {})} error={error ?? null} {...(isRequired ? { isRequired } : {})} search={search} value={value} onChange={onChange} />;
}

/** The organisation units of a company as options (code and name). */
export function useUnits(companyId: string, enabled = true): Option[] {
  const { locale } = useLocaleSettings();
  const list = useQuery({
    queryKey: ['hrm', 'policy-records', 'unit', companyId],
    queryFn: async () => (await requestJson<{ items: { id: string; code: string; nameI18n: Names }[] }>('GET', `/api/org/org-units?companyId=${encodeURIComponent(companyId)}&limit=200&sort=code`)).items,
    enabled: enabled && !!companyId, staleTime: 60_000,
  });
  return useMemo(() => (list.data ?? []).map((r) => ({ id: r.id, label: nameOf(r.nameI18n, locale) || r.code, detail: r.code })), [list.data, locale]);
}

export function UnitPicker({ companyId, label, value, onChange, error }: { companyId: string; label: string; value: string; onChange: (id: string) => void; error?: string | null }) {
  const options = useUnits(companyId);
  return <SelectField label={label} options={options} value={value || null} onChange={onChange} error={error ?? null} />;
}
