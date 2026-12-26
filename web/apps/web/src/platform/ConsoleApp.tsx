// The vendor platform console (slice S1.17a; FR-ADM-PLT-10): sign-in (password, then authenticator), activation from a one-time
// link, and the pages the person's platform role allows (customers with their wizard, entitlements and lifecycle actions, requests waiting for a second
// person, platform users, platform audit; S1.17b; the fleet dashboard, S1.63a; the push relay, S1.77a). Server data is cached per tab by React Query and forgotten at sign-out.
import { createContext, lazy, Suspense, useCallback, useContext, useEffect, useMemo, useRef, useState, type ReactNode } from 'react';
import { createBrowserRouter, createRoutesFromElements, Navigate, Outlet, Route, RouterProvider, useHref, useLocation, useNavigate } from 'react-router';
import { RouterProvider as AriaRouterProvider } from 'react-aria-components';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { BellRing, Building2, ClipboardList, Copy, Gauge, Home, Inbox, Layers, LifeBuoy, Users } from 'lucide-react';
import { Banner, Button, ErrorPanel, NavList, Spinner, ToastProvider, useStackedTableLabels } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { DisplayProvider, useDisplay } from '../app/display-context';
import { systemClock } from '../session/clock';
import { consoleApi, onSessionEnded, refresh, setAccess, type Me, type Tokens } from './api';
import { ActivatePage, SignInPage, VerifyPage } from './sign-in';

const UsersPage = lazy(() => import('./users'));
const AuditPage = lazy(() => import('./audit'));
const CustomersPage = lazy(() => import('./customers'));
const CustomerPage = lazy(() => import('./customer'));
const WizardPage = lazy(() => import('./wizard'));
const RequestsPage = lazy(() => import('./requests'));
const FleetPage = lazy(() => import('./fleet'));
// S1.63b: test environments (UAT and sandbox copies) and vendor support access.
const EnvironmentsPage = lazy(() => import('./environments'));
const SupportPage = lazy(() => import('./support'));
// S1.77a: the push relay of on-premises installations' phone notifications.
// S1.74d3: issued licences, the pack catalogue and capacity.
const EstatePage = lazy(() => import('./estate'));
const PushRelayPage = lazy(() => import('./push-relay'));

const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: 15_000, refetchOnWindowFocus: false } } });

type Status = 'checking' | 'signedOut' | 'signedIn';

export interface SessionValue {
  status: Status;
  me: Me | null;
  ended: boolean;
  signedIn: (tokens: Tokens) => Promise<void>;
  signOut: () => Promise<void>;
  can: (permission: string) => boolean;
}

/** The signed-in session; exported so a page test can give one without signing in. */
export const SessionContext = createContext<SessionValue | null>(null);

export function useConsoleSession(): SessionValue {
  const value = useContext(SessionContext);
  if (!value) throw new Error('useConsoleSession outside the console');
  return value;
}

/** Keeps the access token fresh while the page is open; the server ends the session after 15 idle minutes whatever the page does. */
function SessionProvider({ children }: { children: ReactNode }) {
  const [status, setStatus] = useState<Status>('checking');
  const [me, setMe] = useState<Me | null>(null);
  const [ended, setEnded] = useState(false);
  const timer = useRef<number | null>(null);

  const schedule = useCallback((tokens: Tokens) => {
    if (timer.current !== null) window.clearTimeout(timer.current);
    const wait = Math.max(30_000, new Date(tokens.accessTokenExpiresAt).getTime() - systemClock.now() - 60_000);
    timer.current = window.setTimeout(() => { void refresh().then((next) => { if (next) schedule(next); }); }, wait);
  }, []);

  const signedIn = useCallback(async (tokens: Tokens) => {
    setAccess(tokens);
    schedule(tokens);
    const who = await consoleApi.me();
    setMe(who);
    setEnded(false);
    setStatus('signedIn');
  }, [schedule]);

  const forget = useCallback((wasEnded: boolean) => {
    if (timer.current !== null) window.clearTimeout(timer.current);
    setAccess(null);
    queryClient.clear();
    setMe(null);
    setEnded(wasEnded);
    setStatus('signedOut');
  }, []);

  useEffect(() => {
    onSessionEnded(() => forget(true));
    let live = true;
    void refresh().then(async (tokens) => {
      if (!live) return;
      if (tokens) {
        try { await signedIn(tokens); return; } catch { /* fall through: signed out */ }
      }

      forget(false);
    });
    return () => { live = false; };
  }, [forget, signedIn]);

  const value = useMemo<SessionValue>(() => ({
    status, me, ended, signedIn,
    signOut: async () => { try { await consoleApi.signOut(); } finally { forget(false); } },
    can: (permission: string) => me?.permissions.includes(permission) ?? false,
  }), [status, me, ended, signedIn, forget]);
  return <SessionContext.Provider value={value}>{children}</SessionContext.Provider>;
}

function AriaRouter({ children }: { children: ReactNode }) {
  const navigate = useNavigate();
  return <AriaRouterProvider navigate={(to, options) => { void navigate(to, options as never); }} useHref={useHref}>{children}</AriaRouterProvider>;
}

function Root() {
  return (
    <AriaRouter>
      <ToastProvider>
        <QueryClientProvider client={queryClient}>
          <SessionProvider>
            <Outlet />
          </SessionProvider>
        </QueryClientProvider>
      </ToastProvider>
    </AriaRouter>
  );
}

/** Signed-in pages only; a signed-out person goes to the sign-in page (told when their session ended). */
function RequireSession({ children }: { children: ReactNode }) {
  const { status } = useConsoleSession();
  const { t } = useText();
  if (status === 'checking') return <div className="erp-console-loading"><Spinner label={t('pc.loading')} /></div>;
  if (status === 'signedOut') return <Navigate to="/sign-in" replace />;
  return <>{children}</>;
}

/** A page of the role's permission; anyone else sees a plain refusal (the server refuses the calls too). */
function Gate({ permission, children }: { permission: string; children: ReactNode }) {
  const { can } = useConsoleSession();
  const { t } = useText();
  return can(permission) ? <>{children}</> : <ErrorPanel level={1} title={t('pc.forbidden')} message={t('pc.forbidden')} />;
}

function Layout() {
  useStackedTableLabels();
  const { t } = useText();
  const { me, can, signOut } = useConsoleSession();
  const { display, setDisplay } = useDisplay();
  const location = useLocation();
  const items = [
    { id: 'home', href: '/', label: t('pc.nav.home'), icon: Home, current: location.pathname === '/' },
    ...(can('platform.tenants.read') ? [{ id: 'customers', href: '/customers', label: t('pc.nav.customers'), icon: Building2, current: location.pathname.startsWith('/customers') }] : []),
    ...(can('platform.tenants.read') ? [{ id: 'requests', href: '/requests', label: t('pc.nav.requests'), icon: Inbox, current: location.pathname.startsWith('/requests') }] : []),
    ...(can('platform.fleet.read') ? [{ id: 'fleet', href: '/fleet', label: t('pc.nav.fleet'), icon: Layers, current: location.pathname.startsWith('/fleet') }] : []),
    ...(can('platform.tenants.read') ? [{ id: 'estate', href: '/estate', label: t('pc.nav.estate'), icon: Gauge, current: location.pathname.startsWith('/estate') }] : []),
    ...(can('platform.environments.read') ? [{ id: 'environments', href: '/environments', label: t('pc.nav.environments'), icon: Copy, current: location.pathname.startsWith('/environments') }] : []),
    ...(can('platform.support.read') ? [{ id: 'support', href: '/support', label: t('pc.nav.support'), icon: LifeBuoy, current: location.pathname.startsWith('/support') }] : []),
    ...(can('platform.push_relay.read') ? [{ id: 'push-relay', href: '/push-relay', label: t('pc.nav.pushRelay'), icon: BellRing, current: location.pathname.startsWith('/push-relay') }] : []),
    ...(can('platform.users.manage') ? [{ id: 'users', href: '/users', label: t('pc.nav.users'), icon: Users, current: location.pathname.startsWith('/users') }] : []),
    ...(can('platform.audit.read') ? [{ id: 'audit', href: '/audit', label: t('pc.nav.audit'), icon: ClipboardList, current: location.pathname.startsWith('/audit') }] : []),
  ];
  const other = display.language === 'en' ? 'ur' : 'en';
  return (
    <div className="erp-console">
      {/* S1.63b (NAV-05): the installation's own kind on every page of the console, from the server's answer. */}
      <div className="erp-env-banner" data-env={me?.environment ?? 'production'} role="region" aria-label={t('pc.env.region')}>
        <strong>{t(me?.environment === 'uat' ? 'pc.env.uat' : me?.environment === 'sandbox' ? 'pc.env.sandbox' : 'pc.env.production')}</strong>
      </div>
      <header className="erp-console-top">
        <span className="erp-console-product">{t('pc.product')}</span>
        <span className="erp-console-who">{me ? t('pc.signedInAs', { name: me.displayName, role: t(`pc.role.${me.role}` as MessageKey) }) : null}</span>
        <Button variant="quiet" onPress={() => setDisplay({ ...display, language: other })}><span lang={other}>{t('pc.language')}</span></Button>
        <Button variant="secondary" onPress={() => { void signOut(); }}>{t('pc.signOut')}</Button>
      </header>
      <div className="erp-console-body">
        <NavList label={t('pc.nav.label')} sections={[{ id: 'platform', label: t('pc.nav.section'), items }]} />
        <main id="main" className="erp-console-main">
          <Suspense fallback={<Spinner label={t('pc.loading')} />}><Outlet /></Suspense>
        </main>
      </div>
    </div>
  );
}

function HomePage() {
  const { t } = useText();
  const { me } = useConsoleSession();
  useEffect(() => { document.title = t('pc.home.title'); }, [t]);
  return (
    <div className="erp-page erp-stack">
      <h1>{t('pc.home.title')}</h1>
      {me && <p>{t('pc.home.role', { role: t(`pc.role.${me.role}` as MessageKey) })}</p>}
      <Banner tone="info">{t('pc.home.body')}</Banner>
    </div>
  );
}

function NotFound() {
  const { t } = useText();
  return <ErrorPanel level={1} title={t('pc.notFound')} message={t('pc.notFound')} />;
}

function SignInEntry() {
  const { status } = useConsoleSession();
  return status === 'signedIn' ? <Navigate to="/" replace /> : <SignInPage />;
}

const routes = createRoutesFromElements(
  <Route element={<Root />}>
    <Route path="/sign-in" element={<SignInEntry />} />
    <Route path="/sign-in/verify" element={<VerifyPage />} />
    <Route path="/activate" element={<ActivatePage />} />
    <Route element={<RequireSession><Layout /></RequireSession>}>
      <Route path="/" element={<HomePage />} />
      <Route path="/customers" element={<Gate permission="platform.tenants.read"><CustomersPage /></Gate>} />
      <Route path="/customers/new" element={<Gate permission="platform.tenants.provision"><WizardPage /></Gate>} />
      <Route path="/customers/:code" element={<Gate permission="platform.tenants.read"><CustomerPage /></Gate>} />
      <Route path="/requests" element={<Gate permission="platform.tenants.read"><RequestsPage /></Gate>} />
      <Route path="/fleet" element={<Gate permission="platform.fleet.read"><FleetPage /></Gate>} />
      <Route path="/estate" element={<Gate permission="platform.tenants.read"><EstatePage /></Gate>} />
      <Route path="/environments" element={<Gate permission="platform.environments.read"><EnvironmentsPage /></Gate>} />
      <Route path="/support" element={<Gate permission="platform.support.read"><SupportPage /></Gate>} />
      <Route path="/push-relay" element={<Gate permission="platform.push_relay.read"><PushRelayPage /></Gate>} />
      <Route path="/push-relay/:id" element={<Gate permission="platform.push_relay.read"><PushRelayPage /></Gate>} />
      <Route path="/users" element={<Gate permission="platform.users.manage"><UsersPage /></Gate>} />
      <Route path="/audit" element={<Gate permission="platform.audit.read"><AuditPage /></Gate>} />
      <Route path="*" element={<NotFound />} />
    </Route>
  </Route>,
);

const router = createBrowserRouter(routes);

export function ConsoleApp() {
  return (
    <DisplayProvider>
      <RouterProvider router={router} />
    </DisplayProvider>
  );
}
