// The parts of the payment batch page (slice S1.40a; FR-HRM-PAY-23 to PAY-25, GHR-06): the lines with their actions (full account on request, marks of cheque and cash lines), and the bank's reply
// with paying failed lines again. The reply file is read in the browser and only its text is sent to this system; a full account number is kept in memory while its dialog is open, never stored.
import { useId, useState, type ChangeEvent } from 'react';
import { Link } from 'react-router';
import { useMutation, useQuery } from '@tanstack/react-query';
import { Banner, Button, CheckboxField, DateField, Dialog, EmptyState, ScrollRegion, Skeleton, StatusChip, TextField, useToast } from '@erp/ui';
import { parseDate, type CalendarDate } from '@internationalized/date';
import { formatInteger, useLocaleSettings, useText } from '@erp/i18n';
import { paymentsApi, type BatchDetail, type BatchSummary, type PaymentLine, type ReplyMapping, type ReplyResult } from '../../api/payments';
import { useShell } from '../../shell/context';
import { BATCH_PATH, FILE_MODES, LINE_CHIP, useAmount, useCodeText, useRefusal } from './payments-support';
import './payments-messages';
import './runs.css';

// ------------------------------------------------------------------------------------------------------------------ lines
export function LinesPart({ data, onChanged, onMore }: { data: BatchDetail; onChanged: () => Promise<unknown>; onMore: () => void }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const { numbers } = useLocaleSettings();
  const codes = useCodeText();
  const amount = useAmount(data.batch.currencyCode);
  const [revealing, setRevealing] = useState<PaymentLine | null>(null);
  const [marking, setMarking] = useState<{ line: PaymentLine; status: 'issued' | 'paid' } | null>(null);
  const mayReveal = can('hrm.payment_lines.reveal');
  const mayMark = writable && can('hrm.pay.payment_status.import');
  const manual = data.batch.mode === 'cheque' || data.batch.mode === 'cash';
  const hasAmounts = data.lines.some((l) => l.amount !== undefined);
  const hasActions = mayReveal || (mayMark && manual);
  return (
    <section aria-label={t('payx.lines.title')} className="erp-stack">
      <h2 className="erp-h3">{t('payx.lines.title')}</h2>
      {data.lines.length === 0 ? <EmptyState title={t('payx.lines.empty')} /> : (
        <>
          <ScrollRegion label={t('payx.lines.table')}>
            <table className="erp-table erp-run-table">
              <caption className="erp-visually-hidden">{t('payx.lines.table')}</caption>
              <thead><tr>
                <th scope="col">{t('payx.lines.col.no')}</th><th scope="col">{t('payx.lines.col.reference')}</th><th scope="col">{t('payx.lines.col.employee')}</th><th scope="col">{t('payx.lines.col.mode')}</th>
                <th scope="col">{t('payx.lines.col.status')}</th><th scope="col">{t('payx.lines.col.account')}</th><th scope="col">{t('payx.lines.col.iban')}</th>
                {hasAmounts && <th scope="col">{t('payx.lines.col.amount')}</th>}
                <th scope="col">{t('payx.lines.col.bankReference')}</th><th scope="col">{t('payx.lines.col.reason')}</th><th scope="col">{t('payx.lines.col.reissued')}</th>
                {hasActions && <th scope="col">{t('payx.lines.col.actions')}</th>}
              </tr></thead>
              <tbody>
                {data.lines.map((l) => (
                  <tr key={l.id}>
                    <th scope="row">{formatInteger(l.lineNo, numbers)}</th>
                    <td><bdi>{l.reference}</bdi></td>
                    <td><bdi>{l.employeeNo ?? l.employmentId}</bdi></td>
                    <td>{codes.mode(l.mode)}</td>
                    <td><StatusChip status={LINE_CHIP[l.status] ?? 'info'} label={codes.line(l.status)} /></td>
                    <td><bdi>{l.accountNumber ?? ''}</bdi></td>
                    <td><bdi>{l.iban ?? ''}</bdi></td>
                    {hasAmounts && <td>{amount(l.amount)}</td>}
                    <td><bdi>{l.bankReference ?? ''}</bdi></td>
                    <td>{l.failureReason ?? ''}</td>
                    <td>{l.reissuedInLineId ? <bdi>{data.lines.find((x) => x.id === l.reissuedInLineId)?.reference ?? l.reissuedInLineId}</bdi> : ''}</td>
                    {hasActions && (
                      <td>
                        <div className="erp-row erp-wrap">
                          {mayReveal && (l.accountNumber || l.iban) && <Button variant="quiet" aria-label={t('payx.reveal.aria', { no: formatInteger(l.lineNo, numbers) })} onPress={() => setRevealing(l)}>{t('payx.reveal')}</Button>}
                          {mayMark && manual && l.status === 'pending' && data.batch.mode === 'cheque' && (
                            <Button variant="secondary" aria-label={t('payx.mark.issued.aria', { no: formatInteger(l.lineNo, numbers) })} onPress={() => setMarking({ line: l, status: 'issued' })}>{t('payx.mark.issued')}</Button>
                          )}
                          {mayMark && manual && (l.status === 'pending' || l.status === 'issued') && (
                            <Button variant="secondary" aria-label={t('payx.mark.paid.aria', { no: formatInteger(l.lineNo, numbers) })} onPress={() => setMarking({ line: l, status: 'paid' })}>{t('payx.mark.paid')}</Button>
                          )}
                        </div>
                      </td>
                    )}
                  </tr>
                ))}
              </tbody>
            </table>
          </ScrollRegion>
          <p className="erp-muted" role="status">{t('payx.lines.shown', { shown: formatInteger(data.lines.length, numbers), total: formatInteger(data.total, numbers) })}</p>
          {data.lines.length < data.total && <div className="erp-row"><Button variant="secondary" onPress={onMore}>{t('payx.lines.more')}</Button></div>}
        </>
      )}
      {revealing && <RevealDialog line={revealing} onClose={() => setRevealing(null)} />}
      {marking && <MarkDialog line={marking.line} status={marking.status} mode={data.batch.mode} onClose={() => setMarking(null)} onDone={async () => { setMarking(null); await onChanged(); }} />}
    </section>
  );
}

/** The full account of one line: read when the dialog opens (the server records it), shown while it is open and dropped when it closes. */
function RevealDialog({ line, onClose }: { line: PaymentLine; onClose: () => void }) {
  const { t } = useText();
  const { numbers } = useLocaleSettings();
  const refusal = useRefusal();
  const reveal = useQuery({ queryKey: ['hrm', 'payment-reveal', line.id], queryFn: () => paymentsApi.reveal(line.id), gcTime: 0, staleTime: 0, retry: false });
  return (
    <Dialog title={t('payx.reveal.title', { no: formatInteger(line.lineNo, numbers) })} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={() => <Button variant="secondary" onPress={onClose}>{t('payx.close')}</Button>}>
      <div className="erp-stack">
        {reveal.isPending && <Skeleton lines={2} />}
        {reveal.isError && <Banner tone="danger">{refusal(reveal.error)}</Banner>}
        {reveal.data && (
          <>
            <p className="erp-muted">{t('payx.reveal.note')}</p>
            <dl className="erp-run-facts">
              <dt>{t('payx.reveal.account')}</dt><dd><bdi className="erp-code">{reveal.data.accountNumber ?? ''}</bdi></dd>
              <dt>{t('payx.reveal.iban')}</dt><dd><bdi className="erp-code">{reveal.data.iban ?? ''}</bdi></dd>
            </dl>
          </>
        )}
      </div>
    </Dialog>
  );
}

function MarkDialog({ line, status, mode, onClose, onDone }: { line: PaymentLine; status: 'issued' | 'paid'; mode: string; onClose: () => void; onDone: () => Promise<void> }) {
  const { t } = useText();
  const toast = useToast();
  const refusal = useRefusal();
  const { numbers } = useLocaleSettings();
  const [reference, setReference] = useState('');
  const [date, setDate] = useState<CalendarDate | null>(null);
  const [problem, setProblem] = useState<string | null>(null);
  const no = formatInteger(line.lineNo, numbers);
  const send = useMutation({
    mutationFn: () => paymentsApi.mark(line.id, { status, ...(reference.trim() ? { reference: reference.trim() } : {}), ...(date ? { valueDate: date.toString() } : {}) }),
    onSuccess: async (answer) => { toast.success(answer.runPaid ? t('payx.mark.runPaid') : t('payx.mark.done')); await onDone(); },
    onError: (e) => setProblem(refusal(e)),
  });
  return (
    <Dialog title={t(status === 'issued' ? 'payx.mark.title.issued' : 'payx.mark.title.paid', { no })} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={() => (
        <>
          <Button variant="secondary" onPress={onClose}>{t('payx.cancel')}</Button>
          <Button variant="primary" isPending={send.isPending} onPress={() => { setProblem(null); send.mutate(); }}>{t('payx.mark.send')}</Button>
        </>
      )}>
      <div className="erp-stack">
        {problem && <Banner tone="danger">{problem}</Banner>}
        <TextField label={t(mode === 'cheque' ? 'payx.mark.reference.cheque' : 'payx.mark.reference.cash')} isCode value={reference} onChange={setReference} maxLength={100} />
        <DateField label={t('payx.mark.date')} value={date} onChange={(v) => setDate(v ? parseDate(v.toString()) : null)} />
      </div>
    </Dialog>
  );
}

// ------------------------------------------------------------------------------------------------------------------ reply
const readText = (file: File): Promise<string> => new Promise((resolve, reject) => {
  const reader = new FileReader();
  reader.onload = () => resolve(typeof reader.result === 'string' ? reader.result : '');
  reader.onerror = () => reject(new Error('read'));
  reader.readAsText(file);
});
const words = (text: string) => text.split(',').map((w) => w.trim()).filter(Boolean);

export function ReplyPart({ batch, lines, onChanged }: { batch: BatchSummary; lines: PaymentLine[]; onChanged: () => Promise<unknown> }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const refusal = useRefusal();
  const codes = useCodeText();
  const toast = useToast();
  const { numbers } = useLocaleSettings();
  const fileId = useId();
  const [content, setContent] = useState<string | null>(null);
  const [fileName, setFileName] = useState<string | null>(null);
  const [readError, setReadError] = useState(false);
  const [own, setOwn] = useState(false);
  const [layout, setLayout] = useState({ delimiter: ',', referenceColumn: '', statusColumn: '', paid: '', failed: '', bankReferenceColumn: '', reasonColumn: '', dateColumn: '', dateFormat: '' });
  const [hasHeader, setHasHeader] = useState(true);
  const [result, setResult] = useState<ReplyResult | null>(null);
  const [problem, setProblem] = useState<string | null>(null);
  const [reissued, setReissued] = useState<BatchSummary[] | null>(null);
  const set = (k: keyof typeof layout) => (v: string) => setLayout((l) => ({ ...l, [k]: v }));
  const mayImport = writable && can('hrm.pay.payment_status.import') && FILE_MODES.has(batch.mode);
  const open = batch.status === 'downloaded' || batch.status === 'partially_paid';
  const mayReissue = writable && can('hrm.payment_lines.reissue') && lines.some((l) => l.status === 'failed' && !l.reissuedInLineId);
  const mapping = (): ReplyMapping | null => own ? {
    delimiter: layout.delimiter, hasHeader, referenceColumn: layout.referenceColumn.trim(), statusColumn: layout.statusColumn.trim(), paidValues: words(layout.paid), failedValues: words(layout.failed),
    ...(layout.bankReferenceColumn.trim() ? { bankReferenceColumn: layout.bankReferenceColumn.trim() } : {}), ...(layout.reasonColumn.trim() ? { reasonColumn: layout.reasonColumn.trim() } : {}),
    ...(layout.dateColumn.trim() ? { dateColumn: layout.dateColumn.trim() } : {}), ...(layout.dateFormat.trim() ? { dateFormat: layout.dateFormat.trim() } : {}),
  } : null;
  const layoutOk = !own || (layout.delimiter !== '' && layout.referenceColumn.trim() !== '' && layout.statusColumn.trim() !== '' && words(layout.paid).length > 0 && words(layout.failed).length > 0);
  const send = useMutation({
    mutationFn: () => paymentsApi.statusImport(batch.id, content ?? '', mapping(), fileName),
    onSuccess: async (answer) => { setResult(answer); setProblem(null); await onChanged(); },
    onError: (e) => setProblem(refusal(e)),
  });
  const reissue = useMutation({
    mutationFn: () => paymentsApi.reissue(batch.id),
    onSuccess: async (answer) => { setReissued(answer.items); toast.success(t('payx.reissue.done')); setProblem(null); await onChanged(); },
    onError: (e) => setProblem(refusal(e)),
  });
  const choose = async (event: ChangeEvent<HTMLInputElement>) => {
    const file = event.target.files?.[0] ?? null;
    setReadError(false);
    setContent(null);
    setFileName(file?.name ?? null);
    if (!file) return;
    try { setContent(await readText(file)); } catch { setReadError(true); }
  };
  if (!(mayImport && (open || result)) && !mayReissue && !reissued) return null;
  return (
    <section aria-label={t('payx.reply.title')} className="erp-stack">
      <h2 className="erp-h3">{t('payx.reply.title')}</h2>
      {problem && <Banner tone="danger">{problem}</Banner>}
      {mayImport && open && (
        <div className="erp-stack">
          <p>{t('payx.reply.intro')}</p>
          <div className="erp-stack">
            <label htmlFor={fileId}><strong>{t('payx.reply.file')}</strong></label>
            <input id={fileId} type="file" accept=".csv,.txt,.tsv,text/csv,text/plain" onChange={(e) => { void choose(e); }} />
            {fileName && content !== null && <span className="erp-help">{t('payx.reply.file.chosen', { name: fileName })}</span>}
            {readError && <span role="alert" className="erp-field-error">{t('payx.reply.readError')}</span>}
          </div>
          <CheckboxField label={t('payx.reply.layout.own')} isSelected={own} onChange={setOwn} />
          {!own && <p className="erp-muted">{t('payx.reply.layout.example')}</p>}
          {own && (
            <div className="erp-stack">
              <TextField label={t('payx.reply.delimiter')} isCode maxLength={1} value={layout.delimiter} onChange={set('delimiter')} />
              <CheckboxField label={t('payx.reply.hasHeader')} isSelected={hasHeader} onChange={setHasHeader} />
              <TextField label={t('payx.reply.referenceColumn')} isCode isRequired value={layout.referenceColumn} onChange={set('referenceColumn')} />
              <TextField label={t('payx.reply.statusColumn')} isCode isRequired value={layout.statusColumn} onChange={set('statusColumn')} />
              <TextField label={t('payx.reply.paidValues')} isRequired value={layout.paid} onChange={set('paid')} />
              <TextField label={t('payx.reply.failedValues')} isRequired value={layout.failed} onChange={set('failed')} />
              <TextField label={t('payx.reply.bankReferenceColumn')} isCode value={layout.bankReferenceColumn} onChange={set('bankReferenceColumn')} />
              <TextField label={t('payx.reply.reasonColumn')} isCode value={layout.reasonColumn} onChange={set('reasonColumn')} />
              <TextField label={t('payx.reply.dateColumn')} isCode value={layout.dateColumn} onChange={set('dateColumn')} />
              <TextField label={t('payx.reply.dateFormat')} isCode value={layout.dateFormat} onChange={set('dateFormat')} />
            </div>
          )}
          <div className="erp-row"><Button variant="primary" isPending={send.isPending} isDisabled={content === null || content === '' || !layoutOk} onPress={() => { setProblem(null); send.mutate(); }}>{t('payx.reply.send')}</Button></div>
        </div>
      )}
      {result && (
        <div className="erp-stack" role="status" aria-label={t('payx.reply.result')}>
          <h3 className="erp-h4">{t('payx.reply.result')}</h3>
          <ul className="erp-row erp-wrap">
            <li>{t('payx.reply.rows', { count: formatInteger(result.rows, numbers) })}</li>
            <li>{t('payx.reply.paid', { count: formatInteger(result.paid, numbers) })}</li>
            <li>{t('payx.reply.failed', { count: formatInteger(result.failed, numbers) })}</li>
            <li>{t('payx.reply.unchanged', { count: formatInteger(result.unchanged, numbers) })}</li>
          </ul>
          <p>{t('payx.reply.batchStatus', { status: codes.batch(result.batchStatus) })}</p>
          {result.runPaid && <Banner tone="success">{t('payx.reply.runPaid')}</Banner>}
          {result.unknown.length > 0 && (
            <div className="erp-stack">
              <h3 className="erp-h4">{t('payx.reply.unknown')}</h3>
              <ScrollRegion label={t('payx.reply.unknown.table')}>
                <table className="erp-table erp-run-table">
                  <caption className="erp-visually-hidden">{t('payx.reply.unknown.table')}</caption>
                  <thead><tr><th scope="col">{t('payx.reply.unknown.col.row')}</th><th scope="col">{t('payx.reply.unknown.col.reference')}</th><th scope="col">{t('payx.reply.unknown.col.other')}</th></tr></thead>
                  <tbody>{result.unknown.map((u) => <tr key={`${u.rowNo}-${u.reference}`}><th scope="row">{formatInteger(u.rowNo, numbers)}</th><td><bdi>{u.reference}</bdi></td><td>{u.otherBatch ? t('payx.reply.unknown.other') : t('payx.reply.unknown.none')}</td></tr>)}</tbody>
                </table>
              </ScrollRegion>
            </div>
          )}
          {result.rejected.length > 0 && (
            <div className="erp-stack">
              <h3 className="erp-h4">{t('payx.reply.rejected')}</h3>
              <ScrollRegion label={t('payx.reply.rejected.table')}>
                <table className="erp-table erp-run-table">
                  <caption className="erp-visually-hidden">{t('payx.reply.rejected.table')}</caption>
                  <thead><tr><th scope="col">{t('payx.reply.rejected.col.row')}</th><th scope="col">{t('payx.reply.rejected.col.problem')}</th></tr></thead>
                  <tbody>{result.rejected.map((r) => <tr key={`${r.rowNo}-${r.problem}`}><th scope="row">{formatInteger(r.rowNo, numbers)}</th><td>{codes.replyProblem(r.problem)}</td></tr>)}</tbody>
                </table>
              </ScrollRegion>
            </div>
          )}
        </div>
      )}
      {mayReissue && (
        <div className="erp-stack">
          <p className="erp-muted">{t('payx.reissue.help')}</p>
          <div className="erp-row"><Button variant="secondary" isPending={reissue.isPending} onPress={() => { setProblem(null); reissue.mutate(); }}>{t('payx.reissue')}</Button></div>
        </div>
      )}
      {reissued && reissued.length > 0 && (
        <ul className="erp-stack">{reissued.map((b) => <li key={b.id}><Link className="erp-link" to={`${BATCH_PATH}/${b.id}`}>{t('payx.reissue.open', { no: b.batchNo })}</Link></li>)}</ul>
      )}
    </section>
  );
}
