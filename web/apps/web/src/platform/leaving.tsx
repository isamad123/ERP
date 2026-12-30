// A customer who leaves (slice G19, R-3372 to R-3379; FR-ADM-PLT-11, FR-KRN-TEN-10): closed first, deleted after the waiting time, each step asked by one person and approved by
// another; what still stands in the way is the server's own list. An approved deletion is started by typing the customer's code, shows its steps, and ends in a signed certificate.
import { useRef, useState, type ReactNode } from 'react';
import { Link as RouterLink } from 'react-router';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, CheckboxField, ErrorPanel, SelectField, Skeleton, StatusChip, TextAreaField, TextField, useToast } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { customersApi, leavingApi, type Leaving } from './api';
import { DAY, StepDialog, useWords } from './leaving-parts';
import './leaving-messages';

type Step = 'close' | 'copy' | 'delete' | 'start' | 'stay' | 'outside';

export default function LeavingTab({ code, can }: { code: string; can: (permission: string) => boolean }) {
  const { t, day, moment, number } = useWords();
  const toast = useToast();
  const client = useQueryClient();
  const [step, setStep] = useState<Step | null>(null);
  const [counting, setCounting] = useState(false);
  const view = useQuery({ queryKey: ['platform', 'customer', code, 'leaving'], queryFn: ({ signal }) => leavingApi.get(code, signal), refetchInterval: (q) => q.state.data?.running ? 2000 : false });
  if (view.isPending) return <Skeleton lines={5} />;
  if (!view.data) return <ErrorPanel message={t('pcl.loadError')} action={<Button variant="primary" onPress={() => { void view.refetch(); }}>{t('pcc.retry')}</Button>} />;
  const v = view.data;
  const c = v.closing?.status === 'cancelled' ? null : v.closing;
  const lifecycle = can('platform.tenants.lifecycle');
  const mayDelete = can('platform.tenants.delete');
  const repeat = c?.repeatsCertificateNo ?? null;
  const count = async () => {
    setCounting(true);
    try {
      const answer = await leavingApi.count(code);
      if (!answer.every((a) => a.ok)) toast.error(t('pcl.count.failed'));
    } catch { toast.error(t('pcl.count.failed')); }
    setCounting(false);
    void client.invalidateQueries({ queryKey: ['platform', 'customer', code] });
  };
  const begin = (label: MessageKey) => <Button variant="danger" onPress={() => setStep('start')}>{t(label)}</Button>;
  return (
    <div className="erp-stack">
      <div className="erp-stack erp-console-noprint">
        <h2>{t('pcl.title')}</h2>
        {view.isError && <Banner tone="warning">{t('pcl.loadError')}</Banner>}
        {(!c || c.status === 'closed') && <p>{t('pcl.intro')}</p>}
        {v.request?.status === 'pending' && <Banner tone="info" action={<RouterLink to="/requests">{t('pcl.waiting.open')}</RouterLink>}>{t('pcl.waiting', { kind: t(`pcc.kind.${v.request.kind}` as MessageKey) })}</Banner>}
        {!c && (
          <>
            <Unmet keys={v.unmet.filter((k) => k !== 'errors.platform.offboarding.not_closed')} />
            {lifecycle && !v.request && (v.customerStatus === 'active' || v.customerStatus === 'suspended') && <div><Button variant="danger" onPress={() => setStep('close')}>{t('pcl.close')}</Button></div>}
          </>
        )}
        {c && (
          <dl className="erp-console-facts">
            <Fact label={t('pcl.closedAt')}>{moment(c.closedAt)}</Fact>
            <Fact label={t('pcc.dialog.reason')}>{c.reason}</Fact>
            <Fact label={t('pcl.contact.name')}>{c.contactName}, {c.contactEmail}</Fact>
            <Fact label={t('pcl.notice')}>{c.noticeSentAt ? t('pcl.notice.sent') : t('pcl.notice.unsent', { name: c.contactName, email: c.contactEmail })}</Fact>
            <Fact label={t('pcl.copy')}>{!c.copy ? t('pcl.copy.none') : <>{t(`pcl.copy.${c.copy.state}` as MessageKey)}. {t(`pcl.copy.by.${c.copy.via}` as MessageKey, { by: c.copy.by })}, {moment(c.copy.at)}{c.copy.statement && <><br />{c.copy.statement}</>}</>}</Fact>
            {c.status === 'closed' && (
              <>
                <Fact label={t('pcl.period')}>{v.legalKeepDays === null ? t('pcl.period.unset') : t('pcl.period.days', { days: number(v.legalKeepDays) })}</Fact>
                <Fact label={t('pcl.firstDay')}>{repeat ? t('pcl.firstDay.repeat', { number: repeat }) : v.firstDay ? day(v.firstDay) : t('pcl.firstDay.unknown')}</Fact>
                <Fact label={t('pcl.held')}>{v.filesHeld === null || !v.countedAt ? t('pcl.held.unknown') : t('pcl.held.count', { n: number(v.filesHeld), when: moment(v.countedAt) })}</Fact>
              </>
            )}
          </dl>
        )}
        {c?.status === 'closed' && (
          <>
            {c.errorCode && <Banner tone="warning">{t('pcl.stopped.before')} <Stop code={c.errorCode} places={c.places} /></Banner>}
            {v.unmet.length > 0 ? <><h3>{t('pcl.unmet')}</h3><Unmet keys={v.unmet} /></> : !v.request && <Banner tone="success">{t('pcl.met')}</Banner>}
            {v.request?.status === 'approved' && v.request.kind === 'tenant_delete' && !mayDelete && <p>{t('pcl.start.other')}</p>}
            <div className="erp-console-filter-actions erp-wrap">
              <Button variant="secondary" isPending={counting} onPress={() => { void count(); }}>{t('pcl.count')}</Button>
              {lifecycle && <Button variant="secondary" onPress={() => setStep('copy')}>{t('pcl.copy.record')}</Button>}
              {lifecycle && !v.request && v.unmet.length === 0 && <Button variant="danger" onPress={() => setStep('delete')}>{t('pcl.delete.ask')}</Button>}
              {mayDelete && !v.running && v.request?.status === 'approved' && v.request.kind === 'tenant_delete' && begin('pcl.start')}
              {lifecycle && v.request?.kind !== 'tenant_resume' && !v.running && <Button variant="secondary" onPress={() => setStep('stay')}>{t('pcl.stay')}</Button>}
            </div>
          </>
        )}
        {(v.running || c?.status === 'deleting') && c && <Progress v={v} />}
        {c?.status === 'deleting' && !v.running && mayDelete && <div>{begin('pcl.goOn')}</div>}
      </div>
      {c?.status === 'deleted' && <CertificateView code={code} v={v} confirm={lifecycle ? () => setStep('outside') : null} />}
      {step === 'close' && <CloseForm code={code} onClose={() => setStep(null)} />}
      {step === 'copy' && <CopyForm code={code} onClose={() => setStep(null)} />}
      {step === 'delete' && <DeleteForm v={v} onClose={() => setStep(null)} />}
      {step === 'start' && <StartForm v={v} onClose={() => setStep(null)} />}
      {step === 'stay' && <NoteForm title={t('pcl.stay')} effect={t('pcl.stay.effect', { state: t(c?.statusBefore === 'suspended' ? 'pcc.status.suspended' : 'pcc.status.active') })} label={t('pcc.dialog.reason')} done={t('pcl.asked')} send={(note) => customersApi.askResume(code, note)} onClose={() => setStep(null)} />}
      {step === 'outside' && <NoteForm title={t('pcl.cert.confirm')} effect={c?.outsideCopiesNote ?? ''} label={t('pcl.cert.confirm.note')} done={t('pcl.done')} send={(note) => leavingApi.outsideGone(code, note)} onClose={() => setStep(null)} />}
    </div>
  );
}

const Fact = ({ label, children }: { label: string; children: ReactNode }) => <div><dt>{label}</dt><dd><bdi>{children}</bdi></dd></div>;

/** The conditions the server says are not met, in words; a key this page does not know is shown as the general refusal, never left out. */
function Unmet({ keys }: { keys: string[] }) {
  const { t, has } = useText();
  return keys.length === 0 ? null : <ul>{keys.map((k) => <li key={k}>{t(has(k) ? k as MessageKey : 'pc.error.generic')}</li>)}</ul>;
}

function Stop({ code, places }: { code: string; places: string[] }) {
  const { t, has } = useText();
  const key = `pcl.stop.${code}`;
  return <>{t(has(key) ? key as MessageKey : 'pcl.stop.failed')} {places.length > 0 && <bdi>{t('pcl.stopped.where', { places: places.join(', ') })}</bdi>}</>;
}

function Progress({ v }: { v: Leaving }) {
  const { t, moment } = useWords();
  const done = new Map(v.closing?.steps.map((s): [string, string] => [s.step, s.at]));
  if (v.closing?.deletionStartedAt) done.set('look', v.closing.deletionStartedAt); // the look comes before the deletion begins, so it is not among its steps
  const next = v.steps.find((s) => !done.has(s));
  return (
    <div className="erp-stack">
      {v.running ? <Banner tone="info">{t('pcl.running')}</Banner> : <Banner tone="danger">{t('pcl.stopped.midway')} {v.closing?.errorCode && <Stop code={v.closing.errorCode} places={v.closing.places} />}</Banner>}
      <h3>{t('pcl.steps')}</h3>
      <ol aria-live="polite">
        {v.steps.map((s) => {
          const at = done.get(s);
          return <li key={s}>{t(`pcl.step.${s}` as MessageKey)} <StatusChip status={at ? 'approved' : v.running && s === next ? 'pending' : 'draft'} label={t(at ? 'pcl.step.done' : v.running && s === next ? 'pcl.step.now' : 'pcl.step.open')} /> {at && moment(at)}</li>;
        })}
      </ol>
    </div>
  );
}

/** The certificate as the page shows and prints it; the file holds the same words with the signature and can be checked without the product. */
function CertificateView({ code, v, confirm }: { code: string; v: Leaving; confirm: (() => void) | null }) {
  const { t, day, moment, number } = useWords();
  const { has } = useText();
  const query = useQuery({ queryKey: ['platform', 'customer', code, 'certificate'], queryFn: ({ signal }) => leavingApi.certificate(code, signal), staleTime: Infinity });
  if (query.isPending) return <Skeleton lines={5} />;
  if (!query.data) return <ErrorPanel message={t('pcl.cert.load')} action={<Button variant="primary" onPress={() => { void query.refetch(); }}>{t('pcc.retry')}</Button>} />;
  const file = query.data;
  const x = file.certificate;
  const c = v.closing;
  const save = () => {
    const url = URL.createObjectURL(new Blob([JSON.stringify({ certificate: x, signature: file.signature, key_id: file.keyId, public_key: file.publicKey, signed: file.signedText, algorithm: file.algorithm }, null, 2)], { type: 'application/json' }));
    const link = document.createElement('a');
    link.href = url;
    link.download = `${file.number}.json`;
    link.click();
    URL.revokeObjectURL(url);
  };
  return (
    <section className="erp-stack" aria-label={t('pcl.cert.title', { number: file.number })}>
      <h2>{t('pcl.cert.title', { number: file.number })}</h2>
      <p>{t('pcl.cert.body', { name: x.customer.name, code: x.customer.code, day: day(x.deleted.finished_at) })}</p>
      <h3>{t('pcl.cert.destroyed')}</h3>
      <dl className="erp-console-facts">{Object.entries(x.destroyed).map(([k, n]) => <Fact key={k} label={has(`pcl.found.${k}`) ? t(`pcl.found.${k}` as MessageKey) : k}>{number(n)}</Fact>)}</dl>
      <h3>{t('pcl.cert.kept')}</h3>
      <ul>{x.kept.map((k) => <li key={k}>{has(`pcl.kept.${k}`) ? t(`pcl.kept.${k}` as MessageKey) : k}</li>)}</ul>
      <h3>{t('pcl.cert.people')}</h3>
      <p>{t('pcl.cert.closed', { asked: x.closed.asked_by, approved: x.closed.approved_by, when: moment(x.closed.at) })}</p>
      <p>{t('pcl.cert.deleted', { asked: x.deleted.asked_by, approved: x.deleted.approved_by, started: x.deleted.started_by, when: moment(x.deleted.started_at) })}</p>
      <p>{t('pcl.copy')}: {x.copy ? t(`pcl.copy.${x.copy.state}` as MessageKey) : t('pcl.copy.none')}</p>
      <h3>{t('pcl.cert.outside')}</h3>
      <p>{x.outside_copies.until ? t('pcl.cert.outside.until', { day: day(x.outside_copies.until), note: x.outside_copies.note }) : t('pcl.cert.outside.none', { note: x.outside_copies.note })}</p>
      {x.servers_not_seen.length > 0 && <p>{t('pcl.cert.notSeen', { servers: x.servers_not_seen.join(', ') })}</p>}
      {!x.exchange_folder_known && <p>{t('pcl.cert.noExchange')}</p>}
      {x.other_files_beside_backups > 0 && <p>{t('pcl.cert.otherFiles', { n: x.other_files_beside_backups })}{c && c.otherFiles.length > 0 && <bdi className="erp-console-noprint"> {t('pcl.stopped.where', { places: c.otherFiles.join(', ') })}</bdi>}</p>}
      {c?.outsideConfirmedAt && <p>{t('pcl.cert.confirmed', { when: moment(c.outsideConfirmedAt), by: c.outsideConfirmedBy ?? '' })}</p>}
      <p className="erp-muted">{t('pcl.cert.signature', { key: file.keyId })}</p>
      <div className="erp-console-filter-actions erp-wrap erp-console-noprint">
        <Button variant="primary" onPress={save}>{t('pcl.cert.save')}</Button>
        <Button variant="secondary" onPress={() => window.print()}>{t('pcl.cert.print')}</Button>
        {confirm && c?.outsideCopiesUntil && !c.outsideConfirmedAt && <Button variant="secondary" onPress={confirm}>{t('pcl.cert.confirm')}</Button>}
      </div>
    </section>
  );
}

function CloseForm({ code, onClose }: { code: string; onClose: () => void }) {
  const { t } = useText();
  const [f, setF] = useState({ reason: '', name: '', email: '', agreed: '' });
  const [repeat, setRepeat] = useState(false);
  const [file, setFile] = useState<{ name: string; text: string } | null>(null);
  const input = useRef<HTMLInputElement>(null);
  const set = (key: keyof typeof f) => (value: string) => setF({ ...f, [key]: value });
  return (
    <StepDialog title={t('pcl.close')} effect={t('pcl.close.effect')} danger action={t('pcc.dialog.send')} done={t('pcl.asked')} onClose={onClose}
      ready={Boolean(f.reason.trim() && f.name.trim() && f.email.trim()) && (!f.agreed || DAY.test(f.agreed)) && (!repeat || file !== null)}
      send={() => leavingApi.close(code, { reason: f.reason.trim(), contactName: f.name.trim(), contactEmail: f.email.trim(), agreedUntil: f.agreed || null, earlierCertificate: repeat ? file?.text ?? null : null })}>
      <Banner tone="warning">{t('pcl.close.first')}</Banner>
      <TextAreaField label={t('pcc.dialog.reason')} help={t('pcc.dialog.reasonHelp')} value={f.reason} onChange={set('reason')} isRequired maxLength={500} />
      <TextField label={t('pcl.contact.name')} help={t('pcl.contact.help')} value={f.name} onChange={set('name')} isRequired maxLength={200} />
      <TextField label={t('pcl.contact.email')} value={f.email} onChange={set('email')} isRequired isCode />
      <TextField label={t('pcl.agreed')} help={t('pcl.agreed.help')} value={f.agreed} onChange={set('agreed')} isCode />
      <CheckboxField label={t('pcl.repeat')} isSelected={repeat} onChange={setRepeat} />
      {repeat && (
        <div>
          <p>{t('pcl.repeat.help')}</p>
          <input ref={input} className="erp-visually-hidden" type="file" accept=".json,application/json" aria-label={t('pcl.chooseFile')} tabIndex={-1}
            onChange={(e) => { const chosen = e.target.files?.[0]; if (chosen) void chosen.text().then((text) => setFile({ name: chosen.name, text })); }} />
          <Button variant="secondary" onPress={() => input.current?.click()}>{t('pcl.chooseFile')}</Button> {file && <bdi className="erp-code">{file.name}</bdi>}
        </div>
      )}
    </StepDialog>
  );
}

function CopyForm({ code, onClose }: { code: string; onClose: () => void }) {
  const { t } = useText();
  const [state, setState] = useState('');
  const [words, setWords] = useState('');
  return (
    <StepDialog title={t('pcl.copy.record')} effect={t('pcl.copy.record.effect')} action={t('pcc.dialog.send')} done={t('pcl.done')} onClose={onClose} ready={state !== '' && words.trim().length >= 20}
      send={() => leavingApi.copy(code, state, words.trim())}>
      <SelectField label={t('pcl.copy.state')} value={state} onChange={(s) => setState(s)} isRequired options={[{ id: 'received', label: t('pcl.copy.received') }, { id: 'declined', label: t('pcl.copy.declined') }]} />
      <TextAreaField label={t('pcl.copy.words')} help={t('pcl.copy.words.help')} value={words} onChange={setWords} isRequired maxLength={1000} />
    </StepDialog>
  );
}

function DeleteForm({ v, onClose }: { v: Leaving; onClose: () => void }) {
  const { t, number } = useWords();
  const [f, setF] = useState({ reason: '', until: '', note: '' });
  const [settled, setSettled] = useState(false);
  const [none, setNone] = useState(false);
  const [held] = useState(v.filesHeld); // what this person saw and settles; another number later is refused by the server
  const repeat = Boolean(v.closing?.repeatsCertificateNo);
  const set = (key: keyof typeof f) => (value: string) => setF({ ...f, [key]: value });
  return (
    <StepDialog title={t('pcl.delete.ask')} effect={t('pcl.delete.effect')} danger action={t('pcc.dialog.send')} done={t('pcl.asked')} onClose={onClose}
      ready={Boolean(f.reason.trim()) && (settled || repeat) && f.note.trim().length >= 5 && (none || DAY.test(f.until))}
      send={() => leavingApi.askDelete(v.customer, { reason: f.reason.trim(), filesHeld: held, holdsSettled: settled, noOutsideCopies: none, outsideCopiesUntil: none ? null : f.until, outsideCopiesNote: f.note.trim() })}>
      <TextAreaField label={t('pcc.dialog.reason')} help={t('pcc.dialog.reasonHelp')} value={f.reason} onChange={set('reason')} isRequired maxLength={500} />
      {!repeat && <CheckboxField label={t('pcl.delete.settled', { n: number(held ?? 0) })} isSelected={settled} onChange={setSettled} />}
      <CheckboxField label={t('pcl.outside.none')} isSelected={none} onChange={setNone} />
      <TextField label={t('pcl.outside.until')} help={t('pcl.outside.until.help')} value={none ? '' : f.until} onChange={set('until')} isDisabled={none} isCode />
      <TextAreaField label={t('pcl.outside.note')} value={f.note} onChange={set('note')} isRequired maxLength={500} />
    </StepDialog>
  );
}

function StartForm({ v, onClose }: { v: Leaving; onClose: () => void }) {
  const { t } = useText();
  const [typed, setTyped] = useState('');
  return (
    <StepDialog title={t(v.closing?.status === 'deleting' ? 'pcl.goOn' : 'pcl.start')} effect={t('pcl.start.effect', { name: v.name })} danger action={t(v.closing?.status === 'deleting' ? 'pcl.goOn' : 'pcl.start')}
      done={t('pcl.running')} onClose={onClose} ready={typed === v.customer} send={() => leavingApi.start(v.customer, typed)}>
      <TextField label={t('pcl.start.type', { code: v.customer })} value={typed} onChange={setTyped} isRequired isCode autoComplete="off" />
    </StepDialog>
  );
}

function NoteForm({ title, effect, label, done, send, onClose }: { title: string; effect: string; label: string; done: string; send: (note: string) => Promise<unknown>; onClose: () => void }) {
  const { t } = useText();
  const [note, setNote] = useState('');
  return (
    <StepDialog title={title} effect={effect} action={t('pcc.dialog.send')} done={done} onClose={onClose} ready={Boolean(note.trim())} send={() => send(note.trim())}>
      <TextAreaField label={label} value={note} onChange={setNote} isRequired maxLength={500} />
    </StepDialog>
  );
}
