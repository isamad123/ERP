// The application shell (slice S1.12b Build item 10; spec 13 section 5 SHL, FR-UX-A11Y): skip link, top bar, collapsible
// side menu (a drawer on phones), licence banners and the content area with its own main landmark. While the licence is
// locked the menu is not offered: every address shows the locked page except the licence page and exports (ruling Q17).
import { lazy, Suspense, useEffect, useRef, useState } from 'react';
import { Outlet, useLocation } from 'react-router';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { PanelLeftClose, PanelLeftOpen } from 'lucide-react';
import { Button, Dialog, ErrorPanel, IconButton, NavList, Skeleton, type NavSection, useStackedTableLabels } from '@erp/ui';
import { formatInteger, useLocaleSettings, useText } from '@erp/i18n';
import { hrefOf, menuFor, type ScreenDeclaration } from '../navigation/screens';
import { kernel } from '../api/kernel';
import { systemClock } from '../session/clock';
import { useDisplay } from '../app/display-context';
import { ApiProblem } from '../api/client';
import { LicenceBanners } from './Banners';
import { EnvironmentBanner } from './EnvironmentBanner';
import { companyName, ShellDataProvider, useShell } from './context';
import { TopBar, unreadKey } from './TopBar';
import { useBranding } from '../app/branding';

// Only while an administrator previews another language (S1.74d2, FR-ADM-LOC-06).
const PreviewBanner = lazy(() => import('../modules/admin/configure-preview-banner'));

export const menuKey = ['kernel', 'menu'] as const;

/** The server's menu with the module components put to it (S1.78b): both arrive beside /me, so the first screen waits for no extra round trip. */
function useServedScreens(enabled: boolean) {
  return useQuery({
    queryKey: menuKey,
    queryFn: async () => {
      const [menu, modules] = await Promise.all([kernel.menu(), import('../modules/all')]);
      return modules.screensFrom(menu.screens);
    },
    enabled,
    refetchInterval: 5 * 60_000,
  });
}

/** `screens` is given by component tests only; the application asks the server. */
export function ShellLayout({ screens }: { screens?: readonly ScreenDeclaration[] }) {
  const served = useServedScreens(!screens);
  return (
    <ShellDataProvider>
      <ShellFrame screens={screens ?? served.data} error={served.error} retry={() => { void served.refetch(); }} />
    </ShellDataProvider>
  );
}

function ShellFrame({ screens, error, retry }: { screens: readonly ScreenDeclaration[] | undefined; error: Error | null; retry: () => void }) {
  const { t } = useText();
  const brand = useBranding();
  const { facts, can, activeCompany } = useShell();
  const { numbers } = useLocaleSettings();
  const { display, preview } = useDisplay();
  useStackedTableLabels();
  const location = useLocation();
  const client = useQueryClient();
  const main = useRef<HTMLElement>(null);
  const first = useRef(true);
  const [drawer, setDrawer] = useState(false);
  const [collapsed, setCollapsed] = useState(false);
  const locked = facts.state === 'locked';
  // S1.79b: the menu counts what waits for the person (the same figure as the home tile); no count, no badge.
  const waiting = useQuery({ queryKey: ['wf', 'counts'], queryFn: kernel.inboxCounts, enabled: !locked && can('wf.workflow_tasks.read'), refetchInterval: 60_000, retry: false });
  const approvalsWaiting = waiting.data ? waiting.data.total + waiting.data.changeApprovals : 0;

  // Every page change refreshes the bell (ruling Q16) and moves focus to the new content for keyboard and screen readers.
  useEffect(() => {
    void client.invalidateQueries({ queryKey: unreadKey });
    if (first.current) {
      first.current = false;
      return;
    }
    main.current?.focus();
  }, [location.pathname, client]);

  // A licence change shows or hides modules: ask for the menu again when the licensed features change.
  const features = [...facts.features].sort().join();
  const seen = useRef(features);
  useEffect(() => {
    if (seen.current === features) return;
    seen.current = features;
    void client.invalidateQueries({ queryKey: menuKey });
  }, [features, client]);

  if (!screens) {
    return (
      <main className="erp-auth-main" id="main">
        {error
          ? <ErrorPanel level={1} title={t('shell.loadError.title')} message={t('shell.loadError.body')} reference={error instanceof ApiProblem ? error.reference : null}
              action={<Button variant="primary" onPress={retry}>{t('common.retry')}</Button>} />
          : <div className="erp-shell-loading"><Skeleton lines={4} /></div>}
      </main>
    );
  }

  const sections: NavSection[] = menuFor(screens, facts).map((section) => ({
    id: section.group,
    label: t(`nav.group.${section.group}`),
    quietHeading: section.group === 'home' || section.group === 'approvals',
    items: section.entries.map((screen) => {
      const href = hrefOf(screen);
      return {
        id: screen.id,
        href,
        label: t(screen.labelKey),
        icon: screen.icon,
        current: href === '/' ? location.pathname === '/' : location.pathname === href || location.pathname.startsWith(`${href}/`),
        ...(screen.id === 'approvals' && approvalsWaiting > 0
          ? { badge: { shown: formatInteger(approvalsWaiting, numbers), description: t('shell.menu.waiting', { count: approvalsWaiting, shown: formatInteger(approvalsWaiting, numbers) }) } }
          : {}),
      };
    }),
  }));

  return (
    <div className="erp-shell" data-collapsed={collapsed || undefined}>
      <a className="erp-skip-link" href="#main">{t('shell.skip')}</a>
      <EnvironmentBanner />
      {preview && <Suspense fallback={null}><PreviewBanner /></Suspense>}
      <TopBar onOpenMenu={() => setDrawer(true)} showMenuButton={!locked} screens={!locked && sections.some((s) => s.id === 'administration') ? screens : null} />
      <div className="erp-shell-body">
        {!locked && (
          <aside className="erp-shell-side">
            <NavList label={t('shell.menu.label')} sections={sections} collapsed={collapsed} />
            <div className="erp-shell-collapse">
              <IconButton label={collapsed ? t('shell.menu.expand') : t('shell.menu.collapse')} aria-expanded={!collapsed}
                icon={collapsed ? <PanelLeftOpen className="erp-mirror" size={18} aria-hidden="true" /> : <PanelLeftClose className="erp-mirror" size={18} aria-hidden="true" />}
                onPress={() => setCollapsed((c) => !c)} />
            </div>
          </aside>
        )}
        {!locked && (
          <Dialog drawer side="start" title={t('shell.menu.label')} isOpen={drawer} onOpenChange={setDrawer}>
            <NavList label={t('shell.menu.label')} sections={sections} onNavigate={() => setDrawer(false)} />
          </Dialog>
        )}
        <main id="main" ref={main} tabIndex={-1} className="erp-shell-main">
          {!locked && <LicenceBanners />}
          <Outlet context={screens} />
          <footer className="erp-shell-footer">
            <span>© {new Date(systemClock.now()).getUTCFullYear()}</span>
            <bdi data-customer-data="">{companyName(activeCompany, display.language) || brand.productName}</bdi>
          </footer>
        </main>
      </div>
    </div>
  );
}
