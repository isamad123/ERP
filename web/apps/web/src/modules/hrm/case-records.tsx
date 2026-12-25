// The files of a case, and its safekeeping (slice S1.72e; FR-HRM-ERL-01, BR-14, FR-XM-32): files with their scan state; the check of the note chain; the legal hold, lifted only by
// two people; and the exports, each asked with a reason and decided by another person. An export is a file for the person who asked, for a few days, and is watermarked.
import { useRef, useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Paperclip } from 'lucide-react';
import { Banner, Button, EmptyState, ErrorPanel, Skeleton, StatusChip, TextAreaField, useToast, type Status } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { CASE_FILES, caseFilesApi, casesApi, type CaseExport } from '../../api/cases';
import { useCase } from './case-context';
import { DownloadButton } from './case-notes';
import { ActionDialog, CASES_KEY, CONFIDENTIAL, MAX_REASON, useCaseFormat, useCaseRefusal } from './cases-parts';

const SCAN: Record<string, Status> = { clean: 'approved', uploading: 'pending', infected: 'blocked', quarantined: 'blocked' };

export function FilesTab() {
  const { t } = useText();
  const f = useCaseFormat();
  const refusal = useCaseRefusal();
  const toast = useToast();
  const client = useQueryClient();
  const input = useRef<HTMLInputElement>(null);
  const { c, writer, writable } = useCase();
  const files = useQuery({ queryKey: [...CASES_KEY, 'case', c.id, 'files'], queryFn: ({ signal }) => caseFilesApi.list(CASE_FILES, c.id, signal), ...CONFIDENTIAL });
  const upload = useMutation({
    mutationFn: async (picked: File[]) => { for (const file of picked) await caseFilesApi.upload(c.id, file); },
    onSuccess: () => toast.success(t('cas.files.uploaded')),
    onError: (e) => toast.error(refusal(e)),
    onSettled: () => client.invalidateQueries({ queryKey: [...CASES_KEY, 'case', c.id, 'files'] }),
  });
  const mayAdd = writer && c.status !== 'closed' && c.status !== 'withdrawn';
  return (
    <section className="erp-stack" aria-label={t('cas.page.files')}>
      <p className="erp-muted">{t('cas.files.help')}</p>
      <div className="erp-case-row">
        {mayAdd && (<>
          <input ref={input} type="file" multiple hidden aria-hidden="true" tabIndex={-1} data-testid="case-files" onChange={(e) => { const picked = Array.from(e.target.files ?? []); e.target.value = ''; if (picked.length > 0) upload.mutate(picked); }} />
          <Button variant="primary" icon={<Paperclip size={16} aria-hidden="true" />} isDisabled={!writable} isPending={upload.isPending} onPress={() => input.current?.click()}>{t('cas.files.add')}</Button>
        </>)}
        <Button variant="quiet" isPending={files.isFetching && !files.isPending} onPress={() => { void files.refetch(); }}>{t('cas.files.refresh')}</Button>
      </div>
      {files.isPending && <Skeleton lines={3} />}
      {files.isError && <ErrorPanel title={t('cas.loadError')} message={refusal(files.error)} />}
      {files.data?.length === 0 && <EmptyState title={t('cas.files.none')} />}
      {files.data && files.data.length > 0 && (
        <ul className="erp-case-list">{files.data.map((x) => (
          <li key={x.id} className="erp-case-row">
            {x.status === 'clean' ? <DownloadButton id={x.id} name={x.fileName} /> : <bdi>{x.fileName}</bdi>}
            <StatusChip status={SCAN[x.status] ?? 'info'} label={t(`cas.files.scan.${SCAN[x.status] ? x.status : 'other'}` as MessageKey)} />
            <span className="erp-muted">{f.when(x.uploadedAt)}</span>
          </li>))}</ul>)}
    </section>
  );
}

type Safe = 'hold' | 'release' | 'keep' | 'export' | { decide: CaseExport; approve: boolean };
const EXPORT_TONE: Record<string, Status> = { awaiting_approval: 'pending', approved: 'approved', refused: 'rejected' };

export function SafekeepingTab() {
  const { t } = useText();
  const f = useCaseFormat();
  const refusal = useCaseRefusal();
  const { c, purpose, owner, auditor, writable, me, nameOf } = useCase();
  const [doing, setDoing] = useState<Safe | null>(null);
  const exports = useQuery({ queryKey: [...CASES_KEY, 'case', c.id, purpose, 'exports'], queryFn: ({ signal }) => casesApi.exports(c.id, purpose, signal), ...CONFIDENTIAL });
  const verify = useMutation({ mutationFn: () => casesApi.verify(c.id) });
  const hold = c.legalHold;
  const mayHold = (owner || auditor) && c.purgedAt === null;
  const close = () => setDoing(null);
  return (
    <section className="erp-stack" aria-label={t('cas.page.safe')}>
      <h3>{t('cas.verify')}</h3>
      <p className="erp-muted">{t('cas.verify.help')}</p>
      <div><Button variant="secondary" isPending={verify.isPending} onPress={() => verify.mutate()}>{t('cas.verify.run')}</Button></div>
      {verify.isError && <Banner tone="danger">{refusal(verify.error)}</Banner>}
      {verify.data && (verify.data.intact
        ? <Banner tone="success" title={t('cas.verify.ok')}>{t('cas.verify.ok.body', { count: f.count(verify.data.notes) })}</Banner>
        : <Banner tone="danger" title={t('cas.verify.broken')}>{verify.data.firstBrokenSeq !== null ? t('cas.verify.broken.at', { no: f.count(verify.data.firstBrokenSeq) }) : t('cas.verify.broken.body')} {verify.data.problem && t(`cas.verify.${verify.data.problem}` as MessageKey)}</Banner>)}

      <h3>{t('cas.hold')}</h3>
      <p className="erp-muted">{t('cas.hold.help')}</p>
      <p>{hold ? t('cas.hold.on', { date: f.day(hold.at), name: nameOf(hold.by) }) : t('cas.hold.off')}</p>
      {hold?.release && <p><bdi>{t('cas.hold.asked', { name: nameOf(hold.release.by), date: f.day(hold.release.at) })}</bdi>{hold.release.reason && <> · <bdi>{hold.release.reason}</bdi></>}</p>}
      {mayHold && (
        <div className="erp-case-row">
          {!hold && <Button variant="secondary" isDisabled={!writable} onPress={() => setDoing('hold')}>{t('cas.hold.set')}</Button>}
          {hold && !hold.release && <Button variant="secondary" isDisabled={!writable} onPress={() => setDoing('release')}>{t('cas.hold.ask')}</Button>}
          {hold?.release && hold.release.by !== me && <Button variant="danger" isDisabled={!writable} onPress={() => setDoing('release')}>{t('cas.hold.lift')}</Button>}
          {hold?.release && <Button variant="secondary" isDisabled={!writable} onPress={() => setDoing('keep')}>{t('cas.hold.keep')}</Button>}
        </div>)}

      <h3>{t('cas.export')}</h3>
      <p className="erp-muted">{t('cas.export.help')}</p>
      {c.purgedAt === null && <div><Button variant="secondary" isDisabled={!writable} onPress={() => setDoing('export')}>{t('cas.export.ask')}</Button></div>}
      {exports.isPending && <Skeleton lines={2} />}
      {exports.isError && <ErrorPanel title={t('cas.loadError')} message={refusal(exports.error)} />}
      {exports.data?.length === 0 && <p>{t('cas.export.none')}</p>}
      {exports.data && exports.data.length > 0 && (
        <ul className="erp-case-list">{exports.data.map((x) => (
          <li key={x.id} className="erp-card erp-case-card">
            <div className="erp-case-row"><StatusChip status={EXPORT_TONE[x.status] ?? 'info'} label={t(`cas.export.status.${x.status}` as MessageKey)} /><span><bdi>{nameOf(x.requestedBy)}</bdi> · {f.when(x.requestedAt)}</span></div>
            <p className="erp-case-text"><bdi>{x.reason}</bdi></p>
            {x.decidedAt && <p className="erp-muted"><bdi>{nameOf(x.decidedBy)}</bdi> · {f.when(x.decidedAt)}{x.decisionNote && <> · <bdi>{x.decisionNote}</bdi></>}</p>}
            {x.fileId && <div className="erp-case-row"><DownloadButton id={x.fileId} name={t('cas.export.fileName')} /><span className="erp-muted">{t('cas.export.until', { at: f.when(x.expiresAt) })}</span></div>}
            {x.status === 'awaiting_approval' && x.mine && <p className="erp-muted">{t('cas.export.waiting')}</p>}
            {x.status === 'awaiting_approval' && !x.mine && (
              <div className="erp-case-row">
                <Button variant="primary" isDisabled={!writable} onPress={() => setDoing({ decide: x, approve: true })}>{t('cas.export.approve')}</Button>
                <Button variant="secondary" isDisabled={!writable} onPress={() => setDoing({ decide: x, approve: false })}>{t('cas.export.refuse')}</Button>
              </div>)}
          </li>))}</ul>)}
      {(doing === 'hold' || doing === 'release' || doing === 'keep') && <HoldDialog step={doing} onClose={close} />}
      {doing === 'export' && <AskExport onClose={close} />}
      {doing !== null && typeof doing === 'object' && <DecideExport row={doing.decide} approve={doing.approve} onClose={close} />}
    </section>
  );
}

function HoldDialog({ step, onClose }: { step: 'hold' | 'release' | 'keep'; onClose: () => void }) {
  const { t } = useText();
  const { c, purpose } = useCase();
  const [reason, setReason] = useState('');
  const lifting = step === 'release' && c.legalHold?.release !== null && c.legalHold?.release !== undefined;
  const key = lifting ? 'lift' : step === 'release' ? 'ask' : step === 'keep' ? 'keep' : 'set';
  return (
    <ActionDialog title={t(`cas.hold.${key}` as MessageKey)} submit={t(`cas.hold.${key}` as MessageKey)} danger={lifting} isDisabled={reason.trim() === ''} onClose={onClose}
      done={(a) => t(a.releasePending ? 'cas.hold.done.asked' : a.legalHold ? 'cas.hold.done.on' : 'cas.hold.done.off')}
      send={() => casesApi.legalHold(c.id, { hold: step !== 'release', reason: reason.trim(), ...(purpose ? { purpose } : {}) })}>
      <p>{t(`cas.hold.${key}.body` as MessageKey)}</p>
      <TextAreaField label={t('cas.reason')} isRequired value={reason} onChange={setReason} maxLength={MAX_REASON} />
    </ActionDialog>
  );
}

function AskExport({ onClose }: { onClose: () => void }) {
  const { t } = useText();
  const { c, purpose } = useCase();
  const [reason, setReason] = useState('');
  return (
    <ActionDialog title={t('cas.export.ask')} submit={t('cas.export.ask')} isDisabled={reason.trim() === ''} done={t('cas.export.asked')} onClose={onClose} send={() => casesApi.requestExport(c.id, reason.trim(), purpose)}>
      <p>{t('cas.export.ask.body')}</p>
      <TextAreaField label={t('cas.reason')} isRequired value={reason} onChange={setReason} maxLength={MAX_REASON} />
    </ActionDialog>
  );
}

function DecideExport({ row, approve, onClose }: { row: CaseExport; approve: boolean; onClose: () => void }) {
  const { t } = useText();
  const { c, purpose, nameOf } = useCase();
  const [note, setNote] = useState('');
  const word = t(approve ? 'cas.export.approve' : 'cas.export.refuse');
  return (
    <ActionDialog title={word} submit={word} danger={!approve} isDisabled={!approve && note.trim() === ''} done={t(approve ? 'cas.export.approved' : 'cas.export.refused')} onClose={onClose}
      send={() => casesApi.decideExport(c.id, row.id, { approve, ...(note.trim() ? { note: note.trim() } : {}), ...(purpose ? { purpose } : {}) })}>
      <p>{t('cas.export.decide.body', { name: nameOf(row.requestedBy) })}</p>
      <p className="erp-case-text"><bdi>{row.reason}</bdi></p>
      <TextAreaField label={t('cas.actions.note')} isRequired={!approve} value={note} onChange={setNote} maxLength={MAX_REASON} />
    </ActionDialog>
  );
}
