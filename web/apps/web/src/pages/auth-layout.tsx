// The frame of every sign-in screen (slice S1.12a, Build item 7; spec 13 sections 5, 12, 15, 17): the product name,
// the language switch, one card with a heading that receives focus when the step changes, and the problem banner.
// Messages never reveal whether an account exists (FR-UX-SEC-07).
import { createContext, useContext, useEffect, useRef, useState, type ReactNode } from 'react';
import { Banner, Button } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../api/client';
import { useBranding } from '../app/branding';
import { useDisplay } from '../app/display-context';
import { BrandMark } from '../shell/TopBar';

export function AuthLayout({ titleKey: title, children }: { titleKey: MessageKey; children: ReactNode }) {
  const { t } = useText();
  const heading = useRef<HTMLHeadingElement>(null);
  const { display, setDisplay } = useDisplay();
  const brand = useBranding();
  // S1.79a: the Nastaliq face is fetched only when the sign-in screens are shown in Urdu (brief: nowhere else).
  useEffect(() => {
    if (display.language === 'ur') void import('@fontsource/noto-nastaliq-urdu/arabic-600.css');
  }, [display.language]);
  useEffect(() => {
    document.title = `${t(title)} – ${brand.productName}`;
    heading.current?.focus();
  }, [t, title, brand.productName]);
  const other = display.language === 'en' ? 'ur' : 'en';
  return (
    <div className="erp-auth erp-auth-split">
      {/* S1.79b: the navy panel (beside the form, above it on narrow screens). The drawing is decoration only. */}
      <header className="erp-auth-panel">
        <span className="erp-auth-brand">
          {brand.logoUrl ? <img className="erp-auth-logo" src={brand.logoUrl} alt="" /> : <BrandMark name={brand.productName} />}
          <span className="erp-auth-product">{brand.productName}</span>
        </span>
        <p className="erp-auth-tagline">{t('auth.tagline')}</p>
        <OrgDrawing />
      </header>
      <div className="erp-auth-side">
        <div className="erp-auth-top">
          <Button variant="quiet" onPress={() => setDisplay({ ...display, language: other })}>
            <span lang={other}>{t(other === 'ur' ? 'language.ur' : 'language.en')}</span>
          </Button>
        </div>
        <main className="erp-auth-main" id="main">
          <section className="erp-auth-card erp-stack" aria-labelledby="auth-title">
            <h1 id="auth-title" ref={heading} tabIndex={-1}>{t(title)}</h1>
            {brand.banner && <Banner tone="info">{brand.banner}</Banner>}
            {children}
            {brand.terms && <p className="erp-auth-terms erp-small">{brand.terms}</p>}
          </section>
        </main>
      </div>
    </div>
  );
}

/** An organisation chart in outline, one box in gold. Mirrors with the layout direction; never read out. */
function OrgDrawing() {
  const boxes: [number, number, number][] = [[0, 180, 120], [220, 180, 120], [440, 180, 120], [0, 350, 70], [100, 350, 70], [220, 350, 70], [320, 350, 70], [440, 350, 70], [540, 350, 70]];
  return (
    <svg className="erp-auth-drawing" viewBox="0 0 620 400" aria-hidden="true" focusable="false">
      <path className="erp-auth-lines" d="M280 60V180M60 180V120H500V180M60 240V290M280 240V290M500 240V290M35 350V290H135V350M255 350V290H355V350M475 350V290H575V350" />
      <rect className="erp-auth-top-box" x="220" y="0" width="120" height="60" rx="8" />
      {boxes.map(([x, y, width]) => <rect key={`${x}-${y}`} className="erp-auth-box" x={x} y={y} width={width} height={y === 180 ? 60 : 50} rx="8" />)}
    </svg>
  );
}

/** The text for a failed call: the server's text for its key, else a plain web text; never anything technical. */
export function useProblemText() {
  const { t, server } = useText();
  return (error: unknown): { message: string; reference: string | null } => {
    if (error instanceof ApiProblem) {
      if (error.status === 0) return { message: t('error.network'), reference: null };
      if (error.key === 'errors.tenant.maintenance') return { message: t('error.maintenance'), reference: error.reference }; // S1.63a (R-673)
      if (error.status === 429) return { message: t('error.tooMany'), reference: null }; // S1.76b (R-1801): too many failed sign-ins from this address; the server's own text for this key speaks to a phone
      return { message: server(error.key) ?? (error.status === 503 ? t('error.busy') : t('error.generic')), reference: error.reference };
    }
    return { message: t('error.generic'), reference: null };
  };
}

export function ProblemBanner({ error }: { error: unknown }) {
  const { t } = useText();
  const text = useProblemText();
  if (!error) return null;
  const { message, reference } = text(error);
  return (
    <Banner tone="danger">
      <span>{message}</span>
      {reference && <span className="erp-small erp-auth-reference">{t('common.reference', { reference })}</span>}
    </Banner>
  );
}

/** The password-rule keys of a 400 answer (errors.password.*), as server texts for the new-password field. */
export function usePasswordErrors() {
  const { server } = useText();
  return (error: unknown): string | null => {
    if (!(error instanceof ApiProblem) || error.status !== 400 || error.errors.length === 0) return null;
    return error.errors.map((key) => server(key) ?? key).join(' ');
  };
}

/** State of one sign-in, kept in memory only: a reload starts again at the first step. */
export interface SignInState {
  challengeToken: string | null;
  methods: string[];
  rememberDays: number;
  enrolBy: string | null;
  recoveryCodes: string[] | null;
  returnTo: string;
}

const empty: SignInState = { challengeToken: null, methods: [], rememberDays: 0, enrolBy: null, recoveryCodes: null, returnTo: '/' };

const FlowContext = createContext<{ flow: SignInState; setFlow: (next: Partial<SignInState>) => void; reset: () => void }>({
  flow: empty, setFlow: () => undefined, reset: () => undefined,
});

export function SignInFlowProvider({ children }: { children: ReactNode }) {
  const [flow, setState] = useState(empty);
  return (
    <FlowContext.Provider value={{ flow, setFlow: (next) => setState((s) => ({ ...s, ...next })), reset: () => setState(empty) }}>
      {children}
    </FlowContext.Provider>
  );
}

export function useSignInFlow() {
  return useContext(FlowContext);
}
