// The timeline of an employment (slice S1.21b Build items 6 to 8; FR-HRM-EMP-11, -03, FR-XM-05, FR-XM-30): events newest first with what each changed (old and new value), the reason, who and when, a filter by kind,
// future events marked, an event another one replaced marked as replaced. "Change", "Transfer" and "Rehire" start from here, and "Correct" on an effective event opens a correction (never an edit in place).
// Who recorded an event is shown by name when the person lookup knows them. The server decides what is hidden (a job detail the role may not read is not in the answer).
import { lazy, Suspense, useMemo, useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { Banner, Button, EmptyState, ErrorPanel, ScrollRegion, SelectField, Skeleton, StatusChip } from '@erp/ui';
import { formatDateTime, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { employeesApi, type TimelineEvent } from '../../api/employees';
import { dayIn } from '../../shell/licence';
import { systemClock } from '../../session/clock';
import { useShell } from '../../shell/context';
import { kindsOf, plainValue, REFERENCE_FIELDS, timelineRows, type ChangedField } from './employee-timeline-model';
import { nameOf, useCompanyOptions, usePayGroups } from './employee-pickers';
import { useJobNames } from './employee-job-names';
import { sharesFromStored } from './employee-cost-model';
import { useDay, useRefusal } from './employees-common';
import './employee-changes-messages';
import './employees.css';

const ChangeDialog = lazy(() => import('./employee-change'));
const Moves = lazy(() => import('./employee-moves-lazy'));
const EventLetter = lazy(() => import('../hrm/letters-from-event')); // S1.99

/** The company's calendar day, from the person's time zone and the application clock. */
export function useToday(): string {
  const { timeZone } = useLocaleSettings();
  return dayIn(timeZone, systemClock.now());
}

export default function TimelineTab({ employmentId, companyId }: { employmentId: string; companyId: string }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const refusal = useRefusal();
  const today = useToday();
  const [kind, setKind] = useState('all');
  const [dialog, setDialog] = useState<null | { type: 'change' } | { type: 'correct'; event: TimelineEvent } | { type: 'transfer' } | { type: 'rehire' }>(null);
  const timeline = useQuery({ queryKey: ['hrm', 'timeline', employmentId, kind], queryFn: ({ signal }) => employeesApi.timeline(employmentId, kind === 'all' ? undefined : kind, signal) });
  const all = useQuery({ queryKey: ['hrm', 'timeline', employmentId, 'all'], queryFn: ({ signal }) => employeesApi.timeline(employmentId, undefined, signal), staleTime: 30_000 });
  const current = useQuery({ queryKey: ['hrm', 'as-of', employmentId, ''], queryFn: ({ signal }) => employeesApi.asOf(employmentId, undefined, signal) });
  const catalogue = useQuery({ queryKey: ['hrm', 'employment-catalogue'], queryFn: ({ signal }) => employeesApi.employmentCatalogue(signal), staleTime: 300_000 });
  const units = useCompanyOptions('units', companyId);
  const groups = usePayGroups(companyId);
  const branches = useCompanyOptions('branches', companyId);
  const jobName = useJobNames(companyId);
  const rows = useMemo(() => timelineRows(timeline.data?.items ?? [], today), [timeline.data, today]);
  // The old value of a field is worked out over every event, so a filter by kind never changes what an event says.
  const allRows = useMemo(() => new Map(timelineRows(all.data?.items ?? [], today).map((r) => [r.event.id, r])), [all.data, today]);
  const kindName = (code: string) => nameOf(catalogue.data?.kinds.find((k) => k.code === code)?.name, lang, code);
  const reasonName = (k: string, code: string) => nameOf(catalogue.data?.kinds.find((x) => x.code === k)?.reasons.find((r) => r.code === code)?.name, lang, code);
  const day = useDay();
  const value = (f: ChangedField, v: unknown): string => {
    if (v === null || v === undefined || v === '') return t('chg.timeline.none');
    const ref = REFERENCE_FIELDS[f.field];
    if (ref === 'unit') return units.options.find((o) => o.id === v)?.label ?? String(v);
    if (ref === 'branch') return branches.options.find((o) => o.id === v)?.label ?? String(v);
    if (ref === 'payGroup') return groups.may ? groups.nameOfGroup(String(v)) : t('chg.timeline.payGroup');
    if (ref === 'employment') return t('chg.timeline.manager');
    if (ref === 'grade' || ref === 'position' || ref === 'location') return jobName(ref, String(v)) ?? t('emp.value.hidden');
    if (f.field === 'cost_allocation') return sharesFromStored(v).map((s) => `${s.kind === 'department' ? jobName('unit', s.department) ?? t('emp.value.hidden') : s.centre} ${s.percent}%`).join(', ');
    if (f.field === 'is_acting') return t(v === true ? 'emp.value.yes' : 'emp.value.no');
    if (['expected_end_date', 'service_start_date', 'joining_date', 'confirmation_date'].includes(f.field)) return day(String(v));
    if (f.field === 'employee_type') return nameOf(catalogue.data?.employeeTypes.find((x) => x.code === v)?.name, lang, String(v));
    return plainValue(v);
  };
  const fieldName = (f: ChangedField) => { const key = `chg.field.${f.field}` as MessageKey; return t(key) === key ? f.field : t(key); };
  const status = current.data?.status ?? '';
  const live = ['pre_joining', 'active', 'on_notice'].includes(status);
  const canChange = can('hrm.employment_events.create', companyId) && writable && live;
  const kinds = kindsOf(all.data?.items ?? timeline.data?.items ?? []);
  if (timeline.isError && timeline.error instanceof ApiProblem && timeline.error.status === 403) return <EmptyState title={t('emp.section.denied')} />;
  return (
    <div className="erp-stack">
      <div className="erp-row erp-wrap">
        <h2 className="erp-emp-h3">{t('chg.timeline.title')}</h2>
        {canChange && <Button variant="secondary" onPress={() => setDialog({ type: 'change' })}>{t('chg.change.open')}</Button>}
        {can('hrm.employments.transfer', companyId) && writable && live && <Button variant="secondary" onPress={() => setDialog({ type: 'transfer' })}>{t('chg.transfer.open')}</Button>}
        {can('hrm.employments.create', companyId) && writable && ['separated', 'cancelled'].includes(status) && <Button variant="secondary" onPress={() => setDialog({ type: 'rehire' })}>{t('chg.rehire.open')}</Button>}
      </div>
      <SelectField label={t('chg.timeline.filter')} options={[{ id: 'all', label: t('emp.filter.any') }, ...kinds.map((k) => ({ id: k, label: kindName(k) }))]} value={kind} onChange={setKind} />
      {timeline.isPending && <Skeleton lines={4} />}
      {timeline.isError && !(timeline.error instanceof ApiProblem && timeline.error.status === 403) && <ErrorPanel title={t('emp.error.load')} message={refusal(timeline.error)} />}
      {timeline.isSuccess && (rows.length === 0 ? <EmptyState title={t('chg.timeline.empty')} /> : (
        <ScrollRegion label={t('chg.timeline.title')}>
          <ol className="erp-emp-timeline" aria-label={t('chg.timeline.title')}>
            {rows.map((r) => {
              const fields = allRows.get(r.event.id)?.fields ?? r.fields;
              const e = r.event;
              return (
                <li key={e.id} data-future={r.future}>
                  <div className="erp-row erp-wrap">
                    <strong>{kindName(e.kind)}</strong>
                    <span>{reasonName(e.kind, e.reasonCode)}</span>
                    <bdi>{day(e.effectiveDate)}</bdi>
                    {r.future && <StatusChip status="pending" label={t('chg.timeline.future')} />}
                    {e.status === 'pending_approval' && <StatusChip status="on_hold" label={t('chg.timeline.pending')} />}
                    {e.replacedBy && <StatusChip status="inactive" label={t('chg.timeline.replaced')} />}
                    {e.status === 'cancelled' && <StatusChip status="rejected" label={t('chg.timeline.cancelled')} />}
                  </div>
                  {fields.length > 0 && (
                    <dl className="erp-emp-changes">
                      {fields.map((f) => (
                        <div key={f.section + f.field}><dt>{fieldName(f)}</dt><dd><span className="erp-emp-old">{value(f, f.oldValue)}</span> → <strong>{value(f, f.newValue)}</strong></dd></div>
                      ))}
                    </dl>
                  )}
                  {e.notes && <p className="erp-muted">{e.notes}</p>}
                  <p className="erp-muted">{t('chg.timeline.recorded', { when: formatDateTime(e.createdAt, lang, timeZone, numbers) })}{e.correctsEventId ? ` · ${t('chg.timeline.corrects')}` : ''}</p>
                  {canChange && (e.status === 'effective' || e.status === 'approved') && !e.replacedBy && !['separation', 'salary_revision'].includes(e.kind) && <Button variant="quiet" onPress={() => setDialog({ type: 'correct', event: e })}>{t('chg.correct.open')}</Button>}
                  {can('hrm.employee_letters.create', companyId) && <Suspense fallback={null}><EventLetter event={e} employmentId={employmentId} companyId={companyId} /></Suspense>}
                </li>
              );
            })}
          </ol>
        </ScrollRegion>
      ))}
      {current.isError && <Banner tone="warning" title={t('emp.profile.headerError')}>{null}</Banner>}
      {dialog && current.data && (
        <Suspense fallback={null}>
          {(dialog.type === 'change' || dialog.type === 'correct') && <ChangeDialog employment={current.data} today={today} correcting={dialog.type === 'correct' ? dialog.event : null} onClose={() => setDialog(null)} />}
          {dialog.type === 'transfer' && <Moves kind="transfer" employment={current.data} onClose={() => setDialog(null)} />}
          {dialog.type === 'rehire' && <Moves kind="rehire" employment={current.data} onClose={() => setDialog(null)} />}
        </Suspense>
      )}
    </div>
  );
}
