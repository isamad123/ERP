// The person's own second step (slice S1.95 item 3; FR-KRN-IAM-02, FR-ADM-USR-10; R-2906, R-2907): list, add, remove, new recovery codes. The authenticator's key and the recovery codes are in the state of the open
// dialog and nowhere else; the codes are shown once, in a dialog that closes only by its own button. The proof (password or code) is checked by the server at every step.
// When no answer came the list is read again: a step that is in use now is said to be, and codes that were made and never shown are made anew (R-3001).
import { useId, useState, type FormEvent } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, CopyButton, Dialog, OneTimeCodeField, PasswordField, QrCode, RadioGroupField, StatusChip, TextField, useToast } from '@erp/ui';
import { useText } from '@erp/i18n';
import { account, type Proof, type SecondStep, type SecondStepStart } from '../../api/self';
import { ApiProblem } from '../../api/client';
import { meKey, useShell } from '../../shell/context';
import { Loaded, useSelfAnswer, useWhen } from './self-parts';

const KEY = ['iam', 'self', 'steps'] as const;
const WRONG = 'errors.auth.reauthentication_failed';
type Open = { kind: 'add' } | { kind: 'codes' } | { kind: 'remove'; step: SecondStep; last: boolean } | null;

export default function SecondSteps() {
  const { t } = useText();
  const { me, writable } = useShell();
  const when = useWhen();
  const client = useQueryClient();
  const [open, setOpen] = useState<Open>(null);
  const [codes, setCodes] = useState<string[] | null>(null);
  /** Recovery codes that may have been made and never reached the page: with a first step (its id), or new ones. */
  const [unshown, setUnshown] = useState<{ step: string | null } | null>(null);
  const steps = useQuery({ queryKey: KEY, queryFn: ({ signal }) => account.steps(signal), refetchOnMount: 'always' });
  const name = (s: SecondStep) => s.label ?? t(`self.mfa.${s.kind}`);
  const active = (steps.data ?? []).filter((s) => s.status === 'active');
  const authenticator = active.some((s) => s.kind === 'totp');
  const lost = unshown !== null && (unshown.step === null ? active.length > 0 : active.some((s) => s.id === unshown.step));
  /** Reads the list again; what it holds now, or what it held when the server cannot be reached. */
  const reread = async () => {
    await client.invalidateQueries({ queryKey: KEY });
    return client.getQueryData<SecondStep[]>(KEY) ?? [];
  };
  /** The confirmation got no answer: true when the step is in use after all. */
  const confirmedAfterAll = async (id: string) => {
    const first = active.every((s) => s.id === id); // the server makes recovery codes with the first step only
    if (first) setUnshown({ step: id });
    if (!(await reread()).some((s) => s.id === id && s.status === 'active')) return false;
    setOpen(first ? { kind: 'codes' } : null);
    void client.invalidateQueries({ queryKey: meKey });
    return true;
  };
  const done = (made?: string[]) => {
    setOpen(null);
    if (made && made.length > 0) { setCodes(made); setUnshown(null); }
    void client.invalidateQueries({ queryKey: KEY });
    void client.invalidateQueries({ queryKey: meKey });
  };
  const unshownText = t(unshown?.step ? 'self.mfa.unshown' : 'self.mfa.codes.unsure');
  return (
    <section className="erp-card erp-self-card erp-stack" aria-labelledby="self-steps">
      <h2 id="self-steps">{t('self.mfa.title')}</h2>
      <p className="erp-muted">{t('self.mfa.help')}</p>
      {lost && !open && <Banner tone="warning" action={<div><Button isDisabled={!writable} onPress={() => setOpen({ kind: 'codes' })}>{t('self.mfa.codes.make')}</Button></div>}>{unshownText}</Banner>}
      <Loaded query={steps}>
        {(items) => (
          <>
            {items.length === 0 ? <p><strong>{t('self.mfa.none')}.</strong> {t('self.mfa.none.body')}</p> : (
              <ul className="erp-self-list" aria-label={t('self.mfa.list')}>
                {items.map((s) => (
                  <li key={s.id}>
                    <div className="erp-self-main">
                      <strong><bdi>{name(s)}</bdi></strong>
                      <span className="erp-muted">{t(`self.mfa.${s.kind}`)} · {t('self.mfa.added', { date: when(s.createdAt) })} · {s.lastUsedAt ? t('self.mfa.used', { date: when(s.lastUsedAt) }) : t('self.mfa.unused')}</span>
                    </div>
                    <span className="erp-row erp-wrap">
                      <StatusChip status={s.status === 'active' ? 'active' : 'pending'} label={t(s.status === 'active' ? 'self.mfa.active' : 'self.mfa.pending')} />
                      <Button aria-label={t('self.mfa.removeOne', { name: name(s) })} isDisabled={!writable}
                        onPress={() => setOpen({ kind: 'remove', step: s, last: s.status === 'active' && active.length === 1 })}>{t('self.mfa.remove')}</Button>
                    </span>
                  </li>
                ))}
              </ul>
            )}
            <div className="erp-row erp-wrap">
              <Button variant="primary" isDisabled={!writable} onPress={() => setOpen({ kind: 'add' })}>{t('self.mfa.add')}</Button>
              {active.length > 0 && <Button isDisabled={!writable} onPress={() => setOpen({ kind: 'codes' })}>{t('self.mfa.codes')}</Button>}
            </div>
          </>
        )}
      </Loaded>
      {open?.kind === 'add' && <AddStep authenticator={authenticator} hasEmail={active.some((s) => s.kind === 'email')} onClose={() => done()} onDone={done} onLost={confirmedAfterAll} />}
      {open?.kind === 'codes' && (
        <Confirmed title={t('self.mfa.codes.title')} action={t('self.mfa.codes.make')} authenticator={authenticator} onClose={() => setOpen(null)}
          run={async (proof) => { done((await account.newRecoveryCodes(proof)).recoveryCodes); }} onLost={() => { setUnshown((u) => u ?? { step: null }); return Promise.resolve(false); }}>
          {lost && <Banner tone="warning">{unshownText}</Banner>}
          <p>{t('self.mfa.codes.body')}</p>
        </Confirmed>
      )}
      {open?.kind === 'remove' && (
        <Removal step={open.step} name={name(open.step)} last={open.last} required={me.mfa.required} authenticator={authenticator} onClose={() => setOpen(null)} onDone={() => done()}
          gone={async (id) => !(await reread()).some((s) => s.id === id)} />
      )}
      {codes && <RecoveryCodes codes={codes} onClose={() => setCodes(null)} />}
    </section>
  );
}

function Removal({ step, name, last, required, authenticator, onClose, onDone, gone }: {
  step: SecondStep; name: string; last: boolean; required: boolean; authenticator: boolean; onClose: () => void; onDone: () => void; gone: (id: string) => Promise<boolean>;
}) {
  const { t } = useText();
  const toast = useToast();
  const removed = () => { toast.success(t('self.mfa.removed')); onDone(); };
  return (
    <Confirmed title={t('self.mfa.remove.title', { name })} action={t('self.mfa.remove')} danger authenticator={authenticator} onClose={onClose}
      run={async (proof) => { await account.removeStep(step.id, proof); removed(); }} onLost={async () => { const is = await gone(step.id); if (is) removed(); return is; }}>
      <p>{t('self.mfa.remove.body')}</p>
      {last && <Banner tone="warning">{t('self.mfa.remove.last')}{required && ` ${t('self.mfa.remove.required')}`}</Banner>}
    </Confirmed>
  );
}

/** The server's words for a wrong proof, and that each one counts (R-3005). */
function useProofRefusal() {
  const { t } = useText();
  const { refusal, unclear } = useSelfAnswer();
  const said = (e: unknown) => refusal(e, t('self.unsure')) + (e instanceof ApiProblem && e.errors.includes(WRONG) ? ` ${t('self.proof.lock')}` : '');
  return { said, unclear };
}

/** The current password or, where an authenticator is set up, its code. */
function useProof(authenticator: boolean) {
  const { t } = useText();
  const [byCode, setByCode] = useState(false);
  const [value, setValue] = useState('');
  const [error, setError] = useState<string | null>(null);
  const change = (v: string) => { setValue(v); setError(null); };
  return {
    fields: (
      <>
        {byCode ? <OneTimeCodeField label={t('auth.mfa.totp.code')} value={value} onChange={change} isRequired error={error} />
          : <PasswordField label={t('self.pw.current')} autoComplete="current-password" value={value} onChange={change} isRequired error={error} />}
        {authenticator && <div><Button variant="quiet" onPress={() => { setByCode(!byCode); change(''); }}>{t(byCode ? 'self.proof.usePassword' : 'self.proof.useCode')}</Button></div>}
      </>
    ),
    /** The proof once, or null with the reason at the field; the field is empty afterwards. */
    take: (): Proof | null => {
      if (!value || (byCode && value.length !== 6)) { setError(t(byCode ? 'auth.mfa.codeFormat' : 'self.proof.needed')); return null; }
      setValue('');
      return byCode ? { code: value } : { currentPassword: value };
    },
  };
}

/** A step that asks for the proof first. When no answer came, `onLost` finds out whether it was done after all; true ends the dialog. */
function Confirmed({ title, action, danger = false, authenticator, run, onLost, onClose, children }: {
  title: string; action: string; danger?: boolean; authenticator: boolean; run: (proof: Proof) => Promise<void>; onLost: () => Promise<boolean>; onClose: () => void; children: React.ReactNode;
}) {
  const { t } = useText();
  const { said, unclear } = useProofRefusal();
  const proof = useProof(authenticator);
  const [doubt, setDoubt] = useState(false);
  const [failed, setFailed] = useState<string | null>(null);
  const [pending, setPending] = useState(false);
  const submit = async (event?: FormEvent) => {
    event?.preventDefault();
    const given = proof.take();
    if (!given || pending) return;
    setPending(true);
    setFailed(null);
    try { await run(given); } catch (e) {
      const lost = doubt || unclear(e);
      setDoubt(lost);
      if (lost && await onLost()) return;
      setFailed(said(e));
      setPending(false);
    }
  };
  return (
    <Dialog title={title} isOpen onOpenChange={(open) => { if (!open && !pending) onClose(); }}
      actions={(close) => (<>
        <Button isDisabled={pending} onPress={close}>{t('common.cancel')}</Button>
        <Button variant={danger ? 'danger' : 'primary'} isPending={pending} onPress={() => { void submit(); }}>{action}</Button>
      </>)}>
      {children}
      {failed && <Banner tone="danger">{failed}</Banner>}
      <form className="erp-stack" onSubmit={(e) => { void submit(e); }} noValidate>{proof.fields}</form>
    </Dialog>
  );
}

function AddStep({ authenticator, hasEmail, onClose, onDone, onLost }: {
  authenticator: boolean; hasEmail: boolean; onClose: () => void; onDone: (codes: string[]) => void; onLost: (id: string) => Promise<boolean>;
}) {
  const { t } = useText();
  const { said, unclear } = useProofRefusal();
  const toast = useToast();
  const form = useId();
  const proof = useProof(authenticator);
  const [kind, setKind] = useState<'totp' | 'email'>('totp');
  const [label, setLabel] = useState('');
  const [started, setStarted] = useState<SecondStepStart | null>(null);
  const [code, setCode] = useState('');
  const [codeError, setCodeError] = useState<string | null>(null);
  const [doubt, setDoubt] = useState(false);
  const [failed, setFailed] = useState<string | null>(null);
  const [pending, setPending] = useState(false);
  const work = async (call: () => Promise<void>) => {
    setPending(true);
    setFailed(null);
    try { await call(); } catch (e) {
      const lost = started !== null && (doubt || unclear(e));
      setDoubt(lost);
      if (lost && await onLost(started.deviceId)) return void toast.success(t('self.mfa.added.done'));
      setFailed(said(e));
    } finally { setPending(false); }
  };
  const next = async (event: FormEvent) => {
    event.preventDefault();
    if (pending) return;
    if (!started) {
      const given = proof.take();
      if (given) await work(async () => setStarted(await account.startStep(kind, kind === 'totp' ? label.trim() || t('self.mfa.totp') : null, given)));
      return;
    }
    if (code.length !== 6) return setCodeError(t('auth.mfa.codeFormat'));
    await work(async () => {
      setCode('');
      const { recoveryCodes } = await account.confirmStep(started.deviceId, code);
      toast.success(t('self.mfa.added.done'));
      onDone(recoveryCodes);
    });
  };
  return (
    <Dialog title={t('self.mfa.add')} isOpen onOpenChange={(open) => { if (!open && !pending) onClose(); }}
      actions={(close) => (<>
        <Button isDisabled={pending} onPress={close}>{t('common.cancel')}</Button>
        <Button type="submit" form={form} variant="primary" isPending={pending}>{t(started ? 'auth.enrol.submit' : 'auth.enrol.start')}</Button>
      </>)}>
      {failed && <Banner tone="danger">{failed}</Banner>}
      <form id={form} className="erp-stack" onSubmit={(e) => { void next(e); }} noValidate>
        {!started ? (
          <>
            {!hasEmail && (
              <RadioGroupField label={t('auth.enrol.method')} value={kind} onChange={(v) => setKind(v === 'email' ? 'email' : 'totp')} options={[
                { id: 'totp', label: t('auth.enrol.method.totp'), detail: t('auth.enrol.method.totp.help') },
                { id: 'email', label: t('auth.enrol.method.email'), detail: t('auth.enrol.method.email.help') },
              ]} />
            )}
            {kind === 'totp' && <TextField label={t('self.mfa.label')} help={t('self.mfa.label.help')} value={label} onChange={setLabel} maxLength={100} />}
            {proof.fields}
          </>
        ) : (
          <>
            {started.otpAuthUri && started.secret ? (
              <>
                <p>{t('auth.enrol.scan')}</p>
                <QrCode value={started.otpAuthUri} label={t('auth.enrol.qr')} />
                <p>{t('auth.enrol.secret')}</p>
                <div className="erp-row erp-wrap"><code className="erp-code">{started.secret.replace(/(.{4})/g, '$1 ').trim()}</code><CopyButton text={started.secret} /></div>
              </>
            ) : <p>{t('auth.enrol.emailOnly')}</p>}
            <OneTimeCodeField label={t(started.kind === 'email' ? 'auth.mfa.email.code' : 'auth.enrol.code')} value={code} onChange={(v) => { setCode(v); setCodeError(null); }} isRequired error={codeError} />
          </>
        )}
      </form>
    </Dialog>
  );
}

/** Shown once; an alert dialog, so neither Escape nor a click beside it loses them. */
function RecoveryCodes({ codes, onClose }: { codes: string[]; onClose: () => void }) {
  const { t } = useText();
  return (
    <Dialog title={t('auth.recovery.title')} isOpen role="alertdialog" actions={() => <Button variant="primary" onPress={onClose}>{t('auth.recovery.saved')}</Button>}>
      <p>{t('auth.recovery.intro')}</p>
      <ul className="erp-auth-codes" aria-label={t('auth.recovery.list')}>{codes.map((c) => <li key={c} className="erp-code">{c}</li>)}</ul>
      <div><CopyButton text={codes.join('\n')} label={t('auth.recovery.copy')} /></div>
    </Dialog>
  );
}
