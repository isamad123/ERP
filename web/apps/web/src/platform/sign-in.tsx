// Sign-in steps of the platform console (slice S1.17a, ruling Q4): e-mail and password, then always the authenticator's code;
// activation from a one-time link sets up the authenticator and the password together. A failure never says which part was
// wrong or whether the account exists. The challenge and the activation token stay in memory; the link's token is taken out
// of the address bar at once.
import { useEffect, useRef, useState, type FormEvent, type ReactNode } from 'react';
import { useNavigate } from 'react-router';
import { Banner, Button, OneTimeCodeField, PasswordField, QrCode, Skeleton, TextField } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { auth, ConsoleProblem, type Enrolment, type Tokens } from './api';
import { useDisplay } from '../app/display-context';
import { useConsoleSession } from './ConsoleApp';

let challenge: string | null = null;

/** The text of a refusal: the console's text for the server's key, else a plain one. */
export function useProblem() {
  const { t } = useText();
  return (error: unknown): string => {
    if (error instanceof ConsoleProblem) {
      if (error.status === 0) return t('pc.error.network');
      if (error.status === 429) return t('error.tooMany'); // S1.76b (R-1801): the customers' own sign-in page says the same
      const keys = [error.key, ...error.errors].filter((k) => k.startsWith('errors.') || k.startsWith('pc.'));
      const known = keys.map((k) => { try { const text = t(k as MessageKey); return text === k ? null : text; } catch { return null; } }).filter((x): x is string => x !== null);
      if (known.length > 0) return known.join(' ');
    }

    return t('pc.error.generic');
  };
}

function AuthFrame({ titleKey: title, children }: { titleKey: MessageKey; children: ReactNode }) {
  const { t } = useText();
  const heading = useRef<HTMLHeadingElement>(null);
  const { display, setDisplay } = useDisplay();
  useEffect(() => {
    document.title = `${t(title)} – ${t('pc.product')}`;
    heading.current?.focus();
  }, [t, title]);
  const other = display.language === 'en' ? 'ur' : 'en';
  return (
    <div className="erp-auth">
      <header className="erp-auth-top">
        <span className="erp-auth-product">{t('pc.product')}</span>
        <Button variant="quiet" onPress={() => setDisplay({ ...display, language: other })}><span lang={other}>{t('pc.language')}</span></Button>
      </header>
      <main className="erp-auth-main" id="main">
        <section className="erp-auth-card erp-stack" aria-labelledby="auth-title">
          <h1 id="auth-title" ref={heading} tabIndex={-1}>{t(title)}</h1>
          {children}
        </section>
      </main>
    </div>
  );
}

export function SignInPage() {
  const { t } = useText();
  const { ended } = useConsoleSession();
  const navigate = useNavigate();
  const text = useProblem();
  const [email, setEmail] = useState('');
  const [password, setPassword] = useState('');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const submit = async (event: FormEvent) => {
    event.preventDefault();
    setBusy(true);
    setError(null);
    try {
      const answer = await auth<{ outcome: string; challengeToken?: string }>('sign-in', { email, password });
      challenge = answer.challengeToken ?? null;
      void navigate('/sign-in/verify');
    } catch (e) {
      setError(e instanceof ConsoleProblem && e.status === 401 ? t('pc.signIn.failed') : text(e));
    } finally {
      setBusy(false);
      setPassword('');
    }
  };
  return (
    <AuthFrame titleKey="pc.signIn.title">
      {ended && !error && <Banner tone="info">{t('pc.signIn.ended')}</Banner>}
      {error && <Banner tone="danger">{error}</Banner>}
      <form className="erp-stack" onSubmit={(e) => { void submit(e); }} noValidate>
        <TextField label={t('pc.signIn.email')} type="email" autoComplete="username" value={email} onChange={setEmail} isRequired />
        <PasswordField label={t('pc.signIn.password')} autoComplete="current-password" value={password} onChange={setPassword} isRequired />
        <Button type="submit" variant="primary" block isPending={busy}>{t('pc.signIn.submit')}</Button>
      </form>
    </AuthFrame>
  );
}

export function VerifyPage() {
  const { t } = useText();
  const navigate = useNavigate();
  const { signedIn } = useConsoleSession();
  const [code, setCode] = useState('');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  useEffect(() => { if (!challenge) void navigate('/sign-in', { replace: true }); }, [navigate]);
  const submit = async (event: FormEvent) => {
    event.preventDefault();
    setBusy(true);
    setError(null);
    try {
      const tokens = await auth<Tokens>('mfa', { challengeToken: challenge, code });
      challenge = null;
      await signedIn(tokens);
      void navigate('/', { replace: true });
    } catch {
      setError(t('pc.signIn.failed'));
      setCode('');
    } finally {
      setBusy(false);
    }
  };
  return (
    <AuthFrame titleKey="pc.verify.title">
      {error && <Banner tone="danger">{error}</Banner>}
      <p>{t('pc.verify.help')}</p>
      <form className="erp-stack" onSubmit={(e) => { void submit(e); }} noValidate>
        <OneTimeCodeField label={t('pc.verify.code')} value={code} onChange={setCode} isRequired />
        <Button type="submit" variant="primary" block isPending={busy} isDisabled={code.length !== 6}>{t('pc.verify.submit')}</Button>
        <Button variant="quiet" onPress={() => { challenge = null; void navigate('/sign-in', { replace: true }); }}>{t('pc.verify.back')}</Button>
      </form>
    </AuthFrame>
  );
}

let activationToken: string | null = null;

export function ActivatePage() {
  const { t } = useText();
  const navigate = useNavigate();
  const text = useProblem();
  const { signedIn } = useConsoleSession();
  const [enrolment, setEnrolment] = useState<Enrolment | null>(null);
  const [invalid, setInvalid] = useState(false);
  const [password, setPassword] = useState('');
  const [confirm, setConfirm] = useState('');
  const [code, setCode] = useState('');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  useEffect(() => {
    const params = new URLSearchParams(window.location.search);
    const fromLink = params.get('token');
    if (fromLink) {
      activationToken = fromLink;
      window.history.replaceState(null, '', '/activate'); // the secret leaves the address bar and the history
    }

    if (!activationToken) { setInvalid(true); return; }
    let live = true;
    auth<Enrolment>('activation', { token: activationToken }).then((e) => { if (live) setEnrolment(e); }, () => { if (live) setInvalid(true); });
    return () => { live = false; };
  }, []);
  const mismatch = confirm.length > 0 && password !== confirm;
  const submit = async (event: FormEvent) => {
    event.preventDefault();
    if (!enrolment || mismatch) return;
    setBusy(true);
    setError(null);
    try {
      const tokens = await auth<Tokens>('activation/complete', { token: activationToken, newPassword: password, deviceId: enrolment.deviceId, code });
      activationToken = null;
      await signedIn(tokens);
      void navigate('/', { replace: true });
    } catch (e) {
      setError(e instanceof ConsoleProblem && e.status === 401 ? t('pc.activate.invalid') : text(e));
      setCode('');
    } finally {
      setBusy(false);
    }
  };
  return (
    <AuthFrame titleKey="pc.activate.title">
      {invalid ? <Banner tone="danger">{t('pc.activate.invalid')}</Banner> : !enrolment ? <Skeleton lines={4} /> : (
        <>
          <p>{t('pc.activate.intro')}</p>
          <p className="erp-muted"><bdi>{t('pc.activate.account', { email: enrolment.email })}</bdi></p>
          {error && <Banner tone="danger">{error}</Banner>}
          <div className="erp-stack">
            <p>{t('pc.activate.scan')}</p>
            <QrCode value={enrolment.uri} label={t('pc.activate.scan')} />
            <p>{t('pc.activate.secret')}</p>
            <p className="erp-auth-secret"><bdi className="erp-code" data-testid="activation-secret">{enrolment.secret}</bdi></p>
          </div>
          <form className="erp-stack" onSubmit={(e) => { void submit(e); }} noValidate>
            <PasswordField label={t('pc.activate.password')} help={t('pc.activate.passwordHelp')} autoComplete="new-password" value={password} onChange={setPassword} isRequired />
            <PasswordField label={t('pc.activate.confirm')} autoComplete="new-password" value={confirm} onChange={setConfirm} isRequired error={mismatch ? t('pc.activate.mismatch') : undefined} />
            <OneTimeCodeField label={t('pc.activate.code')} value={code} onChange={setCode} isRequired />
            <Button type="submit" variant="primary" block isPending={busy} isDisabled={!password || mismatch || code.length !== 6}>{t('pc.activate.submit')}</Button>
          </form>
        </>
      )}
    </AuthFrame>
  );
}
