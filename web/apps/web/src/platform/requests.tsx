// Requests waiting for a second person (slice S1.17b Build items 8 and 9; FR-ADM-PLT-03, -10, -11; ruling Q7): entitlement changes, suspend and resume, and the
// held changes of platform admins and licensing people. Nobody decides their own request nor one of a person whose account they created or reset; the server
// refuses and says why. An approved entitlement change waits for the issuer's signed file, which is sent here and must carry exactly the approved payload.
import { lazy, Suspense, useEffect, useRef, useState } from 'react';
import { Link as RouterLink } from 'react-router';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, Dialog, EmptyState, ErrorPanel, PageHeader, ScrollRegion, SelectField, Skeleton, StatusChip, TextAreaField, useToast, type Status } from '@erp/ui';
import { formatDateTime, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { requestsApi, ConsoleProblem, type RequestRow } from './api';
import { useConsoleSession } from './ConsoleApp';
import { useProblem } from './sign-in';
import './customers-messages';
import '../modules/admin/users.css';

const LeavingRequest = lazy(() => import('./leaving-request'));

const CHIP: Record<string, Status> = { pending: 'pending', approved: 'approved', rejected: 'rejected', withdrawn: 'inactive', expired: 'inactive', applied: 'approved', failed: 'rejected' };
type Action = { kind: 'approve' | 'reject' | 'apply'; row: RequestRow } | null;

export default function RequestsPage() {
  const { t } = useText();
  const { me, can } = useConsoleSession();
  const { locale, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const toast = useToast();
  const problem = useProblem();
  const client = useQueryClient();
  useEffect(() => { document.title = `${t('pcc.requests.title')} – ${t('pc.product')}`; }, [t]);
  const [view, setView] = useState<'open' | 'mine' | 'all'>('open');
  const [action, setAction] = useState<Action>(null);
  const list = useQuery({ queryKey: ['platform', 'requests', view], queryFn: ({ signal }) => requestsApi.list(view, signal), refetchOnMount: 'always' });
  const done = (message: MessageKey) => { toast.success(t(message)); void client.invalidateQueries({ queryKey: ['platform'] }); };
  const withdraw = useMutation({ mutationFn: (id: string) => requestsApi.withdraw(id), onSuccess: () => done('pcc.requests.withdrawn'), onError: (e: unknown) => toast.error(problem(e)) });
  const rows = list.data ?? [];
  const failure = list.error instanceof ConsoleProblem ? list.error : null;
  const mayDecide = (row: RequestRow) => row.status === 'pending' && can('platform.requests.approve') && row.requestedBy !== me?.id && row.targetUserId !== me?.id;
  return (
    <div className="erp-page erp-stack">
      <PageHeader title={t('pcc.requests.title')} description={t('pcc.requests.description')} />
      <div className="erp-console-filters">
        <SelectField label={t('pcc.requests.view')} value={view} onChange={(v) => setView(v as 'open' | 'mine' | 'all')}
          options={(['open', 'mine', 'all'] as const).map((v) => ({ id: v, label: t(`pcc.requests.view.${v}` as MessageKey) }))} />
      </div>
      {list.isPending ? <Skeleton lines={5} /> : list.isError ? (
        <ErrorPanel message={failure?.status === 403 ? t('pcc.requests.denied') : t('pcc.requests.loadError')} action={<Button variant="primary" onPress={() => { void list.refetch(); }}>{t('pcc.retry')}</Button>} />
      ) : rows.length === 0 ? <EmptyState title={t('pcc.requests.empty')} /> : (
        <ScrollRegion label={t('pcc.requests.region')}>
          <table className="erp-table erp-table-stack">
            <caption className="erp-visually-hidden">{t('pcc.requests.title')}</caption>
            <thead><tr>
              <th scope="col">{t('pcc.requests.col.kind')}</th><th scope="col">{t('pcc.requests.col.subject')}</th><th scope="col">{t('pcc.requests.col.reason')}</th>
              <th scope="col">{t('pcc.requests.col.asked')}</th><th scope="col">{t('pcc.requests.col.status')}</th><th scope="col">{t('pcc.requests.col.decided')}</th>
              <th scope="col">{t('pcc.requests.col.ends')}</th><th scope="col">{t('pcc.requests.col.actions')}</th>
            </tr></thead>
            <tbody>
              {rows.map((r) => (
                <tr key={r.id}>
                  <th scope="row">{t(`pcc.kind.${r.kind}` as MessageKey)}</th>
                  <td>{r.tenantCode ? <RouterLink to={`/customers/${r.tenantCode}`}><bdi className="erp-code">{r.tenantCode}</bdi></RouterLink>
                    : r.kind === 'fleet_run' ? <RouterLink to="/fleet">{t('pcc.requests.fleetRun', { no: String(r.payload.run_no ?? '') })}</RouterLink>
                      : r.kind === 'push_relay_unblock' ? <RelayLicence row={r} />
                        : <bdi>{(r.payload.email as string | undefined) ?? r.targetEmail ?? ''}</bdi>}</td>
                  <td><bdi>{r.reason}</bdi></td>
                  <td><bdi>{r.requestedByEmail}</bdi><br /><span className="erp-muted">{formatDateTime(r.requestedAt, lang, 'UTC', numbers)}</span></td>
                  <td><StatusChip status={CHIP[r.status] ?? 'info'} label={t(`pcc.requests.status.${r.status}` as MessageKey)} /></td>
                  <td>{r.decidedByEmail ? <><bdi>{r.decidedByEmail}</bdi><br /><span className="erp-muted">{r.decidedAt ? formatDateTime(r.decidedAt, lang, 'UTC', numbers) : ''}</span></> : ''}</td>
                  <td>{formatDateTime(r.expiresAt, lang, 'UTC', numbers)}</td>
                  <td>
                    <div className="erp-console-filter-actions">
                      {mayDecide(r) && <Button variant="primary" onPress={() => setAction({ kind: 'approve', row: r })}>{t('pcc.requests.approve')}</Button>}
                      {mayDecide(r) && <Button variant="secondary" onPress={() => setAction({ kind: 'reject', row: r })}>{t('pcc.requests.reject')}</Button>}
                      {r.status === 'approved' && r.kind === 'entitlement_change' && can('platform.entitlements.manage') && <Button variant="primary" onPress={() => setAction({ kind: 'apply', row: r })}>{t('pcc.requests.apply')}</Button>}
                      {r.status === 'approved' && r.kind === 'entitlement_change' && !can('platform.entitlements.manage') && <span className="erp-muted">{t('pcc.requests.waitingFile')}</span>}
                      {(r.status === 'pending' || r.status === 'approved') && r.requestedBy === me?.id && <Button variant="quiet" isPending={withdraw.isPending} onPress={() => withdraw.mutate(r.id)}>{t('pcc.requests.withdraw')}</Button>}
                      {r.status === 'pending' && r.requestedBy === me?.id && <span className="erp-muted">{t('pcc.requests.ownRequest')}</span>}
                    </div>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </ScrollRegion>
      )}
      {action && <DecisionDialog action={action} onClose={() => setAction(null)} onDone={(message) => { setAction(null); done(message); }} />}
    </div>
  );
}

function DecisionDialog({ action, onClose, onDone }: { action: NonNullable<Action>; onClose: () => void; onDone: (message: MessageKey) => void }) {
  const { t } = useText();
  const problem = useProblem();
  const { kind, row } = action;
  const [note, setNote] = useState('');
  const [file, setFile] = useState<{ name: string; text: string } | null>(null);
  const input = useRef<HTMLInputElement>(null);
  const run = useMutation({
    mutationFn: () => kind === 'approve' ? requestsApi.approve(row.id, note) : kind === 'reject' ? requestsApi.reject(row.id, note) : requestsApi.apply(row.id, file?.text ?? ''),
    onSuccess: () => onDone(kind === 'approve' ? 'pcc.requests.approved' : kind === 'reject' ? 'pcc.requests.rejected' : 'pcc.requests.applied'),
  });
  const payload = JSON.stringify(row.payload, null, 2);
  const { locale, numbers } = useLocaleSettings();
  const when = (value: unknown) => (typeof value === 'string' ? formatDateTime(value, locale === 'ur' ? 'ur' : 'en', 'UTC', numbers) : '-');
  // Review N2 (R-683): the second person sees what a rollback loses before deciding.
  const lost = row.kind === 'fleet_rollback' ? row.payload.lost as { backup_taken_at?: unknown; maintenance_since?: unknown } | undefined : undefined;
  return (
    <Dialog title={t(`pcc.requests.dialog.${kind}` as MessageKey)} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => (<>
        <Button variant="secondary" onPress={close}>{t('pcc.cancel')}</Button>
        <Button variant={kind === 'reject' ? 'danger' : 'primary'} isPending={run.isPending} isDisabled={kind === 'apply' && !file} onPress={() => run.mutate()}>{t(`pcc.requests.${kind}` as MessageKey)}</Button>
      </>)}>
      <div className="erp-stack">
        {run.isError && <Banner tone="danger">{problem(run.error)}</Banner>}
        <p><strong>{t(`pcc.kind.${row.kind}` as MessageKey)}</strong>{row.tenantCode ? <> · <bdi className="erp-code">{row.tenantCode}</bdi></> : null}
          {row.kind === 'push_relay_unblock' ? <> · <RelayLicence row={row} /></> : null}</p>
        <p><bdi>{row.reason}</bdi></p>
        {(row.kind === 'tenant_close' || row.kind === 'tenant_delete' || row.kind === 'tenant_move') && <Suspense fallback={<Skeleton lines={3} />}><LeavingRequest row={row} /></Suspense>}
        {row.kind === 'fleet_rollback' && <Banner tone="warning">{t('pcc.requests.rollbackLoss', { backup: when(lost?.backup_taken_at), since: when(lost?.maintenance_since) })}</Banner>}
        {row.kind === 'entitlement_change' && <ScrollRegion label={t('pcc.requests.payload')}><pre className="erp-code erp-console-json">{payload}</pre></ScrollRegion>}
        {kind !== 'apply' && <TextAreaField label={t('pcc.requests.note')} value={note} onChange={setNote} maxLength={500} />}
        {kind === 'apply' && (
          <div className="erp-stack">
            <p>{t('pcc.requests.applyHelp')}</p>
            <input ref={input} className="erp-visually-hidden" type="file" accept=".json,application/json" aria-label={t('pcc.requests.file')} tabIndex={-1}
              onChange={(e) => { const f = e.target.files?.[0]; if (f) void f.text().then((text) => setFile({ name: f.name, text })); }} />
            <Button variant="secondary" onPress={() => input.current?.click()}>{t('pcc.requests.chooseFile')}</Button>
            {file && <p><bdi className="erp-code">{file.name}</bdi></p>}
          </div>
        )}
      </div>
    </Dialog>
  );
}

/** The licence of a push relay unblock (S1.77a): its code, linked to its page on the push relay when the person may read it. */
function RelayLicence({ row }: { row: RequestRow }) {
  const { t } = useText();
  const { can } = useConsoleSession();
  const code = typeof row.payload.licence === 'string' ? row.payload.licence : '';
  const id = typeof row.payload.licence_id === 'string' ? row.payload.licence_id : '';
  const label = t('pcc.requests.licence', { code });
  return id && can('platform.push_relay.read') ? <RouterLink to={`/push-relay/${id}`}>{label}</RouterLink> : <span>{label}</span>;
}
