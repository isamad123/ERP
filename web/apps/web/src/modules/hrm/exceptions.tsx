// The attendance exception queue (slice S1.30a Build item 4; FR-HRM-ATT-11): open exceptions of the signed-in person's scope with filters by kind and age,
// the age of each, and "Ask for a correction" which opens the correction form for that day. Device punches that belong to nobody yet are counted here
// and handled on the device screen (S1.27b). S1.64c: a location exception of a phone punch shows its distance from the site, severity, review route and whether its
// review runs; holders of the evidence permission open the punch's evidence, and HR accepts or rejects an open one whose review does not run (the server refuses
// one whose review runs, in its own words).
import { useState } from 'react';
import { Link } from 'react-router';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, EmptyState, ErrorPanel, PageHeader, SelectField, Skeleton, TextField, useToast, ScrollRegion } from '@erp/ui';
import { formatDate, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { attendanceRequestsApi, type ExceptionRow } from '../../api/attendance-requests';
import { locationApi } from '../../api/location';
import { useShell } from '../../shell/context';
import { CorrectionDialog, useRefusal } from './requests-forms';
import { EvidenceDrawer, useLocationFormat, useLocationRefusal } from './location-parts';
import './requests-messages';

const KINDS = [
  'missing_in', 'missing_out', 'late', 'early', 'absent', 'unscheduled', 'odd_count', 'outside_tolerance',
  // S1.64b: location exceptions of phone punches.
  'outside_fence', 'accuracy_insufficient', 'location_unavailable', 'services_disabled', 'mock_suspected',
  'unrecognized_location', 'field_duty_outside', 'clock_skew', 'late_sync',
];
const STATUSES = ['open', 'regularized', 'accepted', 'rejected', 'closed'];

export default function ExceptionsScreen() {
  const { t } = useText();
  const { can, me, activeCompany, writable } = useShell();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const refusal = useRefusal();
  useDocumentTitle(t('exc.title'));
  const [company, setCompany] = useState<string>(activeCompany?.id ?? me.companies[0]?.id ?? '');
  const [kind, setKind] = useState('all');
  const [status, setStatus] = useState('open');
  const [age, setAge] = useState('');
  const [asking, setAsking] = useState<ExceptionRow | null>(null);
  const [evidence, setEvidence] = useState<string | null>(null);
  const [refused, setRefused] = useState<string | null>(null);
  const f = useLocationFormat();
  const locationRefusal = useLocationRefusal();
  const toast = useToast();
  const client = useQueryClient();
  const decide = useMutation({
    mutationFn: ({ row, decision }: { row: ExceptionRow; decision: 'accept' | 'reject' }) => locationApi.decide(row.id, decision, row.rowVersion),
    onMutate: () => setRefused(null),
    onSuccess: async (_, v) => { toast.success(t(v.decision === 'accept' ? 'loc.exc.accepted' : 'loc.exc.rejected')); await client.invalidateQueries({ queryKey: ['hrm', 'attendance-exceptions'] }); },
    onError: (e) => setRefused(locationRefusal(e)),
  });
  const minAge = /^\d{1,3}$/.test(age.trim()) ? age.trim() : '';
  const query = useQuery({
    queryKey: ['hrm', 'attendance-exceptions', company, kind, status, minAge],
    queryFn: ({ signal }) => attendanceRequestsApi.exceptions({ companyId: company, status, ...(kind !== 'all' ? { kind } : {}), ...(minAge ? { minAgeDays: minAge } : {}) }, signal),
    enabled: !!company && can('hrm.attendance_exceptions.read'),
  });
  if (!can('hrm.attendance_exceptions.read')) return <div className="erp-page"><PageHeader title={t('exc.title')} /><EmptyState title={t('exc.denied')} /></div>;
  const options = me.companies.map((c) => ({ id: c.id, label: c.name.en ?? c.code }));
  const data = query.data;
  const hasLocation = (data?.items ?? []).some((r) => !!r.eventId);
  return (
    <div className="erp-page">
      <PageHeader title={t('exc.title')} description={t('exc.description')} />
      <div className="erp-stack">
        {options.length > 1 && <SelectField label={t('exc.company')} options={options} value={company} onChange={setCompany} />}
        <SelectField label={t('exc.filter.status')} options={STATUSES.map((s) => ({ id: s, label: t(`exc.status.${s}` as MessageKey) }))} value={status} onChange={setStatus} />
        <SelectField label={t('exc.filter.kind')} options={[{ id: 'all', label: t('exc.filter.kind.all') }, ...KINDS.map((k) => ({ id: k, label: t(`exc.kind.${k}` as MessageKey) }))]} value={kind} onChange={setKind} />
        <TextField label={t('exc.filter.age')} value={age} onChange={setAge} inputMode="numeric" isCode maxLength={3} />
        {query.isPending && <Skeleton />}
        {query.isError && <ErrorPanel title={t('exc.loadError')} message={refusal(query.error)} />}
        {refused && <Banner tone="danger" title={refused} onDismiss={() => setRefused(null)}>{null}</Banner>}
        {data?.unmapped && data.unmapped.count > 0 && (
          <Banner tone="info" title={t('exc.unmapped', { count: data.unmapped.count })}>{can('hrm.attendance_devices.read') ? <Link to="/time/devices">{t('exc.unmapped.open')}</Link> : null}</Banner>
        )}
        {data && (data.items.length === 0 ? <EmptyState title={t('exc.empty')}>{t('exc.empty.body')}</EmptyState> : (
          <ScrollRegion label={t('exc.title')}>
            <table className="erp-table erp-pos-table">
              <thead><tr>
                <th scope="col">{t('exc.col.employee')}</th><th scope="col">{t('exc.col.day')}</th><th scope="col">{t('exc.col.kind')}</th><th scope="col">{t('exc.col.age')}</th>
                {hasLocation && <th scope="col">{t('loc.col.distance')}</th>}{hasLocation && <th scope="col">{t('loc.col.severity')}</th>}{hasLocation && <th scope="col">{t('loc.col.review')}</th>}
                <th scope="col">{t('exc.col.actions')}</th>
              </tr></thead>
              <tbody>{data.items.map((r) => (
                <tr key={r.id}>
                  <td><bdi>{r.employeeNo ?? ''}</bdi></td>
                  <td><bdi>{formatDate(`${r.workDate}T12:00:00Z`, lang, timeZone, numbers)}</bdi></td>
                  <td>{t(`exc.kind.${r.kind}` as MessageKey)}</td>
                  <td>{t('exc.age', { days: r.ageDays })}</td>
                  {hasLocation && <td>{!r.eventId ? '' : r.distanceM != null || !r.distanceBand ? f.metres(r.distanceM) : t(`loc.band.${r.distanceBand}` as MessageKey)}</td>}
                  {hasLocation && <td>{r.eventId && r.severity ? t(`loc.severity.${r.severity}` as MessageKey) : ''}</td>}
                  {hasLocation && <td>{r.eventId ? (<>
                    {r.review ? t(`loc.review.${r.review}` as MessageKey) : t('loc.review.none')}
                    {r.instanceId && r.status === 'open' ? <div className="erp-small erp-muted">{t('loc.exc.inReview')}</div> : null}
                  </>) : ''}</td>}
                  <td>
                    <div className="erp-row erp-wrap">
                      {r.status === 'open' && can('hrm.regularization_requests.create') && <Button variant="quiet" isDisabled={!writable} onPress={() => setAsking(r)}>{t('exc.ask')}</Button>}
                      {r.eventId && can('hrm.location_evidence.read') && <Button variant="quiet" onPress={() => setEvidence(r.eventId ?? null)}>{t('loc.exc.evidence', { employee: r.employeeNo ?? '' })}</Button>}
                      {r.eventId && r.status === 'open' && can('hrm.attendance_exceptions.decide') && (<>
                        <Button variant="secondary" isDisabled={!writable || decide.isPending} onPress={() => decide.mutate({ row: r, decision: 'accept' })}>{t('loc.exc.accept')}</Button>
                        <Button variant="danger" isDisabled={!writable || decide.isPending} onPress={() => decide.mutate({ row: r, decision: 'reject' })}>{t('loc.exc.reject')}</Button>
                      </>)}
                    </div>
                  </td>
                </tr>))}</tbody>
            </table>
          </ScrollRegion>
        ))}
        {data?.more && <p>{t('exc.more')}</p>}
      </div>
      {evidence && <EvidenceDrawer eventId={evidence} onClose={() => setEvidence(null)} />}
      {asking && <CorrectionDialog company={company} isOpen onOpenChange={(open) => { if (!open) setAsking(null); }} exceptionId={asking.id} workDate={asking.workDate} employmentId={asking.employmentId} />}
    </div>
  );
}
