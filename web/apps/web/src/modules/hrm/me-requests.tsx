// "My requests" (slice S1.26a Build items 2 and 3; FR-HRM-SSP-12, DOC-07): my service requests (a letter kind makes the letter request of S1.24, any other waits in HR's queue), the form to make one,
// and my change requests. A request can be cancelled while it is waiting; HR's own moves are in the queue below, shown only to people who may work it.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, Dialog, EmptyState, ErrorPanel, PageHeader, SelectField, Skeleton, StatusChip, TextAreaField, useToast, type Status } from '@erp/ui';
import { formatDate, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { meApi, type QueueItem, type ServiceKind, type ServiceRequest } from '../../api/me';
import { PROOF_OWNER } from '../../api/attendance-requests';
import { ProofPicker, UploadProgress, useProofUploads } from './proof-files';
import { RecordFiles } from './proof-files-record';
import './requests-messages';
import { useShell } from '../../shell/context';
import { MyChanges } from './me-profile';
import { labelOf, ME_KEY, useEmployment, useRefusal, FunctionGate } from './me-parts';

const TONE: Record<string, Status> = { submitted: 'pending', in_progress: 'on_hold', fulfilled: 'approved', rejected: 'rejected', cancelled: 'inactive' };

function MyRequestsScreenInner() {
  const { t } = useText();
  const { can, writable } = useShell();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const toast = useToast();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const { employmentId, picker, ready } = useEmployment();
  useDocumentTitle(t('me.requests.title'));
  const [asking, setAsking] = useState(false);
  const kinds = useQuery({ queryKey: [...ME_KEY, 'kinds'], queryFn: ({ signal }) => meApi.serviceKinds(signal), enabled: can('hrm.service_requests.read') });
  const list = useQuery({ queryKey: [...ME_KEY, 'services', employmentId ?? ''], queryFn: ({ signal }) => meApi.services(employmentId, signal), enabled: ready && can('hrm.service_requests.read') });
  const cancel = useMutation({
    mutationFn: (r: ServiceRequest) => meApi.cancelService(r.id),
    onSuccess: async () => { toast.success(t('me.service.cancelled')); await queryClient.invalidateQueries({ queryKey: ME_KEY }); },
    onError: (e) => toast.error(refusal(e)),
  });
  if (!can('hrm.service_requests.read')) return <div className="erp-page"><PageHeader title={t('me.requests.title')} /><EmptyState title={t('me.denied')} /></div>;
  const kindName = (code: string) => { const k = kinds.data?.find((x) => x.code === code); return k ? labelOf(k.label, code, lang) : code; };
  return (
    <div className="erp-page">
      <PageHeader title={t('me.requests.title')} description={t('me.requests.description')}
        actions={can('hrm.service_requests.create') ? <Button variant="primary" isDisabled={!writable || !kinds.data} onPress={() => setAsking(true)}>{t('me.service.ask')}</Button> : undefined} />
      <div className="erp-stack">
        {picker}
        <section className="erp-card erp-stack" aria-label={t('me.service.title')}>
          <h2>{t('me.service.title')}</h2>
          {(list.isPending || !ready) && <Skeleton />}
          {list.isError && <ErrorPanel title={t('me.loadError')} message={refusal(list.error)} />}
          {list.data && list.data.length === 0 && <EmptyState title={t('me.service.empty')} level={2}>{t('me.service.empty.body')}</EmptyState>}
          <ul className="erp-list">{(list.data ?? []).map((r) => (
            <li key={r.id} className="erp-stack">
              <div className="erp-row erp-wrap">
                <strong><bdi>{r.requestNo}</bdi></strong><span>{kindName(r.kind)}</span>
                <StatusChip status={TONE[r.status] ?? 'inactive'} label={t(`me.sstatus.${r.status}` as MessageKey)} />
                <span className="erp-muted">{formatDate(r.createdAt, lang, timeZone, numbers)}</span>
              </div>
              {r.note && <span><bdi>{r.note}</bdi></span>}
              {r.reason && <span role="note">{t('me.service.reason', { reason: r.reason })}</span>}
              {r.letterId && r.status === 'fulfilled' && <span>{t('me.service.letterReady')}</span>}
              <RecordFiles owner={PROOF_OWNER.service} ownerId={r.id} canAdd={r.status === 'submitted' || r.status === 'in_progress'} name={r.requestNo} />
              {r.canCancel && <div><Button variant="quiet" isDisabled={!writable || cancel.isPending} onPress={() => cancel.mutate(r)}>{t('me.service.cancel')}</Button></div>}
            </li>))}</ul>
        </section>
        <MyChanges employmentId={employmentId} />
        {can('hrm.service_requests.handle') && <Queue kindName={kindName} />}
      </div>
      {asking && kinds.data && <AskDialog kinds={kinds.data} employmentId={employmentId} onOpenChange={(o) => { if (!o) setAsking(false); }} />}
    </div>
  );
}

function AskDialog({ kinds, employmentId, onOpenChange }: { kinds: ServiceKind[]; employmentId: string | undefined; onOpenChange: (open: boolean) => void }) {
  const { t, server } = useText();
  const { writable } = useShell();
  const { locale } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const toast = useToast();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const [kind, setKind] = useState('');
  const [note, setNote] = useState('');
  const [problem, setProblem] = useState<ApiProblem | null>(null);
  const uploads = useProofUploads(PROOF_OWNER.service);
  const [sent, setSent] = useState(false);
  const send = useMutation({
    mutationFn: () => meApi.requestService({ kind, ...(note.trim() ? { note: note.trim() } : {}), language: lang, ...(employmentId ? { employmentId } : {}) }),
    onSuccess: async (answer) => {
      toast.success(t('me.service.sent', { no: answer.requestNo }));
      await queryClient.invalidateQueries({ queryKey: ME_KEY });
      if (uploads.files.length > 0) {
        setSent(true);
        if (!(await uploads.start(answer.id))) return;
      }
      onOpenChange(false);
    },
    onError: (e) => setProblem(e instanceof ApiProblem ? e : null),
  });
  const field = (name: string) => { const e = problem?.fieldErrors[name]?.[0]; return e ? server(e) ?? e : null; };
  const general = problem && !Object.keys(problem.fieldErrors).length ? refusal(problem) : null;
  const chosen = kinds.find((k) => k.code === kind);
  return (
    <Dialog title={t('me.service.ask')} isOpen onOpenChange={onOpenChange}
      actions={(close) => sent ? null : (<>
        <Button variant="quiet" onPress={close}>{t('me.dialog.cancel')}</Button>
        <Button variant="primary" isPending={send.isPending} isDisabled={!writable || kind === ''} onPress={() => send.mutate()}>{t('me.service.send')}</Button>
      </>)}>
      {general && <Banner tone="danger" title={general}>{null}</Banner>}
      {sent ? <UploadProgress uploads={uploads} onRetry={() => { void uploads.retry().then((ok) => { if (ok) onOpenChange(false); }); }} onClose={() => onOpenChange(false)} /> : <>
      <SelectField label={t('me.service.kind')} isRequired options={kinds.map((k) => ({ id: k.code, label: labelOf(k.label, k.code, lang) }))} value={kind} onChange={setKind} error={field('kind')} />
      {chosen && <span className="erp-help">{chosen.isLetter ? t('me.service.letterHelp') : t('me.service.hrHelp')}</span>}
      <TextAreaField label={t('me.service.note')} value={note} onChange={setNote} maxLength={1000} error={field('note')} />
      <ProofPicker uploads={uploads} isDisabled={send.isPending} />
      </>}
    </Dialog>
  );
}

/** HR's queue of requests that are not letters: take one up, fulfil it or reject it with a reason. The server refuses HR's own requests. */
function Queue({ kindName }: { kindName: (code: string) => string }) {
  const { t } = useText();
  const { writable } = useShell();
  const toast = useToast();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const [rejecting, setRejecting] = useState<QueueItem | null>(null);
  const queue = useQuery({ queryKey: [...ME_KEY, 'queue'], queryFn: ({ signal }) => meApi.queue(undefined, signal) });
  const move = useMutation({
    mutationFn: (v: { item: QueueItem; status: string; reason?: string }) => meApi.handle(v.item.id, { status: v.status, ...(v.reason ? { reason: v.reason } : {}), rowVersion: v.item.rowVersion }),
    onSuccess: async () => { toast.success(t('me.queue.moved')); setRejecting(null); await queryClient.invalidateQueries({ queryKey: [...ME_KEY, 'queue'] }); },
    onError: (e) => toast.error(refusal(e)),
  });
  return (
    <section className="erp-card erp-stack" aria-label={t('me.queue.title')}>
      <h2>{t('me.queue.title')}</h2>
      {queue.isPending && <Skeleton />}
      {queue.isError && <ErrorPanel title={t('me.loadError')} message={refusal(queue.error)} />}
      {queue.data && queue.data.length === 0 && <EmptyState title={t('me.queue.empty')} level={2}>{null}</EmptyState>}
      <ul className="erp-list">{(queue.data ?? []).map((i) => (
        <li key={i.id} className="erp-stack">
          <div className="erp-row erp-wrap"><strong><bdi>{i.requestNo}</bdi></strong><span>{kindName(i.kind)}</span><span><bdi>{i.employeeNo}</bdi></span><StatusChip status={TONE[i.status] ?? 'inactive'} label={t(`me.sstatus.${i.status}` as MessageKey)} /></div>
          {i.note && <span><bdi>{i.note}</bdi></span>}
          <RecordFiles owner={PROOF_OWNER.service} ownerId={i.id} canAdd={i.status === 'submitted' || i.status === 'in_progress'} name={i.requestNo} />
          <div className="erp-row erp-wrap">
            {i.status === 'submitted' && <Button variant="secondary" isDisabled={!writable || move.isPending} onPress={() => move.mutate({ item: i, status: 'in_progress' })}>{t('me.queue.take')}</Button>}
            <Button variant="secondary" isDisabled={!writable || move.isPending} onPress={() => move.mutate({ item: i, status: 'fulfilled' })}>{t('me.queue.fulfil')}</Button>
            <Button variant="quiet" isDisabled={!writable || move.isPending} onPress={() => setRejecting(i)}>{t('me.queue.reject')}</Button>
          </div>
        </li>))}</ul>
      {rejecting && <RejectDialog onOpenChange={(o) => { if (!o) setRejecting(null); }} onReject={(reason) => move.mutate({ item: rejecting, status: 'rejected', reason })} pending={move.isPending} />}
    </section>
  );
}

function RejectDialog({ onOpenChange, onReject, pending }: { onOpenChange: (open: boolean) => void; onReject: (reason: string) => void; pending: boolean }) {
  const { t } = useText();
  const [reason, setReason] = useState('');
  return (
    <Dialog title={t('me.queue.reject')} isOpen onOpenChange={onOpenChange}
      actions={(close) => (<>
        <Button variant="quiet" onPress={close}>{t('me.dialog.cancel')}</Button>
        <Button variant="primary" isPending={pending} isDisabled={reason.trim() === ''} onPress={() => onReject(reason.trim())}>{t('me.queue.reject')}</Button>
      </>)}>
      <TextAreaField label={t('me.queue.reason')} isRequired value={reason} onChange={setReason} maxLength={500} />
    </Dialog>
  );
}

/** The screen, behind client availability (slice S1.26b, SSP-10): a customer can switch the function off for the web. */
export default function MyRequestsScreen() {
  const { t } = useText();
  return <FunctionGate code="service_requests" title={t('me.requests.title')} off={t('me.off')}><MyRequestsScreenInner /></FunctionGate>;
}
