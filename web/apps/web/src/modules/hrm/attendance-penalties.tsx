// Late arrival and early leaving deductions of a month, with why, and asking for a waiver (slice S1.89a; FR-HRM-ATT-13). Approving a waiver stays in the
// approvals inbox; `/time/penalties/{id}` is the link an approval carries. The server decides who may ask. In a closed month the waiver becomes an adjustment, and what was given
// back since is asked for beside the list, because the deduction's own row no longer changes (G7, R-3760, R-3761).
import { Fragment, useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useParams, Link } from 'react-router';
import { Button, EmptyState, ScrollRegion, Skeleton, StatusChip, useToast } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { attendancePenalties, type AttendancePenalty } from '@erp/generated/api/hrm';
import { attendanceDaysApi, type ExplanationLine, type MyRequest } from '../../api/attendance-days';
import { useShell } from '../../shell/context';
import { Frame, KEY, Loaded, ReasonDialog, Why, useDay, useMonth, usePerson, useRefusal } from './attendance-own';

const TONE = { applied: 'pending', waived: 'approved', cancelled: 'inactive' } as const;

/** The month's rows: newest first, read page by page until the month is past. */
async function monthRows(employmentId: string, month: string): Promise<AttendancePenalty[]> {
  const found: AttendancePenalty[] = [];
  let after: string | null = null;
  for (;;) {
    const page: { items: AttendancePenalty[]; next: string | null } = await attendancePenalties.list({ employmentId, sort: '-workDate', limit: 100, ...(after ? { after } : {}) });
    found.push(...page.items.filter((r) => r.workDate.startsWith(month)));
    const last = page.items.at(-1);
    after = page.next;
    if (!after || !last || last.workDate.slice(0, 7) < month) return found;
  }
}

export default function PenaltiesScreen() {
  const { t } = useText();
  const { can } = useShell();
  const id = useParams()['*'] || undefined;
  const allowed = can('hrm.attendance_penalties.read');
  const person = usePerson();
  const month = useMonth();
  const list = useQuery({
    queryKey: [...KEY, 'penalties', id ?? person.employmentId, id ? '' : month.month],
    queryFn: async () => (id ? [await attendancePenalties.get(id)] : monthRows(person.employmentId as string, month.month)),
    enabled: allowed && (!!id || !!person.employmentId),
  });
  const mine = useQuery({ queryKey: [...KEY, 'requests'], queryFn: ({ signal }) => attendanceDaysApi.myRequests(signal), enabled: allowed, retry: false });
  return (
    <Frame title={t('atd.pen.title')} intro={t('atd.pen.intro')} allowed={allowed}>
      {id ? <p><Link to="/time/penalties">{t('atd.all')}</Link></p> : <div>{person.picker}{month.picker}</div>}
      {!id && !person.employmentId ? (person.ready ? <EmptyState title={t('atd.person.none')} /> : <Skeleton lines={6} />) : (
        <Loaded query={list}>{(rows) => <Rows rows={rows} mine={mine.data ?? []} />}</Loaded>
      )}
    </Frame>
  );
}

function Rows({ rows, mine }: { rows: AttendancePenalty[]; mine: MyRequest[] }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const day = useDay();
  const refusal = useRefusal();
  const toast = useToast();
  const queryClient = useQueryClient();
  const [open, setOpen] = useState<string | null>(null);
  const days = rows.map((r) => r.workDate).sort();
  const since = useQuery({
    queryKey: [...KEY, 'penalties-left', rows[0]?.employmentId, days[0], days.at(-1)],
    queryFn: ({ signal }) => attendanceDaysApi.penaltiesLeft(rows[0]?.employmentId ?? '', days[0] ?? '', days.at(-1) ?? '', signal), enabled: rows.length > 0, retry: false,
  });
  const [waive, setWaive] = useState<AttendancePenalty | null>(null);
  const [problem, setProblem] = useState<string | null>(null);
  const done = async (message: string) => { toast.success(message); await queryClient.invalidateQueries({ queryKey: KEY }); };
  const send = useMutation({
    mutationFn: ({ id, reason }: { id: string; reason: string }) => attendanceDaysApi.waive(id, reason),
    onSuccess: async () => { setWaive(null); setProblem(null); await done(t('atd.sent')); },
    onError: (e) => setProblem(refusal(e)),
  });
  const withdraw = useMutation({
    mutationFn: (instanceId: string) => attendanceDaysApi.withdraw(instanceId, t('atd.withdraw.reason')),
    onSuccess: () => done(t('atd.withdrawn')),
    onError: (e) => toast.error(refusal(e)),
  });
  if (rows.length === 0) return <EmptyState title={t('atd.pen.empty')}>{t('atd.pen.empty.body')}</EmptyState>;
  return (
    <>
      <ScrollRegion className="erp-live-scroll" label={t('atd.pen.title')}><table className="erp-table erp-pos-table">
        <caption className="erp-visually-hidden">{t('atd.pen.title')}</caption>
        <thead><tr>
          <th scope="col">{t('atd.col.day')}</th><th scope="col">{t('atd.col.kind')}</th><th scope="col">{t('atd.col.minutes')}</th><th scope="col">{t('atd.col.occurrence')}</th>
          <th scope="col">{t('atd.col.action')}</th><th scope="col">{t('atd.col.status')}</th><th scope="col">{t('atd.col.actions')}</th>
        </tr></thead>
        <tbody>{rows.map((r) => {
          const state = mine.find((m) => m.id === r.workflowInstanceId)?.status;
          const waiting = r.status === 'applied' && (state === 'running' || state === 'returned');
          const left = since.data?.items.find((x) => x.penaltyId === r.id)?.minutesLeft;
          const asked = !!since.data?.waiting.some((x) => x.workDate === r.workDate && x.kind === r.kind);
          const note = left === 0 ? t('atd.pen.back') : asked ? t('atd.pen.waiting') : left !== undefined ? t('atd.pen.lowered', { minutes: left })
            : since.isError ? t('atd.pen.leftUnknown') : r.status !== 'applied' || !r.workflowInstanceId ? null
            : state === 'returned' ? t('atd.state.returned') : state === 'running' ? t('atd.pen.waiting') : state === 'rejected' ? t('atd.pen.refused') : t('atd.pen.asked');
          return (
            <Fragment key={r.id}>
              <tr>
                <th scope="row"><bdi>{day(r.workDate)}</bdi></th>
                <td>{t(`atd.pen.kind.${r.kind}` as MessageKey)}</td>
                <td>{t('atd.minutes', { count: r.minutes })}</td>
                <td>{t('atd.number', { count: r.occurrence })}</td>
                <td>{t(`atd.pen.action.${r.action}` as MessageKey)}{r.action === 'leave' && r.leaveQuantity !== null && <> (<bdi>{String(r.leaveQuantity)}</bdi>)</>}</td>
                <td><StatusChip status={TONE[r.status]} label={t(`atd.pen.status.${r.status}` as MessageKey)} />{note && <div>{note}</div>}</td>
                <td>
                  <Button variant="quiet" aria-expanded={open === r.id} aria-label={t('atd.why.of', { day: day(r.workDate) })} onPress={() => setOpen(open === r.id ? null : r.id)}>{open === r.id ? t('atd.why.hide') : t('atd.why.show')}</Button>
                  {can('hrm.attendance_penalties.waive') && r.status === 'applied' && state !== 'running' && left !== 0 && !asked
                    && <Button variant="quiet" isDisabled={!writable} onPress={() => { setProblem(null); setWaive(r); }}>{state === 'returned' ? t('atd.again') : t('atd.pen.waive')}</Button>}
                  {waiting && <Button variant="quiet" isDisabled={!writable || withdraw.isPending} onPress={() => withdraw.mutate(r.workflowInstanceId as string)}>{t('atd.withdraw')}</Button>}
                </td>
              </tr>
              {open === r.id && <tr><td colSpan={7}><Why lines={[r.explanation as ExplanationLine]} />{r.waiverReason && <p>{t('atd.pen.reason')} <bdi>{r.waiverReason}</bdi></p>}</td></tr>}
            </Fragment>
          );
        })}</tbody>
      </table></ScrollRegion>
      {waive && <ReasonDialog title={t('atd.pen.waive.title', { day: day(waive.workDate) })} sending={send.isPending} error={problem} onClose={() => setWaive(null)} send={(reason) => send.mutate({ id: waive.id, reason })} />}
    </>
  );
}
