// Pieces shared by the review screens (slice S1.49b; FR-HRM-PRF-04, FR-HRM-PRF-09, GHR-02): review type and status words, a person as number and name, and the cycle choice (newest first).
import { useMemo } from 'react';
import { useQuery } from '@tanstack/react-query';
import { SelectField, StatusChip, type Status } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { performanceApi, type Cycle, type ReviewType } from '../../api/performance';
import type { AssignmentStatus, Subject } from '../../api/reviews';
import { useFigure } from './performance-parts';
import './reviews.css';
import './reviews-messages';

export const REVIEWS = '/performance/reviews';

const KNOWN_TYPES: readonly string[] = ['self', 'manager', 'skip_level', 'peer', '360'];
const KNOWN_STATUS: readonly string[] = ['proposed', 'pending', 'in_progress', 'submitted', 'declined', 'cancelled', 'expired'];
const CHIP: Record<string, Status> = { proposed: 'pending', pending: 'pending', in_progress: 'info', submitted: 'approved', declined: 'rejected', cancelled: 'inactive', expired: 'inactive' };

/** The review types as words; a type the screen does not know is shown as the server sent it. */
export function useTypeText() {
  const { t } = useText();
  return (type: ReviewType | string): string => (KNOWN_TYPES.includes(type) ? t(`rev.type.${type}` as MessageKey) : type);
}

export function StatusWord({ status }: { status: AssignmentStatus | string }) {
  const { t } = useText();
  return <StatusChip status={CHIP[status] ?? 'info'} label={KNOWN_STATUS.includes(status) ? t(`rev.status.${status}` as MessageKey) : status} />;
}

/** "E-1 Mona Me" as one isolated run. */
export function Who({ person }: { person: Pick<Subject, 'employeeNo' | 'name'> }) {
  return <bdi>{`${person.employeeNo ?? ''} ${person.name ?? ''}`.trim()}</bdi>;
}

/** The company's cycles, newest first (by the period they cover). */
export function useCycleList(enabled: boolean) {
  const list = useQuery({ queryKey: ['hrm', 'performance', 'cycles'], queryFn: ({ signal }) => performanceApi.cycles(undefined, signal), enabled });
  const sorted = useMemo<Cycle[]>(() => [...(list.data ?? [])].sort((a, b) => b.periodStart.localeCompare(a.periodStart) || a.name.localeCompare(b.name)), [list.data]);
  return { list, sorted };
}

export function CyclePicker({ cycles, value, onChange }: { cycles: Cycle[]; value: string; onChange: (id: string) => void }) {
  const { t } = useText();
  return <SelectField label={t('perf.field.cycle')} value={value} onChange={onChange} options={cycles.map((c) => ({ id: c.id, label: c.name, detail: t(`perf.cycle.status.${c.status}` as MessageKey) }))} />;
}

/** Why the combined result of an anonymous kind is not shown: no smallest number is set, somebody is still asked, or too few have answered. How many answered or are still asked is never said (R-3571). */
export function useHeldBack() {
  const { t } = useText();
  const figure = useFigure();
  return (g: { minRespondents: number; waiting: boolean }) => g.minRespondents === 0 ? t('rev.min.notSet') : g.waiting ? t('rev.waiting') : t('rev.results.withheld', { min: figure(g.minRespondents) });
}
