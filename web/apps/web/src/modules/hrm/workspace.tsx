// The HR and payroll workspaces (slice S1.26b Build item 7; FR-HRM-SSP-03): one queue of what needs attention, merged from the sources the server registers for the workspace, with who has to act,
// when, and a quick action. The server answers one page at a time (low-bandwidth rule); the payroll workspace never carries an amount. Company dates come from the server's answers.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, EmptyState, ErrorPanel, Link, PageHeader, ScrollRegion, SelectField, Skeleton, StatusChip, useToast, type Status } from '@erp/ui';
import { formatDate, formatInteger, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { meApi } from '../../api/me';
import { teamApi, type WorkspaceCode, type WorkspaceItemRow } from '../../api/team';
import { useShell } from '../../shell/context';
import { FunctionGate, useRefusal } from './me-parts';
import { ApprovalAlerts, DeviceSupport, WorkforceTiles } from './workspace-hr';
import './workspace-messages';
import './live.css';

const PAGE_SIZE = 25;
export const WORKSPACE_KEY = ['hrm', 'workspace'] as const;
const TONE: Record<string, Status> = { overdue: 'rejected', failed: 'rejected', due: 'pending', submitted: 'pending', in_progress: 'on_hold' };
const KNOWN_STATUS = new Set(['submitted', 'in_progress', 'verified', 'requested', 'active', 'on_notice', 'extended', 'open', 'due', 'overdue', 'failed', 'created', 'inputs_imported', 'calculated', 'validated', 'in_review', 'approved', 'locked', 'paid', 'posted', 'cancel_requested']);

function Workspace({ code, permission, title, description }: { code: WorkspaceCode; permission: string; title: string; description: string }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const toast = useToast();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const [source, setSource] = useState('');
  const [page, setPage] = useState(1);
  useDocumentTitle(title);
  const list = useQuery({ queryKey: [...WORKSPACE_KEY, code, source, page], queryFn: ({ signal }) => teamApi.workspace(code, { ...(source ? { source } : {}), page, pageSize: PAGE_SIZE }, signal), enabled: can(permission), placeholderData: (p) => p });
  const start = useMutation({
    mutationFn: async (item: WorkspaceItemRow) => {
      const queue = await meApi.queue('submitted');
      const row = queue.find((q) => q.id === item.id);
      if (!row) throw new ApiProblem(409, 'errors.hrm.ssp.not_pending', [], {}, null);
      return meApi.handle(item.id, { status: 'in_progress', rowVersion: row.rowVersion });
    },
    onSuccess: async () => { toast.success(t('ws.started')); await queryClient.invalidateQueries({ queryKey: WORKSPACE_KEY }); },
    onError: (e) => toast.error(refusal(e)),
  });
  if (!can(permission)) return <div className="erp-page"><PageHeader title={title} /><EmptyState title={t('ws.denied')} /></div>;
  const total = list.data?.total ?? 0;
  const pages = Math.max(1, Math.ceil((source ? list.data?.sources.find((s) => s.code === source)?.total ?? 0 : total) / PAGE_SIZE));
  const when = (d: string | null) => (d ? formatDate(`${d}T12:00:00Z`, lang, timeZone, numbers) : '');
  const ownerText = (i: WorkspaceItemRow) => (i.mine ? t('ws.owner.mine') : t(`ws.owner.${i.owner.startsWith('role:') ? i.owner.slice(5) : i.owner}` as MessageKey));
  const statusText = (s: string) => t(`ws.status.${KNOWN_STATUS.has(s) ? s : 'other'}` as MessageKey);
  const what = (i: WorkspaceItemRow) => (i.kind === 'expiring' || i.kind === 'requested_overdue' ? `${t(`ws.source.${i.source}` as MessageKey)}: ${t(`ws.kind.${i.kind}` as MessageKey)}` : t(`ws.source.${i.source}` as MessageKey));
  return (
    <div className="erp-page">
      <PageHeader title={title} description={description} />
      <div className="erp-stack">
        {code === 'hr' && <><ApprovalAlerts /><WorkforceTiles /></>}
        {list.data && <p className="erp-muted" aria-live="polite">{t('ws.total', { count: formatInteger(total, numbers) })}</p>}
        <SelectField label={t('ws.filter')} options={[{ id: '', label: t('ws.filter.all') }, ...(list.data?.sources ?? []).map((s) => ({ id: s.code, label: `${t(`ws.source.${s.code}` as MessageKey)} (${formatInteger(s.total, numbers)})` }))]} value={source} onChange={(v) => { setSource(v); setPage(1); }} />
        {list.isPending && <Skeleton />}
        {list.isError && <ErrorPanel title={t('ws.loadError')} message={refusal(list.error)} />}
        {list.data && list.data.items.length === 0 && <EmptyState title={t('ws.empty')} level={2}>{t('ws.empty.body')}</EmptyState>}
        {list.data && list.data.items.length > 0 && (
          <ScrollRegion className="erp-live-scroll" label={title}>
            <table className="erp-table erp-pos-table">
              <caption className="erp-visually-hidden">{title}</caption>
              <thead><tr><th scope="col">{t('ws.col.what')}</th><th scope="col">{t('ws.col.who')}</th><th scope="col">{t('ws.col.owner')}</th><th scope="col">{t('ws.col.due')}</th><th scope="col">{t('ws.col.age')}</th><th scope="col">{t('ws.col.status')}</th><th scope="col">{t('ws.col.action')}</th></tr></thead>
              <tbody>{list.data.items.map((i) => (
                <tr key={`${i.source}-${i.id}`}>
                  <td>{what(i)}</td>
                  <td><bdi>{[i.employeeNo, i.subject].filter(Boolean).join(' · ')}</bdi></td>
                  <td>{ownerText(i)}</td>
                  <td>{when(i.due)}</td>
                  <td>{i.ageDays != null && t('ws.age', { days: i.ageDays, shown: formatInteger(i.ageDays, numbers) })}</td>
                  <td><StatusChip status={TONE[i.status] ?? 'inactive'} label={statusText(i.status)} />{i.detail && i.detail !== 'not_required' && <span className="erp-muted"> {t(`ws.detail.${i.detail}` as MessageKey)}</span>}</td>
                  <td>{i.action === 'start'
                    ? <Button variant="secondary" isPending={start.isPending && start.variables?.id === i.id} isDisabled={!writable} onPress={() => start.mutate(i)}>{t('ws.action.start')}</Button>
                    : <Link href={i.link}>{t(i.action === 'readiness' ? 'ws.action.readiness' : 'ws.action.open')}</Link>}</td>
                </tr>))}</tbody>
            </table>
          </ScrollRegion>)}
        {pages > 1 && (
          <nav className="erp-row" aria-label={title}>
            <Button variant="quiet" isDisabled={page <= 1} onPress={() => setPage(page - 1)}>{t('ws.prev')}</Button>
            <span>{t('ws.page', { page: formatInteger(page, numbers), pages: formatInteger(pages, numbers) })}</span>
            <Button variant="quiet" isDisabled={page >= pages} onPress={() => setPage(page + 1)}>{t('ws.next')}</Button>
          </nav>)}
        {code === 'hr' && <DeviceSupport />}
        {start.isError && <Banner tone="danger" title={refusal(start.error)}>{null}</Banner>}
      </div>
    </div>
  );
}

export function HrWorkspaceScreen() {
  const { t } = useText();
  return <FunctionGate code="workspace_hr" title={t('ws.hr.title')} off={t('ws.off')}><Workspace code="hr" permission="hrm.workspace.hr" title={t('ws.hr.title')} description={t('ws.hr.description')} /></FunctionGate>;
}

export function PayrollWorkspaceScreen() {
  const { t } = useText();
  return <FunctionGate code="workspace_payroll" title={t('ws.payroll.title')} off={t('ws.off')}><Workspace code="payroll" permission="hrm.workspace.payroll" title={t('ws.payroll.title')} description={t('ws.payroll.description')} /></FunctionGate>;
}
