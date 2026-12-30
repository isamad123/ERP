// My locations (slice S1.64c Build item 19; FR-HRM-ATT-63, -79, OFF-08): the signed-in person's own phone punches with the verdict of each, their own position while it is
// kept, whether a punch was sent later, and their location exceptions with the state of each review; a review sent back to them is answered with a new reason here.
// Only the person's own record: the server answers for the signed-in user's employment, never another's. Nothing is kept in browser storage.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { parseDate, type CalendarDate } from '@internationalized/date';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, DateField, Dialog, EmptyState, ErrorPanel, PageHeader, ScrollRegion, Skeleton, StatusChip, TextAreaField, useToast } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { locationApi, type OwnExceptionRow } from '../../api/location';
import { useShell } from '../../shell/context';
import { ExceptionChip, LOCATION_KEY, ResultChip, useLocationFormat, useLocationRefusal } from './location-parts';

const toDay = (v: unknown): CalendarDate | null => (v ? parseDate(String(v)) : null);

export default function MyLocationsScreen() {
  const { t } = useText();
  const { can } = useShell();
  useDocumentTitle(t('loc.my.title'));
  if (!can('hrm.attendance.punch')) return <div className="erp-page"><PageHeader title={t('loc.my.title')} /><EmptyState title={t('loc.my.denied')} /></div>;
  return (
    <div className="erp-page">
      <PageHeader title={t('loc.my.title')} description={t('loc.my.description')} />
      <div className="erp-stack">
        <MyPunches />
        <MyExceptions />
      </div>
    </div>
  );
}

function MyPunches() {
  const { t } = useText();
  const f = useLocationFormat();
  const refusal = useLocationRefusal();
  const [from, setFrom] = useState<CalendarDate | null>(null);
  const [to, setTo] = useState<CalendarDate | null>(null);
  const range = { from: from?.toString(), to: to?.toString() };
  const punches = useQuery({ queryKey: [...LOCATION_KEY, 'mine', range], queryFn: ({ signal }) => locationApi.myLocations(range.from, range.to, signal), gcTime: 0 });
  const data = punches.data;
  const caption = t('loc.my.punches');
  return (
    <section className="erp-stack" aria-labelledby="loc-my-punches">
      <h2 id="loc-my-punches">{caption}</h2>
      <div className="erp-row erp-loc-controls">
        <DateField label={t('loc.map.from')} value={from} onChange={(v) => setFrom(toDay(v))} />
        <DateField label={t('loc.map.to')} value={to} onChange={(v) => setTo(toDay(v))} />
      </div>
      {data && <p className="erp-muted" role="status">{t('loc.map.between', { from: f.day(data.from), to: f.day(data.to) })}</p>}
      {punches.isPending && <Skeleton lines={4} />}
      {punches.isError && <ErrorPanel title={t('loc.my.loadError')} message={refusal(punches.error)} />}
      {data && (data.items.length === 0 ? <EmptyState title={t('loc.my.empty')}>{t('loc.my.empty.body')}</EmptyState> : (
        <ScrollRegion className="erp-loc-scroll" label={caption}>
          <table className="erp-table erp-loc-table">
            <caption className="erp-visually-hidden">{caption}</caption>
            <thead><tr>
              <th scope="col">{t('loc.col.day')}</th><th scope="col">{t('loc.col.time')}</th><th scope="col">{t('loc.col.direction')}</th><th scope="col">{t('loc.col.result')}</th>
              <th scope="col">{t('loc.col.distance')}</th><th scope="col">{t('loc.col.where')}</th><th scope="col">{t('loc.col.sentLater')}</th><th scope="col">{t('loc.col.exception')}</th>
            </tr></thead>
            <tbody>{data.items.map((p) => (
              <tr key={p.eventId}>
                <th scope="row">{f.day(p.workDate)}</th>
                <td>{f.instant(p.capturedAt)}</td>
                <td>{p.direction ? t(`loc.direction.${p.direction}` as MessageKey) : ''}</td>
                <td><ResultChip result={p.result} atFieldDuty={p.atFieldDuty} /></td>
                <td className="erp-num">{f.metres(p.distanceM)}</td>
                <td>{p.position
                  ? <span dir="ltr">{`${f.coordinate(p.position.latitude)}, ${f.coordinate(p.position.longitude)}`}{p.position.accuracyM !== null ? ` ± ${f.metres(p.position.accuracyM)}` : ''}</span>
                  : <span className="erp-muted">{t('loc.evidence.notKept')}</span>}</td>
                <td>{p.syncedLater ? t('loc.my.sentLater', { at: f.instant(p.receivedAt) }) : t('loc.no')}</td>
                <td>{p.exception ? <ExceptionChip kind={p.exception.kind} status={p.exception.status} /> : ''}</td>
              </tr>))}</tbody>
          </table>
        </ScrollRegion>
      ))}
    </section>
  );
}

const REVIEW_STATUS: Record<string, 'pending' | 'approved' | 'rejected' | 'on_hold' | 'inactive'> = { running: 'pending', returned: 'on_hold', approved: 'approved', rejected: 'rejected', cancelled: 'inactive', failed: 'inactive' };

function MyExceptions() {
  const { t } = useText();
  const f = useLocationFormat();
  const { writable } = useShell();
  const refusal = useLocationRefusal();
  const [answering, setAnswering] = useState<OwnExceptionRow | null>(null);
  const list = useQuery({ queryKey: [...LOCATION_KEY, 'my-exceptions'], queryFn: ({ signal }) => locationApi.myExceptions(signal) });
  const caption = t('loc.my.exceptions');
  return (
    <section className="erp-stack" aria-labelledby="loc-my-exceptions">
      <h2 id="loc-my-exceptions">{caption}</h2>
      {list.isPending && <Skeleton lines={3} />}
      {list.isError && <ErrorPanel title={t('loc.my.exceptions.loadError')} message={refusal(list.error)} />}
      {list.data && (list.data.items.length === 0 ? <EmptyState title={t('loc.my.exceptions.empty')} /> : (
        <ScrollRegion className="erp-loc-scroll" label={caption}>
          <table className="erp-table erp-loc-table">
            <caption className="erp-visually-hidden">{caption}</caption>
            <thead><tr>
              <th scope="col">{t('loc.col.day')}</th><th scope="col">{t('loc.col.exception')}</th><th scope="col">{t('loc.col.severity')}</th><th scope="col">{t('loc.col.distance')}</th>
              <th scope="col">{t('loc.col.review')}</th><th scope="col">{t('loc.col.reviewStatus')}</th><th scope="col">{t('loc.evidence.reason')}</th><th scope="col">{t('loc.col.actions')}</th>
            </tr></thead>
            <tbody>{list.data.items.map((x) => (
              <tr key={x.id}>
                <th scope="row">{f.day(x.workDate)}</th>
                <td><ExceptionChip kind={x.kind} status={x.status} /></td>
                <td>{x.severity ? t(`loc.severity.${x.severity}` as MessageKey) : ''}</td>
                <td className="erp-num">{f.metres(x.distanceM)}</td>
                <td>{x.review ? t(`loc.review.${x.review}` as MessageKey) : ''}</td>
                <td>{x.reviewStatus ? <StatusChip status={REVIEW_STATUS[x.reviewStatus] ?? 'info'} label={t(`loc.reviewStatus.${x.reviewStatus}` as MessageKey)} /> : ''}</td>
                <td><bdi>{x.reason ?? ''}</bdi></td>
                <td>{x.status === 'open' && x.reviewStatus === 'returned' && <Button variant="secondary" isDisabled={!writable} onPress={() => setAnswering(x)}>{t('loc.my.answer')}</Button>}</td>
              </tr>))}</tbody>
          </table>
        </ScrollRegion>
      ))}
      {answering && <AnswerDialog row={answering} onClose={() => setAnswering(null)} />}
    </section>
  );
}

function AnswerDialog({ row, onClose }: { row: OwnExceptionRow; onClose: () => void }) {
  const { t } = useText();
  const toast = useToast();
  const refusal = useLocationRefusal();
  const client = useQueryClient();
  const [reason, setReason] = useState(row.reason ?? '');
  const send = useMutation({
    mutationFn: () => locationApi.resubmit(row.id, reason.trim(), row.rowVersion),
    onSuccess: async () => { toast.success(t('loc.my.answered')); await client.invalidateQueries({ queryKey: LOCATION_KEY }); onClose(); },
  });
  return (
    <Dialog title={t('loc.my.answer.title')} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => (<>
        <Button variant="quiet" onPress={close}>{t('loc.cancel')}</Button>
        <Button variant="primary" isPending={send.isPending} isDisabled={reason.trim() === ''} onPress={() => send.mutate()}>{t('loc.my.answer.send')}</Button>
      </>)}>
      {send.isError && <Banner tone="danger" title={refusal(send.error)}>{null}</Banner>}
      <p>{t('loc.my.answer.help')}</p>
      <TextAreaField label={t('loc.evidence.reason')} isRequired value={reason} onChange={setReason} maxLength={500} />
    </Dialog>
  );
}
