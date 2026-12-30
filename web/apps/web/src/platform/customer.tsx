// One customer in the vendor console (slice S1.17b Build items 8 and 9; FR-ADM-PLT-03, -11): its facts, domains, entitlement and usage, the entitlement history and a
// change asked for with a second person's approval, and the lifecycle actions: suspend and resume (asked for, approved by another person), legal hold (platform
// administrators), backup now and the backup history. The server decides every rule; this page asks and shows the answer.
import { lazy, Suspense, useEffect, useState } from 'react';
import { useNavigate, useParams } from 'react-router';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, CheckboxField, Dialog, EmptyState, ErrorPanel, PageHeader, ScrollRegion, SelectField, Skeleton, StatusChip, Tabs, TextAreaField, TextField, useToast, type Status } from '@erp/ui';
import { formatDate, formatDateTime, formatInteger, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { customersApi, ConsoleProblem, type CustomerDetail, type DraftAnswer, type OperationState } from './api';
import { useConsoleSession } from './ConsoleApp';
import { changeBody, EDITIONS, EMPTY_CHANGE, type ChangeDraft, sizeOf } from './customers-model';
import { useProblem } from './sign-in';
import './customers-messages';
import '../modules/admin/users.css';

const LeavingTab = lazy(() => import('./leaving'));
const MoveTab = lazy(() => import('./leaving-move'));

const STATE_CHIP: Record<string, Status> = { running: 'pending', succeeded: 'approved', failed: 'rejected', unknown: 'info' };
const ENTITLEMENT_CHIP: Record<string, Status> = { active: 'active', warning: 'pending', grace: 'pending', read_only: 'blocked', locked: 'rejected', superseded: 'inactive', scheduled: 'pending' };

export default function CustomerPage() {
  const { t } = useText();
  const { code = '' } = useParams();
  const navigate = useNavigate();
  const { can } = useConsoleSession();
  const { locale } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  useEffect(() => { document.title = `${code} – ${t('pcc.customers.title')} – ${t('pc.product')}`; }, [t, code]);
  const detail = useQuery({ queryKey: ['platform', 'customer', code], queryFn: ({ signal }) => customersApi.detail(code, signal) });
  if (detail.isPending) return <div className="erp-page erp-stack"><Skeleton lines={6} /></div>;
  if (detail.isError || !detail.data) {
    const missing = detail.error instanceof ConsoleProblem && detail.error.status === 404;
    return <div className="erp-page"><ErrorPanel title={t(missing ? 'pcc.detail.missing' : 'pcc.detail.loadError')} message={t(missing ? 'pcc.detail.missing' : 'pcc.detail.loadError')}
      action={<Button variant="secondary" onPress={() => { void navigate('/customers'); }}>{t('pcc.detail.back')}</Button>} /></div>;
  }

  const d = detail.data;
  const row = d.row;
  return (
    <div className="erp-page erp-stack">
      <PageHeader title={row.name} description={<><bdi className="erp-code">{row.code}</bdi> · {t(`pcc.status.${row.status}` as MessageKey)}</>}
        breadcrumbs={[{ label: t('pcc.customers.title'), href: '/customers' }, { label: row.code }]} />
      {d.openRequest && <Banner tone="info" action={<Button variant="secondary" onPress={() => { void navigate('/requests'); }}>{t('pcc.detail.openRequests')}</Button>}>{t('pcc.detail.openRequest', { kind: t(`pcc.kind.${d.openRequest}` as MessageKey) })}</Banner>}
      <Tabs label={t('pcc.detail.tabs')} tabs={[
        { id: 'overview', title: t('pcc.tab.overview'), content: <Overview d={d} lang={lang} can={can} /> },
        { id: 'entitlements', title: t('pcc.tab.entitlements'), content: <Entitlements d={d} code={code} can={can} lang={lang} /> },
        { id: 'backups', title: t('pcc.tab.backups'), content: <Backups code={code} can={can} lang={lang} /> },
        { id: 'move', title: t('pcc.tab.server'), content: <Suspense fallback={<Skeleton lines={4} />}><MoveTab code={code} status={row.status} can={can} /></Suspense> },
        { id: 'leaving', title: t('pcc.tab.leaving'), content: <Suspense fallback={<Skeleton lines={5} />}><LeavingTab code={code} can={can} /></Suspense> },
      ]} />
      <p className="erp-muted">{t('pcc.detail.noData')}</p>
    </div>
  );
}

function Overview({ d, lang, can }: { d: CustomerDetail; lang: 'en' | 'ur'; can: (permission: string) => boolean }) {
  const { t } = useText();
  const { numbers } = useLocaleSettings();
  const toast = useToast();
  const problem = useProblem();
  const client = useQueryClient();
  const [dialog, setDialog] = useState<'suspend' | 'resume' | 'hold' | 'release' | null>(null);
  const row = d.row;
  const fact = (label: string, value: string | null | undefined) => <div><dt>{label}</dt><dd>{value ? <bdi>{value}</bdi> : t('pcc.none')}</dd></div>;
  const size = sizeOf(row.storageBytes);
  return (
    <div className="erp-stack">
      <dl className="erp-console-facts">
        {fact(t('pcc.col.region'), row.region)}
        {fact(t('pcc.col.cluster'), row.cluster)}
        {fact(t('pcc.detail.deployment'), d.deploymentType)}
        {fact(t('pcc.detail.country'), d.countryCode)}
        {fact(t('pcc.detail.size'), d.sizeProfile)}
        {fact(t('pcc.col.version'), row.version)}
        {fact(t('pcc.col.edition'), row.edition ? t(`pcc.edition.${row.edition}` as MessageKey) : null)}
        {fact(t('pcc.col.licence'), t(`pcc.licence.${row.licenceState}` as MessageKey))}
        {fact(t('pcc.col.health'), t(`pcc.health.${row.health}` as MessageKey))}
        {fact(t('pcc.col.users'), row.users === null ? null : formatInteger(row.users, numbers))}
        {fact(t('pcc.col.storage'), size ? `${size.value} ${size.unit}` : null)}
        {fact(t('pcc.detail.lastBackup'), row.lastBackupAt ? formatDateTime(row.lastBackupAt, lang, 'UTC', numbers) : t('pcc.never'))}
        {fact(t('pcc.detail.lastRestore'), d.lastRestoreTestAt ? formatDateTime(d.lastRestoreTestAt, lang, 'UTC', numbers) : t('pcc.never'))}
        {fact(t('pcc.detail.legalHold'), row.legalHold ? t('pcc.yes') : t('pcc.no'))}
      </dl>
      <h2>{t('pcc.detail.domains')}</h2>
      <ul>{d.domains.map((host) => <li key={host}><bdi className="erp-code">{host}</bdi></li>)}</ul>
      <h2>{t('pcc.detail.lifecycle')}</h2>
      <p className="erp-muted">{t('pcc.detail.lifecycleHelp')}</p>
      <div className="erp-console-filter-actions">
        {can('platform.tenants.lifecycle') && row.status === 'active' && <Button variant="danger" onPress={() => setDialog('suspend')}>{t('pcc.action.suspend')}</Button>}
        {can('platform.tenants.lifecycle') && row.status === 'suspended' && <Button variant="primary" onPress={() => setDialog('resume')}>{t('pcc.action.resume')}</Button>}
        {can('platform.tenants.legal_hold') && !row.legalHold && <Button variant="secondary" onPress={() => setDialog('hold')}>{t('pcc.action.holdOn')}</Button>}
        {can('platform.tenants.legal_hold') && row.legalHold && <Button variant="secondary" onPress={() => setDialog('release')}>{t('pcc.action.holdOff')}</Button>}
        {!can('platform.tenants.lifecycle') && !can('platform.tenants.legal_hold') && <p className="erp-muted">{t('pcc.detail.noActions')}</p>}
      </div>
      {dialog && (
        <ReasonDialog title={t(`pcc.dialog.${dialog}` as MessageKey, { name: row.name })} body={t(`pcc.dialog.${dialog}Body` as MessageKey)} danger={dialog === 'suspend'}
          onClose={() => setDialog(null)}
          send={(reason) => dialog === 'suspend' ? customersApi.askSuspend(row.code, reason) : dialog === 'resume' ? customersApi.askResume(row.code, reason) : customersApi.legalHold(row.code, dialog === 'hold', reason)}
          onDone={() => {
            setDialog(null);
            toast.success(t(dialog === 'hold' || dialog === 'release' ? 'pcc.dialog.holdDone' : 'pcc.dialog.asked'));
            void client.invalidateQueries({ queryKey: ['platform'] });
          }} problem={problem} />
      )}
    </div>
  );
}

function ReasonDialog({ title, body, danger, send, onDone, onClose, problem }: {
  title: string; body: string; danger?: boolean; send: (reason: string) => Promise<unknown>; onDone: () => void; onClose: () => void; problem: (e: unknown) => string;
}) {
  const { t } = useText();
  const [reason, setReason] = useState('');
  const run = useMutation({ mutationFn: () => send(reason.trim()), onSuccess: onDone });
  return (
    <Dialog title={title} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => (<>
        <Button variant="secondary" onPress={close}>{t('pcc.cancel')}</Button>
        <Button variant={danger ? 'danger' : 'primary'} isPending={run.isPending} isDisabled={!reason.trim()} onPress={() => run.mutate()}>{t('pcc.dialog.send')}</Button>
      </>)}>
      <div className="erp-stack">
        {run.isError && <Banner tone="danger">{problem(run.error)}</Banner>}
        <p>{body}</p>
        <TextAreaField label={t('pcc.dialog.reason')} help={t('pcc.dialog.reasonHelp')} value={reason} onChange={setReason} isRequired maxLength={500} />
      </div>
    </Dialog>
  );
}

function Entitlements({ d, code, can, lang }: { d: CustomerDetail; code: string; can: (permission: string) => boolean; lang: 'en' | 'ur' }) {
  const { t } = useText();
  const { numbers } = useLocaleSettings();
  const [asking, setAsking] = useState(false);
  const history = useQuery({ queryKey: ['platform', 'customer', code, 'entitlements'], queryFn: ({ signal }) => customersApi.entitlements(code, signal) });
  const current = d.entitlement;
  const limits = (current?.claims.limits ?? {}) as Record<string, number>;
  return (
    <div className="erp-stack">
      {current ? (
        <>
          <h2>{t('pcc.ent.current', { version: formatInteger(current.version, numbers) })}</h2>
          <dl className="erp-console-facts">
            <div><dt>{t('pcc.col.edition')}</dt><dd>{t(`pcc.edition.${current.edition}` as MessageKey)}</dd></div>
            <div><dt>{t('pcc.ent.from')}</dt><dd>{formatDate(current.effective_from, lang, 'UTC', numbers)}</dd></div>
            <div><dt>{t('pcc.ent.to')}</dt><dd>{current.expires_at ? formatDate(current.expires_at, lang, 'UTC', numbers) : t('pcc.ent.perpetual')}</dd></div>
            <div><dt>{t('pcc.col.modules')}</dt><dd><bdi className="erp-code">{((current.claims.modules ?? []) as string[]).join(', ') || t('pcc.none')}</bdi></dd></div>
            {Object.entries(limits).map(([key, value]) => <div key={key}><dt><bdi className="erp-code">{key}</bdi></dt><dd>{formatInteger(value, numbers)}{d.usage[usageKey(key)] === undefined ? '' : ` (${t('pcc.ent.inUse', { n: formatInteger(d.usage[usageKey(key)] ?? 0, numbers) })})`}</dd></div>)}
          </dl>
        </>
      ) : <EmptyState title={t('pcc.ent.none')} />}
      {can('platform.entitlements.manage') && <div><Button variant="primary" onPress={() => setAsking(true)}>{t('pcc.ent.change')}</Button></div>}
      <h2>{t('pcc.ent.history')}</h2>
      {history.isPending ? <Skeleton lines={3} /> : history.isError ? <ErrorPanel message={t('pcc.ent.loadError')} action={<Button variant="primary" onPress={() => { void history.refetch(); }}>{t('pcc.retry')}</Button>} /> : (
        <ScrollRegion label={t('pcc.ent.history')}>
          <table className="erp-table erp-table-stack">
            <caption className="erp-visually-hidden">{t('pcc.ent.history')}</caption>
            <thead><tr>
              <th scope="col">{t('pcc.ent.version')}</th><th scope="col">{t('pcc.col.edition')}</th><th scope="col">{t('pcc.col.status')}</th><th scope="col">{t('pcc.ent.from')}</th>
              <th scope="col">{t('pcc.ent.to')}</th><th scope="col">{t('pcc.col.modules')}</th><th scope="col">{t('pcc.ent.requestedBy')}</th><th scope="col">{t('pcc.ent.approvedBy')}</th><th scope="col">{t('pcc.ent.appliedBy')}</th>
            </tr></thead>
            <tbody>
              {(history.data ?? []).map((e) => (
                <tr key={e.version}>
                  <th scope="row">{formatInteger(e.version, numbers)}</th>
                  <td>{t(`pcc.edition.${e.edition}` as MessageKey)}</td>
                  <td><StatusChip status={ENTITLEMENT_CHIP[e.status] ?? 'info'} label={t(`pcc.entStatus.${e.status}` as MessageKey)} /></td>
                  <td>{formatDate(e.effectiveFrom, lang, 'UTC', numbers)}</td>
                  <td>{e.expiresAt ? formatDate(e.expiresAt, lang, 'UTC', numbers) : t('pcc.ent.perpetual')}</td>
                  <td><bdi className="erp-code">{e.modules.join(', ')}</bdi></td>
                  <td><bdi>{e.requestedBy ?? ''}</bdi></td>
                  <td><bdi>{e.approvedBy ?? ''}</bdi></td>
                  <td><bdi>{e.appliedBy}</bdi></td>
                </tr>
              ))}
            </tbody>
          </table>
        </ScrollRegion>
      )}
      {asking && <ChangeDialog code={code} d={d} onClose={() => setAsking(false)} />}
    </div>
  );
}

/** The usage meter that goes with a limit key (the meters are named differently from the limit keys). */
function usageKey(limit: string): string {
  switch (limit) {
    case 'users.named': return 'active_users';
    case 'employees.active': return 'active_employees';
    case 'companies': return 'companies';
    case 'storage.gb': return 'storage_bytes';
    case 'api.calls': return 'api_calls';
    default: return limit;
  }
}

function ChangeDialog({ code, d, onClose }: { code: string; d: CustomerDetail; onClose: () => void }) {
  const { t } = useText();
  const { numbers } = useLocaleSettings();
  const toast = useToast();
  const problem = useProblem();
  const client = useQueryClient();
  const [draft, setDraft] = useState<ChangeDraft>({ ...EMPTY_CHANGE, edition: d.entitlement?.edition ?? '' });
  const [preview, setPreview] = useState<DraftAnswer | null>(null);
  const [error, setError] = useState<string | null>(null);
  const body = changeBody({ ...draft, edition: draft.edition === d.entitlement?.edition ? '' : draft.edition });
  const set = <K extends keyof ChangeDraft>(key: K, value: ChangeDraft[K]) => { setDraft({ ...draft, [key]: value }); setPreview(null); };
  const show = useMutation({ mutationFn: () => customersApi.previewChange(code, body ?? {}), onSuccess: (answer) => { setPreview(answer); setError(null); }, onError: (e: unknown) => setError(problem(e)) });
  const ask = useMutation({
    mutationFn: () => customersApi.askChange(code, body ?? {}),
    onSuccess: () => { toast.success(t('pcc.ent.asked')); void client.invalidateQueries({ queryKey: ['platform'] }); onClose(); },
    onError: (e: unknown) => setError(problem(e)),
  });
  return (
    <Dialog title={t('pcc.ent.change')} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => (<>
        <Button variant="secondary" onPress={close}>{t('pcc.cancel')}</Button>
        <Button variant="secondary" isPending={show.isPending} isDisabled={!body || !draft.effectiveFrom} onPress={() => show.mutate()}>{t('pcc.ent.preview')}</Button>
        <Button variant="primary" isPending={ask.isPending} isDisabled={!body || !preview || !draft.reason.trim()} onPress={() => ask.mutate()}>{t('pcc.ent.ask')}</Button>
      </>)}>
      <div className="erp-stack">
        <p>{t('pcc.ent.changeHelp')}</p>
        {error && <Banner tone="danger">{error}</Banner>}
        {!body && <Banner tone="warning">{t('pcc.ent.limitsInvalid')}</Banner>}
        <TextField label={t('pcc.ent.field.effectiveFrom')} help={t('pcc.ent.field.dateHelp')} value={draft.effectiveFrom} onChange={(v) => set('effectiveFrom', v)} isRequired isCode />
        <TextField label={t('pcc.ent.field.modules')} help={t('pcc.ent.field.modulesHelp', { current: ((d.entitlement?.claims.modules ?? []) as string[]).join(', ') || t('pcc.none') })} value={draft.modules} onChange={(v) => set('modules', v)} isCode />
        <TextField label={t('pcc.ent.field.limits')} help={t('pcc.ent.field.limitsHelp')} value={draft.limits} onChange={(v) => set('limits', v)} isCode />
        <TextField label={t('pcc.ent.field.addons')} help={t('pcc.ent.field.addonsHelp')} value={draft.addons} onChange={(v) => set('addons', v)} isCode />
        <SelectField label={t('pcc.col.edition')} value={draft.edition} onChange={(v) => set('edition', v)} options={EDITIONS.map((e) => ({ id: e, label: t(`pcc.edition.${e}` as MessageKey) }))} />
        <TextField label={t('pcc.ent.field.expiresAt')} help={t('pcc.ent.field.dateHelp')} value={draft.expiresAt} onChange={(v) => set('expiresAt', v)} isCode isDisabled={draft.clearExpiry} />
        <CheckboxField label={t('pcc.ent.field.clearExpiry')} isSelected={draft.clearExpiry} onChange={(v) => set('clearExpiry', v)} />
        <TextField label={t('pcc.ent.field.maintenance')} help={t('pcc.ent.field.dateHelp')} value={draft.maintenanceExpiresAt} onChange={(v) => set('maintenanceExpiresAt', v)} isCode isDisabled={draft.clearMaintenance} />
        <CheckboxField label={t('pcc.ent.field.clearMaintenance')} isSelected={draft.clearMaintenance} onChange={(v) => set('clearMaintenance', v)} />
        <TextAreaField label={t('pcc.dialog.reason')} help={t('pcc.dialog.reasonHelp')} value={draft.reason} onChange={(v) => setDraft({ ...draft, reason: v })} isRequired maxLength={500} />
        {preview && (
          <div className="erp-stack" aria-live="polite">
            <h3>{t('pcc.ent.differences', { version: formatInteger(Number((preview.payload as { version?: number }).version ?? 0), numbers) })}</h3>
            {preview.differences.length === 0 ? <p>{t('pcc.ent.noDifferences')}</p> : (
              <ScrollRegion label={t('pcc.ent.differences', { version: '' })}>
                <table className="erp-table erp-table-stack">
                  <thead><tr><th scope="col">{t('pcc.ent.diff.field')}</th><th scope="col">{t('pcc.ent.diff.current')}</th><th scope="col">{t('pcc.ent.diff.proposed')}</th></tr></thead>
                  <tbody>{preview.differences.map((x) => <tr key={x.field}><th scope="row"><bdi className="erp-code">{x.field}</bdi></th><td><bdi>{x.current ?? t('pcc.none')}</bdi></td><td><bdi>{x.proposed ?? t('pcc.none')}</bdi></td></tr>)}</tbody>
                </table>
              </ScrollRegion>
            )}
          </div>
        )}
      </div>
    </Dialog>
  );
}

function Backups({ code, can, lang }: { code: string; can: (permission: string) => boolean; lang: 'en' | 'ur' }) {
  const { t } = useText();
  const { numbers } = useLocaleSettings();
  const toast = useToast();
  const problem = useProblem();
  const client = useQueryClient();
  const history = useQuery({ queryKey: ['platform', 'customer', code, 'backups'], queryFn: ({ signal }) => customersApi.backups(code, signal) });
  const [state, setState] = useState<OperationState | null>(null);
  const start = useMutation({
    mutationFn: () => customersApi.backupNow(code),
    onSuccess: (s) => setState(s),
    onError: (e: unknown) => toast.error(problem(e)),
  });
  const running = state?.status === 'running';
  useEffect(() => {
    if (!running) return undefined;
    const timer = window.setInterval(() => {
      void customersApi.backupState(code).then((next) => {
        setState(next);
        if (next.status !== 'running') { void client.invalidateQueries({ queryKey: ['platform'] }); toast[next.status === 'succeeded' ? 'success' : 'error'](t(next.status === 'succeeded' ? 'pcc.backup.done' : 'pcc.backup.failed')); }
      }, () => undefined);
    }, 1500);
    return () => window.clearInterval(timer);
  }, [running, code, client, toast, t]);
  return (
    <div className="erp-stack">
      {can('platform.backups') ? (
        <div className="erp-console-filter-actions">
          <Button variant="primary" isPending={start.isPending || running} onPress={() => start.mutate()}>{t('pcc.backup.now')}</Button>
          {state && <StatusChip status={STATE_CHIP[state.status] ?? 'info'} label={t(`pcc.op.${state.status}` as MessageKey)} />}
        </div>
      ) : <p className="erp-muted">{t('pcc.backup.noRight')}</p>}
      {state?.status === 'failed' && state.error && <Banner tone="danger">{state.error}</Banner>}
      <h2>{t('pcc.backup.history')}</h2>
      {history.isPending ? <Skeleton lines={3} /> : history.isError ? <ErrorPanel message={t('pcc.backup.loadError')} action={<Button variant="primary" onPress={() => { void history.refetch(); }}>{t('pcc.retry')}</Button>} />
        : (history.data ?? []).length === 0 ? <EmptyState title={t('pcc.backup.empty')} /> : (
          <ScrollRegion label={t('pcc.backup.history')}>
            <table className="erp-table erp-table-stack">
              <caption className="erp-visually-hidden">{t('pcc.backup.history')}</caption>
              <thead><tr><th scope="col">{t('pcc.backup.when')}</th><th scope="col">{t('pcc.backup.what')}</th><th scope="col">{t('pcc.backup.by')}</th><th scope="col">{t('pcc.col.status')}</th></tr></thead>
              <tbody>{(history.data ?? []).map((b) => (
                <tr key={`${b.at}${b.action}`}>
                  <th scope="row">{formatDateTime(b.at, lang, 'UTC', numbers)}</th>
                  <td>{t(`pcc.backup.action.${b.action.replaceAll('.', '_')}` as MessageKey)}</td>
                  <td><bdi>{b.by ?? ''}</bdi></td>
                  <td>{t(`pcc.audit.${b.outcome}` as MessageKey)}</td>
                </tr>
              ))}</tbody>
            </table>
          </ScrollRegion>
        )}
    </div>
  );
}
