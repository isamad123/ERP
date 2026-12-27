// The home page "Waiting for you" (slice S1.12b Build item 11, S1.12 ruling Q8): approvals waiting for the person, unread notifications and the
// tiles of the modules, arranged by the set-up of the person's role (S1.91, FR-HRM-SSP-06). The set-up only arranges; every tile keeps its own
// permission.
import { lazy, Suspense, useEffect, type ReactNode } from 'react';
import { useQuery } from '@tanstack/react-query';
import { Bell, ClipboardCheck, ListChecks } from 'lucide-react';
import { ErrorPanel, Link, PageHeader, Skeleton } from '@erp/ui';
import { formatInteger, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../api/client';
import { kernel, notifications } from '../api/kernel';
import { homeApi } from '../api/home';
import { arrange } from './home-arrange';
import { setupApi, stepsOpen, untouched } from '../api/setup';
import { useNavigate } from 'react-router';
import { useShell } from '../shell/context';
import { unreadKey } from '../shell/TopBar';
import { homeWidgets } from '../modules/home-widgets';
import { usePageTitle } from './errors';

/** The guide is offered once per page load (a person who leaves it is not sent back at every visit to the home page). */
const offered = { done: false };

// The welcome text and the quick links of a role's set-up (S1.91), loaded only when there is a set-up to draw.
const HomeIntro = lazy(() => import('../modules/kernel/home-intro'));

export function HomePage() {
  const { t } = useText();
  const { can, me } = useShell();
  usePageTitle(t('home.title'));
  const approvals = can('wf.workflow_tasks.read');
  const notices = can('ntf.in_app_items.read');
  const counts = useQuery({ queryKey: ['wf', 'counts'], queryFn: kernel.inboxCounts, enabled: approvals });
  const unread = useQuery({ queryKey: unreadKey, queryFn: notifications.unreadCount, enabled: notices });
  // S1.18b (ruling Q1): a tenant administrator sees the set-up guide as a card until every step is done or skipped, and is taken to it once
  // when nothing has been touched yet (the first sign-in). Other people never see it: the permission decides.
  const setup = can('cfg.setup_tasks.update');
  const guide = useQuery({ queryKey: ['cfg', 'readiness', me.defaultCompanyId ?? ''], queryFn: () => setupApi.overview(me.defaultCompanyId ?? me.companies[0]?.id ?? null), enabled: setup, retry: false });
  const navigate = useNavigate();
  // S1.26a: the tiles other modules registered, for the permissions the person holds.
  const widgets = homeWidgets().filter((w) => !w.permission || can(w.permission));
  const waiting = guide.data ? stepsOpen(guide.data.steps) : 0;
  // S1.91: the set-up of the person's role; without one (or when it cannot be read) the home is the plain one.
  const arranged = useQuery({ queryKey: ['kernel', 'home'], queryFn: homeApi.mine, retry: false });
  const layout = arranged.data?.layout ?? null;
  useEffect(() => {
    if (guide.data && untouched(guide.data.steps) && !offered.done) { offered.done = true; void navigate('/setup'); }
  }, [guide.data, navigate]);
  const pending = (approvals && counts.isPending) || (notices && unread.isPending) || arranged.isPending;
  const failed = (approvals && counts.isError ? counts.error : null) ?? (notices && unread.isError ? unread.error : null);

  const tiles: { id: string; node: ReactNode }[] = [];
  if (approvals && counts.data) {
    tiles.push({ id: 'approvals', node: <Tile key="approvals" icon={<ClipboardCheck size={24} aria-hidden="true" />} count={counts.data.total + counts.data.changeApprovals}
      labelKey="home.approvals" emptyKey="home.approvals.none" href="/approvals" linkKey="home.approvals.open" /> });
  }
  if (notices && unread.data) {
    tiles.push({ id: 'unread', node: <Tile key="unread" icon={<Bell size={24} aria-hidden="true" />} count={unread.data.unread}
      labelKey="home.unread" emptyKey="home.unread.none" href="/notifications" linkKey="home.unread.open" /> });
  }
  if (setup && waiting > 0) {
    tiles.push({ id: 'setup', node: <Tile key="setup" icon={<ListChecks size={24} aria-hidden="true" />} count={waiting} labelKey="home.setup.body" emptyKey="home.setup.title" href="/setup" linkKey="home.setup.open" /> });
  }
  for (const w of widgets) tiles.push({ id: w.id, node: <Suspense key={w.id} fallback={null}><w.component /></Suspense> });
  // The administrator's set-up guide is no tile a role can arrange away (S1.91, R-2742).
  const shown = arrange(tiles, layout?.tiles.filter((x) => x.id !== 'setup'));

  return (
    <div className="erp-page">
      <PageHeader title={t('home.title')} description={t('home.greeting', { name: me.displayName })} />
      {pending && <Skeleton lines={3} />}
      {failed && <ErrorPanel message={t('home.loadError')} reference={failed instanceof ApiProblem ? failed.reference : null} />}
      {!pending && !failed && layout && (layout.welcome || layout.links.length > 0) && (
        <Suspense fallback={null}><HomeIntro welcome={layout.welcome} links={layout.links} /></Suspense>
      )}
      {!pending && !failed && (
        <ul className="erp-tiles">
          {shown.map((x) => x.node)}
          {shown.length === 0 && <li className="erp-tile erp-muted">{t('home.nothing')}</li>}
        </ul>
      )}
    </div>
  );
}

function Tile({ icon, count, labelKey, emptyKey, href, linkKey }: { icon: React.ReactNode; count: number; labelKey: MessageKey; emptyKey: MessageKey; href: string; linkKey: MessageKey }) {
  const { t } = useText();
  const { numbers } = useLocaleSettings();
  return (
    <li className="erp-tile">
      {icon}
      {count > 0 && <p className="erp-tile-value" aria-hidden="true">{formatInteger(count, numbers)}</p>}
      <h2>{count > 0 ? t(labelKey, { count: formatInteger(count, numbers), n: count }) : t(emptyKey)}</h2>
      <Link href={href}>{t(linkKey)}</Link>
    </li>
  );
}
