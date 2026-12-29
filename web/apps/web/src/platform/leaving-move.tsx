// Moving a customer to another database server (slice G19, R-3379; FR-KRN-TEN-06): asked, approved by a platform administrator, started here; a move whose server stopped is ended here.
import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { Banner, Button, EmptyState, ErrorPanel, ScrollRegion, SelectField, Skeleton, TextAreaField } from '@erp/ui';
import type { MessageKey } from '@erp/i18n';
import { customersApi, movesApi } from './api';
import { StepDialog, useWords } from './leaving-parts';
import './leaving-messages';

export default function MoveTab({ code, status, can }: { code: string; status: string; can: (permission: string) => boolean }) {
  const { t, moment } = useWords();
  const [step, setStep] = useState<'ask' | 'start' | 'abort' | null>(null);
  const view = useQuery({ queryKey: ['platform', 'customer', code, 'move'], queryFn: ({ signal }) => movesApi.get(code, signal), refetchInterval: (q) => q.state.data?.run?.status === 'running' ? 2000 : false });
  const ended = view.data?.run?.endedAt ?? '';
  const history = useQuery({ queryKey: ['platform', 'customer', code, 'moves', ended], queryFn: ({ signal }) => movesApi.list(code, signal) });
  if (view.isPending) return <Skeleton lines={4} />;
  if (!view.data) return <ErrorPanel message={t('leave.loadError')} action={<Button variant="primary" onPress={() => { void view.refetch(); }}>{t('pcc.retry')}</Button>} />;
  const v = view.data;
  const running = v.run?.status === 'running';
  const may = can('platform.tenants.lifecycle') && !running;
  return (
    <div className="erp-stack">
      <h2>{t('leave.move.tab')}</h2>
      {v.cluster && <p>{t('leave.move.now', { cluster: v.cluster })}</p>}
      <p>{t('leave.move.intro')}</p>
      {running && <Banner tone="info">{t('leave.move.running')}</Banner>}
      {v.run?.status === 'succeeded' && <Banner tone="success">{t('leave.move.done')}</Banner>}
      {v.run?.status === 'failed' && !v.cutOff && <Banner tone="danger">{t('leave.move.failed', { code: v.run.error ?? '' })} {v.run.places?.length ? <bdi>{t('leave.stopped.where', { places: v.run.places.join(', ') })}</bdi> : null}</Banner>}
      {v.cutOff && <Banner tone="danger">{t('leave.move.cutOff')}</Banner>}
      {may && (
        <div className="erp-console-filter-actions erp-wrap">
          {v.cutOff ? <Button variant="danger" onPress={() => setStep('abort')}>{t('leave.move.abort')}</Button>
            : v.approvedTo ? <Button variant="primary" onPress={() => setStep('start')}>{t('leave.move.start', { cluster: v.approvedTo })}</Button>
              : status === 'active' && <Button variant="secondary" onPress={() => setStep('ask')}>{t('leave.move.ask')}</Button>}
        </div>
      )}
      <h3>{t('leave.move.history')}</h3>
      {history.isPending ? <Skeleton lines={2} /> : !history.data ? <ErrorPanel message={t('leave.loadError')} action={<Button variant="primary" onPress={() => { void history.refetch(); }}>{t('pcc.retry')}</Button>} /> : history.data.length === 0 ? <EmptyState title={t('leave.move.none')} /> : (
        <ScrollRegion label={t('leave.move.history')}>
          <table className="erp-table erp-table-stack">
            <caption className="erp-visually-hidden">{t('leave.move.history')}</caption>
            <thead><tr><th scope="col">{t('leave.move.col.when')}</th><th scope="col">{t('leave.move.col.way')}</th><th scope="col">{t('leave.move.col.state')}</th></tr></thead>
            <tbody>{history.data.map((m) => (
              <tr key={m.id}>
                <th scope="row">{moment(m.startedAt)}</th>
                <td><bdi className="erp-code">{m.fromCluster}</bdi>, <bdi className="erp-code">{m.toCluster}</bdi></td>
                <td>{t(`leave.move.state.${m.status}` as MessageKey)}{m.failureCode && <> (<bdi className="erp-code">{m.failureCode}</bdi>)</>}{m.status === 'switched' && <><br /><span className="erp-muted">{t('leave.move.kept', { database: m.fromDatabase })}</span></>}</td>
              </tr>
            ))}</tbody>
          </table>
        </ScrollRegion>
      )}
      {step === 'ask' && <AskForm code={code} from={v.cluster} onClose={() => setStep(null)} />}
      {step === 'start' && <StepDialog title={t('leave.move.start', { cluster: v.approvedTo ?? '' })} effect={t('leave.move.start.effect')} action={t('leave.move.start', { cluster: v.approvedTo ?? '' })} done={t('leave.move.running')} ready
        send={() => movesApi.start(code)} onClose={() => setStep(null)}>{null}</StepDialog>}
      {step === 'abort' && <ReasonForm title={t('leave.move.abort')} effect={t('leave.move.abort.effect')} done={t('leave.done')} send={(reason) => movesApi.abort(code, reason)} onClose={() => setStep(null)} />}
    </div>
  );
}

function AskForm({ code, from, onClose }: { code: string; from: string | null; onClose: () => void }) {
  const { t } = useWords();
  const [to, setTo] = useState('');
  const [reason, setReason] = useState('');
  const clusters = useQuery({ queryKey: ['platform', 'clusters'], queryFn: ({ signal }) => customersApi.clusters(signal) });
  const free = (clusters.data ?? []).filter((c) => c.name !== from && c.status === 'active' && c.databases < c.maxDatabases);
  return (
    <StepDialog title={t('leave.move.ask')} effect={t('leave.move.intro')} action={t('pcc.dialog.send')} done={t('leave.asked')} ready={to !== '' && Boolean(reason.trim())} send={() => movesApi.ask(code, to, reason.trim())} onClose={onClose}>
      {clusters.isPending ? <Skeleton lines={1} /> : clusters.isError ? <Banner tone="danger">{t('leave.loadError')}</Banner> : free.length === 0 ? <Banner tone="warning">{t('leave.move.noServer')}</Banner>
        : <SelectField label={t('leave.move.to')} value={to} onChange={(x) => setTo(x)} isRequired options={free.map((c) => ({ id: c.name, label: c.name }))} />}
      <TextAreaField label={t('pcc.dialog.reason')} help={t('pcc.dialog.reasonHelp')} value={reason} onChange={setReason} isRequired maxLength={500} />
    </StepDialog>
  );
}

function ReasonForm({ title, effect, done, send, onClose }: { title: string; effect: string; done: string; send: (reason: string) => Promise<unknown>; onClose: () => void }) {
  const { t } = useWords();
  const [reason, setReason] = useState('');
  return (
    <StepDialog title={title} effect={effect} action={title} done={done} ready={Boolean(reason.trim())} send={() => send(reason.trim())} onClose={onClose}>
      <TextAreaField label={t('pcc.dialog.reason')} help={t('pcc.dialog.reasonHelp')} value={reason} onChange={setReason} isRequired maxLength={500} />
    </StepDialog>
  );
}
