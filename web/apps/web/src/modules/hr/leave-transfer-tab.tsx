// The leave side of a move to another company (slice S1.96, FR-XM-30): what the transfer did with each leave type and, for a type with no match by code, the type of the
// new company that takes the balance. The server works everything out and posts nothing until the choice is sent.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, EmptyState, ErrorPanel, ScrollRegion, SelectField, Skeleton, useToast } from '@erp/ui';
import { formatDate, formatDecimal, useLocaleSettings } from '@erp/i18n';
import { ApiProblem, requestJson } from '../../api/client';
import { useShell } from '../../shell/context';
import { useLedgerText, type LedgerKey } from '../hrm/leave-ledger-messages';

interface TransferItem { leaveTypeId: string; code: string; leaveYear: number; balance: number; choice: string; targetTypeId: string | null; status: string }
interface Transfer { lastDay: string; choice: string; items: TransferItem[]; afterLastDay: { code: string; date: string; kind: string; quantity: number; requestNo: string | null }[]; targets: { leaveTypeId: string; code: string; unit: string }[] }

export default function LeaveTransferPanel({ employmentId }: { employmentId: string }) {
  const { t, server } = useLedgerText();
  const { can, writable } = useShell();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const toast = useToast();
  const client = useQueryClient();
  const [chosen, setChosen] = useState<Record<string, string>>({});
  const path = `/api/hrm/employments/${employmentId}/leave-transfer`;
  const key = ['hrm', 'leave', 'transfer', employmentId];
  const q = useQuery({ queryKey: key, queryFn: ({ signal }) => requestJson<Transfer>('GET', path, { signal }), retry: false });
  const map = useMutation({
    mutationFn: () => requestJson<unknown>('POST', path, { body: { maps: Object.entries(chosen).filter(([, to]) => to).map(([from, to]) => ({ fromLeaveTypeId: from, toLeaveTypeId: to })) } }),
    onSuccess: async () => { setChosen({}); toast.success(t('lled.move.done')); await client.invalidateQueries({ queryKey: key }); },
  });
  const refusal = (e: unknown) => (e instanceof ApiProblem ? server(Object.values(e.fieldErrors)[0]?.[0] ?? e.key) ?? t('lled.move.error') : t('lled.move.error'));
  if (q.isPending) return <Skeleton lines={4} />;
  if (q.isError) {
    if (q.error instanceof ApiProblem && q.error.key === 'errors.hrm.leave.transfer.none') return <EmptyState title={t('lled.move.none')} />;
    return <ErrorPanel message={q.error instanceof ApiProblem && q.error.status === 403 ? t('lled.move.denied') : refusal(q.error)} />;
  }
  const d = q.data;
  const day = (v: string) => formatDate(v, locale === 'ur' ? 'ur' : 'en', timeZone, numbers);
  const known = ['posted', 'needs_mapping', 'negative_left', 'waiting_year_end', 'waiting_payroll'];
  const may = writable && can('hrm.leave_ledger.post') && d.items.some((i) => i.status === 'needs_mapping');
  const caption = t('lled.move.title');
  return (
    <section className="erp-stack" aria-label={caption}>
      <p>{t('lled.move.lastDay', { date: day(d.lastDay) })}</p>
      {d.items.length === 0 ? <EmptyState title={t('lled.move.nothing')} /> : (
        <ScrollRegion label={caption}>
          <table className="erp-table">
            <caption className="erp-visually-hidden">{caption}</caption>
            <thead><tr><th scope="col">{t('lled.move.type')}</th><th scope="col">{t('lled.move.year')}</th><th scope="col">{t('lled.move.balance')}</th><th scope="col">{t('lled.move.what')}</th><th scope="col">{t('lled.move.state')}</th><th scope="col">{t('lled.move.target')}</th></tr></thead>
            <tbody>{d.items.map((i) => (
              <tr key={`${i.leaveTypeId}-${i.leaveYear}`}>
                <th scope="row"><bdi>{i.code}</bdi></th><td className="erp-num">{i.leaveYear}</td><td className="erp-num">{formatDecimal(String(i.balance), numbers)}</td>
                <td>{t(`lled.move.choice.${i.choice}` as LedgerKey)}</td>
                <td>{known.includes(i.status) ? t(`lled.move.status.${i.status}` as LedgerKey) : <bdi>{i.status}</bdi>}</td>
                <td>{may && i.status === 'needs_mapping'
                  ? <SelectField label={t('lled.move.targetFor', { code: i.code })} options={d.targets.map((x) => ({ id: x.leaveTypeId, label: x.code }))} value={chosen[i.leaveTypeId] ?? null} onChange={(v) => setChosen({ ...chosen, [i.leaveTypeId]: v })} />
                  : <bdi>{d.targets.find((x) => x.leaveTypeId === i.targetTypeId)?.code ?? ''}</bdi>}</td>
              </tr>))}</tbody>
          </table>
        </ScrollRegion>)}
      {d.afterLastDay.length > 0 && (
        <Banner tone="warning" title={t('lled.move.after')}>
          <ul>{d.afterLastDay.map((a, n) => <li key={n}><bdi>{a.code}</bdi> · {day(a.date)} · {formatDecimal(String(a.quantity), numbers)}{a.requestNo && <> · <bdi>{a.requestNo}</bdi></>}</li>)}</ul>
        </Banner>)}
      {map.isError && <Banner tone="danger">{refusal(map.error)}</Banner>}
      {may && <div><Button variant="primary" isDisabled={!Object.values(chosen).some(Boolean)} isPending={map.isPending} onPress={() => map.mutate()}>{t('lled.move.send')}</Button></div>}
    </section>
  );
}
