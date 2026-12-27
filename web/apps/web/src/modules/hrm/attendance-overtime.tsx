// Overtime (slice S1.89a; FR-HRM-ATT-12): a person's entries, claim overtime worked, ask before the day, and the state of one's requests. Approval stays in the
// approvals inbox; `/time/overtime/{id}` is the link an approval carries. The server applies the policy, the caps and the scope.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useParams, Link } from 'react-router';
import { parseDate, type CalendarDate } from '@internationalized/date';
import { Button, DateField, EmptyState, ScrollRegion, Skeleton, StatusChip, TextField, useToast } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { overtimeEntries, type OvertimeEntry } from '@erp/generated/api/hrm';
import { attendanceDaysApi, type MyRequest } from '../../api/attendance-days';
import { useShell } from '../../shell/context';
import { Frame, KEY, Loaded, ReasonDialog, useDay, usePerson, useRefusal } from './attendance-own';

const TONE = { calculated: 'inactive', submitted: 'pending', approved: 'approved', rejected: 'rejected', paid: 'approved', converted_to_comp_off: 'approved' } as const;

export default function OvertimeScreen() {
  const { t } = useText();
  const { can, writable } = useShell();
  const id = useParams()['*'] || undefined;
  const allowed = can('hrm.overtime_entries.read');
  const person = usePerson();
  const [asking, setAsking] = useState(false);
  const list = useQuery({
    queryKey: [...KEY, 'overtime', id ?? person.employmentId],
    queryFn: async () => (id ? [await overtimeEntries.get(id)] : (await overtimeEntries.list({ employmentId: person.employmentId as string, sort: '-workDate', limit: 200 })).items),
    enabled: allowed && (!!id || !!person.employmentId),
  });
  const mine = useQuery({ queryKey: [...KEY, 'requests'], queryFn: ({ signal }) => attendanceDaysApi.myRequests(signal), enabled: allowed, retry: false });
  const actions = can('hrm.overtime_entries.submit') && !!person.employmentId && !id
    ? <Button variant="primary" isDisabled={!writable} onPress={() => setAsking(true)}>{t('atd.ot.ask')}</Button> : undefined;
  return (
    <Frame title={t('atd.ot.title')} intro={t('atd.ot.intro')} allowed={allowed} actions={actions}>
      {id ? <p><Link to="/time/overtime">{t('atd.all')}</Link></p> : <div>{person.picker}</div>}
      {!id && !person.employmentId ? (person.ready ? <EmptyState title={t('atd.person.none')} /> : <Skeleton lines={6} />) : (
        <Loaded query={list}>{(rows) => <Rows rows={rows} mine={mine.data ?? []} />}</Loaded>
      )}
      {asking && person.employmentId && <Ask employmentId={person.employmentId} onClose={() => setAsking(false)} />}
    </Frame>
  );
}

function useDone() {
  const toast = useToast();
  const queryClient = useQueryClient();
  return async (message: string) => { toast.success(message); await queryClient.invalidateQueries({ queryKey: KEY }); };
}

function Rows({ rows, mine }: { rows: OvertimeEntry[]; mine: MyRequest[] }) {
  const { t } = useText();
  const { can, writable, me } = useShell();
  const day = useDay();
  const refusal = useRefusal();
  const done = useDone();
  const toast = useToast();
  const [claim, setClaim] = useState<OvertimeEntry | null>(null);
  const [problem, setProblem] = useState<string | null>(null);
  const send = useMutation({
    mutationFn: ({ id, reason }: { id: string; reason: string }) => attendanceDaysApi.claim(id, reason),
    onSuccess: async () => { setClaim(null); setProblem(null); await done(t('atd.sent')); },
    onError: (e) => setProblem(refusal(e)),
  });
  const withdraw = useMutation({
    mutationFn: (instanceId: string) => attendanceDaysApi.withdraw(instanceId, t('atd.withdraw.reason')),
    onSuccess: () => done(t('atd.withdrawn')),
    onError: (e) => toast.error(refusal(e)),
  });
  if (rows.length === 0) return <EmptyState title={t('atd.ot.empty')}>{t('atd.ot.empty.body')}</EmptyState>;
  const minutes = (v: number | null) => (v === null ? '' : t('atd.minutes', { count: v }));
  return (
    <>
      <ScrollRegion className="erp-live-scroll" label={t('atd.ot.title')}><table className="erp-table erp-pos-table">
        <caption className="erp-visually-hidden">{t('atd.ot.title')}</caption>
        <thead><tr>
          <th scope="col">{t('atd.col.day')}</th><th scope="col">{t('atd.col.daytype')}</th><th scope="col">{t('atd.col.worked')}</th><th scope="col">{t('atd.col.asked')}</th>
          <th scope="col">{t('atd.col.approved')}</th><th scope="col">{t('atd.col.status')}</th><th scope="col">{t('atd.col.actions')}</th>
        </tr></thead>
        <tbody>{rows.map((r) => {
          const state = mine.find((m) => m.id === r.workflowInstanceId)?.status;
          const sentBack = r.status === 'submitted' && state === 'returned';
          const own = state === 'running' || state === 'returned' || r.updatedBy === me.userId;
          return (
            <tr key={r.id}>
              <th scope="row"><bdi>{day(r.workDate)}</bdi></th>
              <td>{t(`atd.daytype.${r.dayType}` as MessageKey)}</td>
              <td>{minutes(r.minutes)}</td><td>{minutes(r.requestedMinutes)}</td><td>{minutes(r.approvedMinutes)}</td>
              <td><StatusChip status={TONE[r.status]} label={sentBack ? t('atd.state.returned') : t(`atd.ot.status.${r.status}` as MessageKey)} /></td>
              <td>
                {can('hrm.overtime_entries.submit') && ((r.status === 'calculated' && r.minutes > 0) || (sentBack && r.requestedMinutes === null))
                  && <Button variant="quiet" isDisabled={!writable} onPress={() => { setProblem(null); setClaim(r); }}>{sentBack ? t('atd.again') : t('atd.ot.claim')}</Button>}
                {r.status === 'submitted' && own && r.workflowInstanceId && <Button variant="quiet" isDisabled={!writable || withdraw.isPending} onPress={() => withdraw.mutate(r.workflowInstanceId as string)}>{t('atd.withdraw')}</Button>}
              </td>
            </tr>
          );
        })}</tbody>
      </table></ScrollRegion>
      {claim && <ReasonDialog title={t('atd.ot.claim.title', { day: day(claim.workDate) })} sending={send.isPending} error={problem} onClose={() => setClaim(null)} send={(reason) => send.mutate({ id: claim.id, reason })} />}
    </>
  );
}

function Ask({ employmentId, onClose }: { employmentId: string; onClose: () => void }) {
  const { t } = useText();
  const refusal = useRefusal();
  const done = useDone();
  const [date, setDate] = useState<CalendarDate | null>(null);
  const [minutes, setMinutes] = useState('');
  const [problem, setProblem] = useState<string | null>(null);
  const count = /^\d{1,4}$/.test(minutes.trim()) ? Number(minutes.trim()) : 0;
  const send = useMutation({
    mutationFn: (reason: string) => attendanceDaysApi.requestOvertime({ employmentId, workDate: date?.toString() ?? '', minutes: count, reason }),
    onSuccess: async () => { onClose(); await done(t('atd.sent')); },
    onError: (e) => setProblem(refusal(e)),
  });
  return (
    <ReasonDialog title={t('atd.ot.ask')} sending={send.isPending} error={problem} ready={date !== null && count > 0} onClose={onClose} send={(reason) => send.mutate(reason)}>
      <DateField label={t('atd.ot.day')} isRequired value={date} onChange={(v) => setDate(v ? parseDate(v.toString()) : null)} />
      <TextField label={t('atd.ot.minutes')} isRequired value={minutes} onChange={setMinutes} inputMode="numeric" maxLength={4} isCode />
    </ReasonDialog>
  );
}
