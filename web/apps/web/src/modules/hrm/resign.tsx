// "Resign" (slice S1.25b Build item 4; FR-HRM-ONB-03, FR-XM-32): the employee's own page under Me. Without a resignation it is a form (the last working day asked for, the reason, a note) with the notice
// explained; with one it is the status page (status, notice period, last working day, the days short of the notice). A resignation that still waits for acceptance is withdrawn through the kernel's
// approval endpoint, with a reason. After a rejection or a withdrawal the form comes back. The employment is the caller's own (implicit); the server checks everything again and answers with keys.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { parseDate } from '@internationalized/date';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, DateField, Dialog, EmptyState, ErrorPanel, PageHeader, SelectField, Skeleton, StatusChip, TextAreaField, useToast } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { separationsApi, type ResignBody, type Separation } from '../../api/separations';
import { useShell } from '../../shell/context';
import { NOTE_MAX, STATUS_TONE, noteTooLong } from './separations-model';
import { useCatalogue, useDay, useGeneral, useLang, useRefusal } from './separations-parts';
import { textIn } from './checklists-model';
import './separations-messages';

export const MINE_KEY = ['hrm', 'my-separation'] as const;

export default function ResignScreen() {
  const { t } = useText();
  const { can, writable } = useShell();
  const refusal = useRefusal();
  useDocumentTitle(t('sep.resign.title'));
  const allowed = can('hrm.separations.submit');
  const mine = useQuery({ queryKey: MINE_KEY, queryFn: ({ signal }) => separationsApi.mine(signal), enabled: allowed });
  const [withdrawing, setWithdrawing] = useState(false);
  if (!allowed) return <div className="erp-page"><PageHeader title={t('sep.resign.title')} /><EmptyState title={t('sep.denied')} /></div>;
  const current = mine.data ?? null;
  const askAgain = mine.data !== undefined && (current === null || current.status === 'rejected' || current.status === 'withdrawn');
  return (
    <div className="erp-page">
      <PageHeader title={t('sep.resign.title')} description={t('sep.resign.description')} />
      <div className="erp-stack">
        {mine.isPending && <Skeleton />}
        {mine.isError && <ErrorPanel title={t('sep.loadError')} message={refusal(mine.error)} />}
        {current && <StatusPage separation={current} canWithdraw={writable} onWithdraw={() => setWithdrawing(true)} />}
        {askAgain && <ResignForm again={current !== null} disabled={!writable} />}
      </div>
      {withdrawing && current?.workflowInstanceId && <WithdrawDialog instanceId={current.workflowInstanceId} onOpenChange={(open) => { if (!open) setWithdrawing(false); }} />}
    </div>
  );
}

/** The status of the resignation: where it stands, the notice and the last working day, and the days asked for short of the notice. */
function StatusPage({ separation, canWithdraw, onWithdraw }: { separation: Separation; canWithdraw: boolean; onWithdraw: () => void }) {
  const { t } = useText();
  const day = useDay();
  const lang = useLang();
  const exit = useCatalogue();
  const reason = separation.exitReasonCode ? textIn(exit.data?.exitReasons.find((r) => r.code === separation.exitReasonCode)?.label, lang) || separation.exitReasonCode : null;
  const shortfall = separation.noticeShortfallDays ?? 0;
  // An exit the company recorded is shown only from its acceptance on (R-1748) and is never called the person's resignation.
  const recorded = separation.kind !== 'resignation';
  const heading = t(recorded ? 'sep.my.heading.recorded' : 'sep.my.heading');
  return (
    <section className="erp-card erp-stack" aria-label={heading}>
      <div className="erp-row erp-wrap">
        <h2>{heading}</h2>
        <StatusChip status={STATUS_TONE[separation.status]} label={t(`sep.status.${separation.status}` as MessageKey)} />
      </div>
      <p>{t((recorded && separation.status === 'accepted' ? 'sep.my.state.recorded_accepted' : `sep.my.state.${separation.status}`) as MessageKey)}</p>
      <dl className="erp-facts">
        <dt>{t('sep.fact.submittedOn')}</dt><dd>{day(separation.submittedOn)}</dd>
        <dt>{t('sep.fact.notice')}</dt><dd>{t('sep.fact.noticeDays', { days: separation.noticePeriodDays })}</dd>
        {separation.requestedLastDay && <><dt>{t('sep.fact.requestedLastDay')}</dt><dd>{day(separation.requestedLastDay)}</dd></>}
        {separation.lastWorkingDay && <><dt>{t('sep.fact.lastWorkingDay')}</dt><dd>{day(separation.lastWorkingDay)}</dd></>}
        {reason && <><dt>{t('sep.fact.exitReason')}</dt><dd>{reason}</dd></>}
        {separation.reasonNote && <><dt>{t('sep.fact.note')}</dt><dd>{separation.reasonNote}</dd></>}
      </dl>
      {shortfall > 0 && <Banner tone="warning" title={t('sep.my.shortfall', { days: shortfall })}>{null}</Banner>}
      {separation.status === 'submitted' && separation.workflowInstanceId && <div className="erp-row"><Button variant="secondary" isDisabled={!canWithdraw} onPress={onWithdraw}>{t('sep.my.withdraw')}</Button></div>}
    </section>
  );
}

function ResignForm({ again, disabled }: { again: boolean; disabled: boolean }) {
  const { t, server } = useText();
  const lang = useLang();
  const toast = useToast();
  const queryClient = useQueryClient();
  const exit = useCatalogue();
  const [lastDay, setLastDay] = useState('');
  const [reason, setReason] = useState('');
  const [note, setNote] = useState('');
  const [problem, setProblem] = useState<ApiProblem | null>(null);
  const send = useMutation({
    mutationFn: () => {
      const body: ResignBody = { ...(lastDay ? { requestedLastDay: lastDay } : {}), ...(reason ? { exitReasonCode: reason } : {}), ...(note.trim() ? { note: note.trim() } : {}) };
      return separationsApi.resign(body);
    },
    onSuccess: async () => { setProblem(null); toast.success(t('sep.resign.sent')); await queryClient.invalidateQueries({ queryKey: MINE_KEY }); },
    onError: (e) => setProblem(e instanceof ApiProblem ? e : new ApiProblem(0, 'sep.error.generic', [], {}, null)),
  });
  const field = (name: string) => { const e = problem?.fieldErrors[name]?.[0]; return e ? server(e) ?? e : null; };
  const general = useGeneral()(problem, ['requestedLastDay', 'exitReasonCode', 'note']);
  const reasons = [{ id: '', label: t('sep.reason.none') }, ...(exit.data?.exitReasons ?? []).map((r) => ({ id: r.code, label: textIn(r.label, lang) || r.code }))];
  return (
    <section className="erp-card erp-stack" aria-label={t(again ? 'sep.resign.again' : 'sep.resign.form')}>
      <h2>{t(again ? 'sep.resign.again' : 'sep.resign.form')}</h2>
      <p>{t('sep.resign.notice')}</p>
      {general && <Banner tone="danger" title={general}>{null}</Banner>}
      <DateField label={t('sep.resign.requestedLastDay')} help={t('sep.resign.requestedLastDay.help')} value={lastDay ? parseDate(lastDay) : null} onChange={(v) => setLastDay(v ? v.toString() : '')} error={field('requestedLastDay')} />
      <SelectField label={t('sep.resign.reason')} options={reasons} value={reason} onChange={setReason} error={field('exitReasonCode')} />
      <TextAreaField label={t('sep.resign.note')} help={t('sep.resign.note.help')} maxLength={NOTE_MAX} value={note} onChange={setNote} error={noteTooLong(note) ? t('sep.resign.note.help') : field('note')} />
      <div className="erp-row"><Button variant="primary" isPending={send.isPending} isDisabled={disabled || noteTooLong(note)} onPress={() => send.mutate()}>{t('sep.resign.send')}</Button></div>
    </section>
  );
}

/** Withdraws a resignation that still waits for acceptance: the kernel's withdraw, with the reason it asks for. */
function WithdrawDialog({ instanceId, onOpenChange }: { instanceId: string; onOpenChange: (open: boolean) => void }) {
  const { t } = useText();
  const { writable } = useShell();
  const toast = useToast();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const [reason, setReason] = useState('');
  const [message, setMessage] = useState<string | null>(null);
  const send = useMutation({
    mutationFn: () => separationsApi.withdraw(instanceId, reason.trim()),
    onSuccess: async () => { toast.success(t('sep.my.withdrawn')); await queryClient.invalidateQueries({ queryKey: ['hrm'] }); onOpenChange(false); },
    onError: (e) => setMessage(refusal(e)),
  });
  return (
    <Dialog title={t('sep.my.withdraw.title')} isOpen onOpenChange={onOpenChange}
      actions={(close) => (<>
        <Button variant="quiet" onPress={close}>{t('sep.cancel')}</Button>
        <Button variant="primary" isPending={send.isPending} isDisabled={!writable || reason.trim() === ''} onPress={() => send.mutate()}>{t('sep.my.withdraw.send')}</Button>
      </>)}>
      {message && <Banner tone="danger" title={message}>{null}</Banner>}
      <TextAreaField label={t('sep.my.withdraw.reason')} isRequired maxLength={NOTE_MAX} value={reason} onChange={setReason} />
    </Dialog>
  );
}
