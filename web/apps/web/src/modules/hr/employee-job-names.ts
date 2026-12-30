// The names behind the records a job names (gap lines A2 and B144): departments, grades, positions and places of work. Each list is read only when the person's role may read it; a record whose list
// cannot be read is shown as hidden, never as its internal number.
import { useMemo } from 'react';
import { useQuery } from '@tanstack/react-query';
import { positions as positionApi } from '@erp/generated/api/hrm';
import { locations as locationApi } from '@erp/generated/api/org';
import { useLocaleSettings } from '@erp/i18n';
import { useShell } from '../../shell/context';
import { everyPage } from '../../api/every-page';
import { nameOf, useCompanyOptions } from './employee-pickers';
import { useGradeOptions } from './positions-parts';

export type JobList = 'unit' | 'grade' | 'position' | 'location';

export function useJobNames(companyId: string, on = true): (kind: JobList, id: string) => string | null {
  const { can } = useShell();
  const { locale } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const units = useCompanyOptions('units', on && can('org.org_units.read', companyId) ? companyId : '');
  const grades = useGradeOptions(on && can('hrm.grades.read', companyId) ? companyId : null);
  const mayPositions = on && can('hrm.positions.read', companyId);
  const positions = useQuery({ queryKey: ['hrm', 'job-names', 'positions', companyId], enabled: mayPositions, staleTime: 60_000, queryFn: () => everyPage((page) => positionApi.list({ companyId, ...page })) });
  const mayPlaces = on && can('org.locations.read', companyId);
  const places = useQuery({ queryKey: ['hrm', 'job-names', 'locations', companyId], enabled: mayPlaces, staleTime: 60_000, queryFn: () => everyPage((page) => locationApi.list({ companyId, ...page })) });
  return useMemo(() => {
    const maps: Record<JobList, Map<string, string>> = {
      unit: new Map(units.options.map((o) => [o.id, o.label])),
      grade: new Map(grades.options.map((o) => [o.id, o.label])),
      position: new Map((positions.data ?? []).map((p) => [p.id, p.title || p.positionCode])),
      location: new Map((places.data ?? []).map((l) => [l.id, nameOf(l.nameI18n as Record<string, string>, lang, l.code)])),
    };
    return (kind: JobList, id: string) => maps[kind].get(id) ?? null;
  }, [units.options, grades.options, positions.data, places.data, lang]);
}
