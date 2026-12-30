// What a bulk update may change on the new page (gap part G3, line B2; FR-HRM-EMP-12): the field, the picker of its new value and the value shown by name. The server's other fields (title, branch, work schedule,
// full-time share) stay on the positions tools.
import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { SelectField, type Option } from '@erp/ui';
import { useText } from '@erp/i18n';
import { employeesApi } from '../../api/employees';
import { RecordPicker } from '../organization/org-record-picker';
import { useShell } from '../../shell/context';
import { GradeField, PlaceField, PositionField } from './employee-job-fields';
import { useJobNames } from './employee-job-names';
import { EmployeePicker, personName, useCompanyOptions, usePayGroups } from './employee-pickers';

export type BulkFieldCode = 'pay_group_id' | 'org_unit_id' | 'manager_employment_id' | 'grade_id' | 'location_id' | 'position_id';

interface FieldInfo { code: BulkFieldCode; name: string; permission: string; kind: string; reason: string }
export const BULK_FIELDS: readonly FieldInfo[] = [
  { code: 'pay_group_id', name: 'payGroupId', permission: 'hrm.pay_groups.read', kind: 'transfer', reason: 'business_need' },
  { code: 'org_unit_id', name: 'orgUnitId', permission: 'org.org_units.read', kind: 'transfer', reason: 'business_need' },
  { code: 'manager_employment_id', name: 'managerEmploymentId', permission: 'hrm.employments.read', kind: 'transfer', reason: 'business_need' },
  { code: 'grade_id', name: 'gradeId', permission: 'hrm.grades.read', kind: 'grade_change', reason: 'regrading' },
  { code: 'location_id', name: 'locationId', permission: 'org.locations.read', kind: 'transfer', reason: 'business_need' },
  { code: 'position_id', name: 'positionId', permission: 'hrm.positions.read', kind: 'transfer', reason: 'business_need' },
];

/** The fields this person can choose the value of in this company. */
export function useBulkFields(companyId: string): readonly FieldInfo[] {
  const { can } = useShell();
  return BULK_FIELDS.filter((f) => can(f.permission, companyId));
}

export function BulkValuePicker({ field, companyId, value, onChange, asOf, error }: { field: BulkFieldCode; companyId: string; value: string; onChange: (v: string) => void; asOf: string; error?: string | null }) {
  const { t } = useText();
  const groups = usePayGroups(field === 'pay_group_id' ? companyId : '');
  const units = useCompanyOptions('units', field === 'org_unit_id' ? companyId : '');
  const [manager, setManager] = useState<Option | null>(null);
  switch (field) {
    case 'pay_group_id':
      return <SelectField label={t('emp.field.payGroup')} isRequired isDisabled={groups.isPending} options={groups.options} value={value || null} onChange={onChange} error={error ?? null} {...(!groups.isPending && groups.options.length === 0 ? { help: t('emp.payGroup.noGroups') } : {})} />;
    case 'org_unit_id':
      return <RecordPicker label={t('blk.newUnit')} isRequired isDisabled={units.isPending} options={units.options} value={value} onChange={onChange} error={error ?? null} />;
    case 'manager_employment_id':
      return <EmployeePicker label={t('emp.field.manager')} mode="employment" companyId={companyId} value={manager} onChange={(o) => { setManager(o); onChange(o?.id ?? ''); }} isRequired error={error ?? null} />;
    case 'grade_id':
      return <GradeField companyId={companyId} value={value} onChange={onChange} error={error ?? null} />;
    case 'location_id':
      return <PlaceField companyId={companyId} value={value} onChange={onChange} error={error ?? null} />;
    default:
      return <PositionField companyId={companyId} asOf={asOf} value={value} onChange={onChange} />;
  }
}

/** A stored value of a bulk update by name; the server's own words for a field the page does not offer. */
export function BulkValue({ field, value, companyId }: { field: string; value: string | null | undefined; companyId: string }) {
  const { t } = useText();
  const groups = usePayGroups(field === 'pay_group_id' ? companyId : '');
  const jobName = useJobNames(companyId, field === 'org_unit_id' || field === 'grade_id' || field === 'location_id' || field === 'position_id');
  const manager = useQuery({
    queryKey: ['hrm', 'bulk-value', 'manager', value ?? null], enabled: field === 'manager_employment_id' && !!value, retry: false,
    queryFn: async ({ signal }) => (await employeesApi.byIds([value ?? ''], signal)).items[0] ?? null,
  });
  if (!value) return <>{t(field === 'pay_group_id' ? 'emp.payGroup.none' : 'chg.timeline.none')}</>;
  if (field === 'pay_group_id') return groups.may ? <bdi>{groups.nameOfGroup(value)}</bdi> : <>{t('chg.timeline.payGroup')}</>;
  if (field === 'manager_employment_id') return <bdi>{manager.data ? personName(manager.data) || manager.data.employeeNo : t('emp.value.hidden')}</bdi>;
  const kind = field === 'org_unit_id' ? 'unit' : field === 'grade_id' ? 'grade' : field === 'location_id' ? 'location' : field === 'position_id' ? 'position' : null;
  return <bdi>{kind ? jobName(kind, value) ?? t('emp.value.hidden') : value}</bdi>;
}
