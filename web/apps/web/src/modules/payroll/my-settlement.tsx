// The employee's own final settlement (slice S1.43 Build item 6; FR-HRM-ONB-17, FR-HRM-PAY-27): its status, the last working day, their own net once approved, the statement and the
// full-and-final letter as they were issued, and the acknowledgement of both. Nobody else's settlement is ever shown here.
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, EmptyState, ErrorPanel, PageHeader, Skeleton, StatusChip, useToast, type Status } from '@erp/ui';
import { formatDateTime, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { settlementApi, type MySettlement } from '../../api/settlements';
import { useAmount, useDay } from './offcycle-support';
import { saveFile } from './payslips-support';
import { useRefusal } from './run-support';
import './settlements-messages';
import './runs.css';

const CHIP: Record<string, Status> = { draft: 'draft', calculated: 'pending', blocked: 'pending', submitted: 'pending', approved: 'approved', paid: 'active' };

export default function MySettlementScreen() {
  const { t } = useText();
  useDocumentTitle(t('stl.my.title'));
  return (
    <div className="erp-page erp-stack">
      <PageHeader title={t('stl.my.title')} description={t('stl.my.description')} />
      <OwnSettlements />
    </div>
  );
}

/** The settlements themselves, on this page and on the page of a person who left (G24). */
export function OwnSettlements() {
  const { t } = useText();
  const mine = useQuery({ queryKey: ['hrm', 'my-settlement'], queryFn: ({ signal }) => settlementApi.mine(signal) });
  if (mine.isPending) return <div><Skeleton lines={4} /><span className="erp-visually-hidden" role="status">{t('stl.loading')}</span></div>;
  if (mine.isError) {
    const denied = mine.error instanceof ApiProblem && mine.error.status === 403;
    return <ErrorPanel message={denied ? t('stl.denied') : t('stl.error')} action={denied ? undefined : <Button variant="secondary" onPress={() => { void mine.refetch(); }}>{t('stl.retry')}</Button>} />;
  }
  return mine.data.items.length === 0 ? <EmptyState title={t('stl.my.empty')} /> : <>{mine.data.items.map((s) => <OwnSettlement key={s.id} s={s} />)}</>;
}

function OwnSettlement({ s }: { s: MySettlement }) {
  const { t } = useText();
  const toast = useToast();
  const queryClient = useQueryClient();
  const refusal = useRefusal();
  const day = useDay();
  const amount = useAmount();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const ack = useMutation({
    mutationFn: () => settlementApi.acknowledge(s.id, s.rowVersion),
    onSuccess: async () => { toast.success(t('stl.my.acknowledged')); await queryClient.invalidateQueries({ queryKey: ['hrm', 'my-settlement'] }); },
  });
  const open = useMutation({ mutationFn: async (d: MySettlement['documents'][number]) => saveFile(await settlementApi.ownDocument(s.id, d.letterId), `${d.letterNo}.pdf`) });
  const failed = ack.error ?? open.error;
  return (
    <section className="erp-stack" aria-label={t('stl.my.section', { employee: s.employeeNo })}>
      {failed && <Banner tone="danger">{refusal(failed)}</Banner>}
      <dl className="erp-run-facts">
        <dt>{t('stl.col.status')}</dt><dd><StatusChip status={CHIP[s.status] ?? 'info'} label={t(`stl.my.status.${s.status}` as MessageKey)} /></dd>
        <dt>{t('stl.col.lastDay')}</dt><dd>{day(s.lastWorkingDay)}</dd>
        <dt>{t('stl.col.net')}</dt><dd>{s.netAmount === null ? t('stl.net.waiting') : amount(s.netAmount, s.currencyCode)}</dd>
        {s.acknowledgedAt && <><dt>{t('stl.my.acknowledgedAt')}</dt><dd>{formatDateTime(s.acknowledgedAt, locale === 'ur' ? 'ur' : 'en', timeZone, numbers)}</dd></>}
      </dl>
      {s.documents.length > 0 && (
        <ul>
          {s.documents.map((d) => (
            <li key={d.letterId}><Button variant="quiet" isDisabled={open.isPending} onPress={() => open.mutate(d)}>{t(d.letterType === 'settlement_statement' ? 'stl.my.statement' : 'stl.my.letter', { no: d.letterNo })}</Button></li>
          ))}
        </ul>
      )}
      {s.canAcknowledge && (
        <div className="erp-stack">
          <p>{t('stl.my.acknowledge.help')}</p>
          <Button variant="primary" isPending={ack.isPending} onPress={() => ack.mutate()}>{t('stl.my.acknowledge')}</Button>
        </div>
      )}
    </section>
  );
}
