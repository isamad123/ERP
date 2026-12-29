// What a payment batch still needs from a person (gap part G23; FR-HRM-PAY-25, FR-XM-32): paying a refused payment again, which the server refuses for an account the bank already refused unless a reason is
// given, and saying that the bank made the payments when it sends no file: with the date, the reference and the reason, by somebody who did not make the batch. Every decision is the server's.
import { useState } from 'react';
import { Link } from 'react-router';
import { Banner, Button, DateField, Dialog, TextAreaField, TextField, useToast } from '@erp/ui';
import { parseDate, type CalendarDate } from '@internationalized/date';
import { formatDate, formatInteger, useLocaleSettings, useText } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { paymentsApi, type BatchDetail, type BatchSummary, type SameAccount } from '../../api/payments';
import { useAnswerWords, useChange } from '../../app/answer';
import { useShell } from '../../shell/context';
import { BATCH_PATH, useWhen } from './payments-support';
import './payments-messages';
import './runs.css';

type Part = { data: BatchDetail; onChanged: () => Promise<unknown> };

/** Pay again what the bank refused, or what a cancelled repayment was to pay. */
export function PayAgain({ data, onChanged }: Part) {
  const { t } = useText();
  const { can, writable } = useShell();
  const { numbers } = useLocaleSettings();
  const toast = useToast();
  const [same, setSame] = useState<(SameAccount & { none: boolean }) | null>(null);
  const [reason, setReason] = useState('');
  const [made, setMade] = useState<BatchSummary[]>([]);
  const words = useAnswerWords(t('payx.error.generic'));
  const change = useChange((e) => {
    const none = e instanceof ApiProblem && e.key === 'errors.hrm.payment.no_current_account';
    setSame(e instanceof ApiProblem && (none || e.key === 'errors.hrm.payment.same_account') && Array.isArray(e.extensions.lines) ? { ...(e.extensions as unknown as SameAccount), none } : null);
    return words(e);
  }, onChanged);
  const send = (body: { sameAccountReason?: string; onlyCorrected?: boolean }) => change.run(() => paymentsApi.reissue(data.batch.id, body), async (answer) => {
    setSame(null);
    setReason('');
    setMade((before) => [...before, ...answer.items]);
    toast.success(t('payx.reissue.done'));
    await onChanged();
  });
  const may = writable && can('hrm.payment_lines.reissue') && data.payAgain > 0;
  if (!may && made.length === 0) return null;
  return (
    <section aria-label={t('payx.again.title')} className="erp-stack">
      <h2 className="erp-h3">{t('payx.again.title')}</h2>
      {change.problem && (
        <Banner tone="danger">
          <p>{change.problem}</p>
          {same && <ul>{same.lines.map((l) => <li key={l.lineNo}>{t('payx.again.line', { no: formatInteger(l.lineNo, numbers), employee: l.employeeNo ?? '' })}</li>)}</ul>}
        </Banner>
      )}
      {may && !same && (
        <>
          <p className="erp-muted">{t('payx.reissue.help')}</p>
          <div className="erp-row"><Button variant="secondary" isPending={change.busy} onPress={() => { void send({}); }}>{t('payx.reissue')}</Button></div>
        </>
      )}
      {may && same && (
        <>
          {!same.none && <TextAreaField label={t('payx.again.reason')} value={reason} onChange={setReason} maxLength={500} />}
          <div className="erp-row erp-wrap">
            {same.others > 0 && <Button variant="primary" isPending={change.busy} onPress={() => { void send({ onlyCorrected: true }); }}>{t('payx.again.corrected', { count: formatInteger(same.others, numbers) })}</Button>}
            {!same.none && <Button variant="secondary" isPending={change.busy} isDisabled={reason.trim() === ''} onPress={() => { void send({ sameAccountReason: reason.trim() }); }}>{t('payx.again.same')}</Button>}
            <Button variant="secondary" isDisabled={change.busy} onPress={() => { setSame(null); change.clear(); }}>{t('payx.cancel')}</Button>
          </div>
        </>
      )}
      {made.length > 0 && <ul className="erp-stack">{made.map((b) => <li key={b.id}><Link className="erp-link" to={`${BATCH_PATH}/${b.id}`}>{t('payx.reissue.open', { no: b.batchNo })}</Link></li>)}</ul>}
    </section>
  );
}

/** The bank made the payments and sent no file: who may say so, what was said, by whom and why. */
export function ConfirmPart({ data, onChanged }: Part) {
  const { t } = useText();
  const { writable } = useShell();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const when = useWhen();
  const [open, setOpen] = useState(false);
  const confirm = writable ? data.confirm : null;
  const count = (n: number) => formatInteger(n, numbers);
  const said = data.confirmations.filter((c) => c.source !== 'reply');
  if (!confirm && said.length === 0) return null;
  return (
    <section aria-label={t('payx.confirm.title')} className="erp-stack">
      <h2 className="erp-h3">{t('payx.confirm.title')}</h2>
      {said.length > 0 && (
        <ul className="erp-stack">
          {said.map((c) => (
            <li key={c.at}>
              {t('payx.confirm.entry', { when: when(c.at), who: c.byName ?? '', count: count(c.lines), date: formatDate(`${c.valueDate}T12:00:00Z`, locale === 'ur' ? 'ur' : 'en', timeZone, numbers), reference: c.reference })}
              {' '}<span dir="auto">{c.reason}</span>{c.alone && <> <strong>{t('payx.confirm.alone')}</strong></>}
            </li>
          ))}
        </ul>
      )}
      {confirm && (confirm.answer === 'somebody_else' ? <p>{t('payx.confirm.somebodyElse')}</p> : (
        <>
          <p className="erp-muted">{t('payx.confirm.help')}</p>
          <div className="erp-row"><Button variant="secondary" onPress={() => setOpen(true)}>{t('payx.confirm.open')}</Button></div>
        </>
      ))}
      {open && confirm && <ConfirmDialog batch={data.batch} waiting={confirm.waiting} alone={confirm.answer === 'alone'} onChanged={onChanged} onClose={() => setOpen(false)} />}
    </section>
  );
}

/** Files of the bank loaded by the person who made the batch, because nobody else could: kept as done alone (FR-XM-32). */
export function RepliesAlone({ data }: { data: BatchDetail }) {
  const { t } = useText();
  const { numbers } = useLocaleSettings();
  const when = useWhen();
  const replies = data.confirmations.filter((c) => c.source === 'reply');
  if (replies.length === 0) return null;
  return (
    <section aria-label={t('payx.confirm.replyTitle')} className="erp-stack">
      <h2 className="erp-h3">{t('payx.confirm.replyTitle')}</h2>
      <ul className="erp-stack">
        {replies.map((c) => <li key={c.at}>{t('payx.confirm.replyEntry', { when: when(c.at), who: c.byName ?? '', count: formatInteger(c.lines, numbers) })} <strong>{t('payx.confirm.alone')}</strong></li>)}
      </ul>
    </section>
  );
}

function ConfirmDialog({ batch, waiting, alone, onChanged, onClose }: { batch: BatchSummary; waiting: number; alone: boolean; onChanged: () => Promise<unknown>; onClose: () => void }) {
  const { t } = useText();
  const { numbers } = useLocaleSettings();
  const toast = useToast();
  const [date, setDate] = useState<CalendarDate | null>(null);
  const [reference, setReference] = useState('');
  const [reason, setReason] = useState('');
  const [except, setExcept] = useState('');
  const change = useChange(useAnswerWords(t('payx.error.generic')), onChanged);
  const numbersOnly = /^[\d\s,]*$/.test(except);
  const ready = date !== null && reference.trim() !== '' && reason.trim() !== '' && numbersOnly;
  const send = () => change.run(
    () => paymentsApi.confirm(batch.id, { valueDate: date?.toString() ?? '', reference: reference.trim(), reason: reason.trim(), exceptLineNos: (except.match(/\d+/g) ?? []).map(Number) }),
    async (answer) => {
      toast.success(answer.runPaid ? t('payx.mark.runPaid') : t('payx.confirm.done', { count: formatInteger(answer.paid, numbers) }));
      await onChanged();
      onClose();
    });
  return (
    <Dialog title={t('payx.confirm.title')} isOpen onOpenChange={(open) => { if (!open && !change.busy) onClose(); }}
      actions={() => (
        <>
          <Button variant="secondary" isDisabled={change.busy} onPress={onClose}>{t('payx.close')}</Button>
          <Button variant="primary" isPending={change.busy} isDisabled={!ready} onPress={() => { void send(); }}>{t('payx.confirm.send')}</Button>
        </>
      )}>
      <div className="erp-stack">
        {change.problem && <Banner tone="danger">{change.problem}</Banner>}
        <p>{t('payx.confirm.waiting', { count: formatInteger(waiting, numbers) })}</p>
        <Banner tone="warning">{t(alone ? 'payx.confirm.final.alone' : 'payx.confirm.final')}</Banner>
        <DateField label={t('payx.confirm.date')} isRequired value={date} onChange={(v) => setDate(v ? parseDate(v.toString()) : null)} />
        <TextField label={t('payx.confirm.reference')} isRequired isCode value={reference} onChange={setReference} maxLength={100} />
        <TextAreaField label={t('payx.confirm.reason')} isRequired value={reason} onChange={setReason} maxLength={500} />
        <TextField label={t('payx.confirm.except')} help={t('payx.confirm.except.help')} isCode value={except} onChange={setExcept} error={numbersOnly ? undefined : t('payx.confirm.except.numbers')} />
      </div>
    </Dialog>
  );
}
