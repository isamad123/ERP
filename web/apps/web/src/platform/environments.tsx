// Test environments on the console (slice S1.63b Build items 6 and 7; FR-KRN-TEN-05): each customer's UAT and sandbox copies with their state, address, when they
// were copied and masked, the masking report (counts only, never a value), a new copy (made in the background; it opens only after the masking check passed) and
// retiring a copy. The server decides every rule (licence add-on, one copy of a kind, test recipients, a sandbox's days).
import { useEffect, useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, Dialog, EmptyState, ErrorPanel, PageHeader, ScrollRegion, SelectField, Skeleton, StatusChip, TextAreaField, TextField, useToast, type Status } from '@erp/ui';
import { formatDateTime, formatInteger, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ConsoleProblem, environmentsApi, type EnvironmentRow, type OperationState } from './api';
import { useConsoleSession } from './ConsoleApp';
import { useProblem } from './sign-in';
import './customers-messages';
import './support-messages';
import '../modules/admin/users.css';

const CHIP: Record<string, Status> = { ready: 'active', creating: 'pending', migrating: 'pending', maintenance: 'blocked', retired: 'inactive' };
const STATUS_KEYS = new Set(['ready', 'creating', 'retired', 'maintenance', 'migrating']);
const KEY = ['platform', 'environments'] as const;
const lines = (text: string) => text.split(/[\n,]/).map((x) => x.trim()).filter((x) => x !== '');

export default function EnvironmentsPage() {
  const { t } = useText();
  const { can } = useConsoleSession();
  const { locale, numbers } = useLocaleSettings();
  const toast = useToast();
  const problem = useProblem();
  const client = useQueryClient();
  useEffect(() => { document.title = `${t('pce.title')} – ${t('pc.product')}`; }, [t]);
  const [creating, setCreating] = useState(false);
  const [watching, setWatching] = useState<{ customer: string; kind: string } | null>(null);
  const [report, setReport] = useState<string | null>(null);
  const [retiring, setRetiring] = useState<EnvironmentRow | null>(null);
  const [reason, setReason] = useState('');
  const list = useQuery({ queryKey: KEY, queryFn: ({ signal }) => environmentsApi.list(undefined, signal), refetchInterval: 30_000 });
  const lang = locale === 'ur' ? 'ur' : 'en';
  const when = (value: string | null) => (value ? formatDateTime(value, lang, 'UTC', numbers) : '');
  const failure = list.error instanceof ConsoleProblem ? list.error : null;
  const manage = can('platform.environments.manage');
  const retire = useMutation({
    mutationFn: (row: EnvironmentRow) => environmentsApi.retire(row.code, reason.trim()),
    onSuccess: () => { toast.success(t('pce.retire.done')); setRetiring(null); setReason(''); void client.invalidateQueries({ queryKey: KEY }); },
  });
  const rows = (list.data ?? []).filter((r) => r.envType !== 'production');
  return (
    <div className="erp-page erp-stack">
      <PageHeader title={t('pce.title')} description={t('pce.description')}
        actions={manage ? <Button variant="primary" onPress={() => setCreating(true)}>{t('pce.create')}</Button> : undefined} />
      {list.isPending ? <Skeleton lines={4} /> : list.isError ? (
        <ErrorPanel message={failure?.status === 403 ? t('pce.denied') : t('pce.loadError')} action={<Button variant="primary" onPress={() => { void list.refetch(); }}>{t('pcc.retry')}</Button>} />
      ) : rows.length === 0 ? <EmptyState title={t('pce.empty')} /> : (
        <table className="erp-table erp-table-stack">
          <caption className="erp-visually-hidden">{t('pce.title')}</caption>
          <thead><tr>
            <th scope="col">{t('pce.col.customer')}</th><th scope="col">{t('pce.col.kind')}</th><th scope="col">{t('pce.col.status')}</th><th scope="col">{t('pce.col.hosts')}</th>
            <th scope="col">{t('pce.col.copied')}</th><th scope="col">{t('pce.col.masked')}</th><th scope="col">{t('pce.col.expires')}</th><th scope="col">{t('pce.col.recipients')}</th>
            <th scope="col">{t('pce.col.actions')}</th>
          </tr></thead>
          <tbody>
            {rows.map((r) => (
              <tr key={`${r.code} ${r.createdAt}`}>
                <th scope="row"><bdi className="erp-code">{r.customerCode}</bdi></th>
                <td>{t(`pce.kind.${r.envType}` as MessageKey)}</td>
                <td><StatusChip status={CHIP[r.status] ?? 'info'} label={STATUS_KEYS.has(r.status) ? t(`pce.status.${r.status}` as MessageKey) : r.status} /></td>
                <td><div className="erp-stack">{r.hosts.map((h) => <bdi key={h} className="erp-code">{h}</bdi>)}</div></td>
                <td>{when(r.sourceTakenAt)}</td>
                <td>{when(r.maskedAt)}</td>
                <td>{when(r.expiresAt)}</td>
                <td>{formatInteger(r.allowlistCount, numbers)}</td>
                <td>
                  <span className="erp-row erp-wrap">
                    {r.maskedAt && <Button variant="quiet" aria-label={t('pce.report.for', { code: r.code })} onPress={() => setReport(r.code)}>{t('pce.report')}</Button>}
                    {r.status === 'retired' && !r.maskedAt && rows.find((x) => x.code === r.code) === r && <Button variant="quiet" aria-label={t('pce.why.for', { code: r.code })} onPress={() => setWatching({ customer: r.customerCode, kind: r.envType })}>{t('pce.why')}</Button>}
                    {r.status === 'creating' && <Button variant="quiet" aria-label={t('pce.progress', { code: r.code })} onPress={() => setWatching({ customer: r.customerCode, kind: r.envType })}>{t('pce.progress', { code: r.code })}</Button>}
                    {manage && r.status !== 'retired' && (
                      <Button variant="quiet" aria-label={t('pce.retire.for', { code: r.code })} onPress={() => setRetiring(r)}>{t('pce.retire')}</Button>
                    )}
                  </span>
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      )}
      {creating && <CreateDialog onClose={() => setCreating(false)} onStarted={(customer, kind) => { setCreating(false); setWatching({ customer, kind }); }} />}
      {watching && <ProgressDialog {...watching} onClose={() => { setWatching(null); void client.invalidateQueries({ queryKey: KEY }); }} />}
      {report && <ReportDialog code={report} onClose={() => setReport(null)} />}
      {retiring && (
        <Dialog role="alertdialog" title={t('pce.retire.title')} isOpen onOpenChange={(o) => { if (!o) setRetiring(null); }}
          actions={(close) => (<>
            <Button variant="secondary" onPress={close}>{t('pcc.cancel')}</Button>
            <Button variant="danger" isDisabled={reason.trim() === ''} isPending={retire.isPending} onPress={() => retire.mutate(retiring)}>{t('pce.retire')}</Button>
          </>)}>
          <div className="erp-stack">
            {retire.isError && <Banner tone="danger">{problem(retire.error)}</Banner>}
            <p>{t('pce.retire.effect', { code: retiring.code })}</p>
            <TextAreaField label={t('pce.retire.reason')} value={reason} onChange={setReason} maxLength={500} isRequired />
          </div>
        </Dialog>
      )}
    </div>
  );
}

function CreateDialog({ onClose, onStarted }: { onClose: () => void; onStarted: (customer: string, kind: string) => void }) {
  const { t } = useText();
  const problem = useProblem();
  const [customer, setCustomer] = useState('');
  const [kind, setKind] = useState<'uat' | 'sandbox'>('uat');
  const [admin, setAdmin] = useState('');
  const [allowlist, setAllowlist] = useState('');
  const [hosts, setHosts] = useState('');
  const [days, setDays] = useState('14');
  const create = useMutation({
    mutationFn: () => environmentsApi.create(customer.trim().toLowerCase(), {
      kind, adminEmail: admin.trim(), allowlist: lines(allowlist), hosts: lines(hosts), sandboxDays: kind === 'sandbox' ? Number.parseInt(days, 10) || 0 : null,
    }),
    onSuccess: () => onStarted(customer.trim().toLowerCase(), kind),
  });
  const ready = customer.trim() !== '' && admin.includes('@') && (kind === 'uat' || /^\d+$/.test(days));
  return (
    <Dialog title={t('pce.form.title')} isOpen onOpenChange={(o) => { if (!o) onClose(); }}
      actions={(close) => (<>
        <Button variant="secondary" onPress={close}>{t('pcc.cancel')}</Button>
        <Button variant="primary" isDisabled={!ready} isPending={create.isPending} onPress={() => create.mutate()}>{t('pce.form.submit')}</Button>
      </>)}>
      <div className="erp-stack">
        {create.isError && <Banner tone="danger">{problem(create.error)}</Banner>}
        <TextField label={t('pce.form.customer')} value={customer} onChange={setCustomer} isRequired isCode />
        <SelectField label={t('pce.form.kind')} value={kind} onChange={(v) => setKind(v === 'sandbox' ? 'sandbox' : 'uat')}
          options={[{ id: 'uat', label: t('pce.kind.uat') }, { id: 'sandbox', label: t('pce.kind.sandbox') }]} />
        <TextField label={t('pce.form.admin')} value={admin} onChange={setAdmin} type="email" isRequired help={t('pce.form.admin.help')} />
        <TextAreaField label={t('pce.form.allowlist')} value={allowlist} onChange={setAllowlist} help={t('pce.form.allowlist.help')} />
        <TextAreaField label={t('pce.form.hosts')} value={hosts} onChange={setHosts} help={t('pce.form.hosts.help')} />
        {kind === 'sandbox' && <TextField label={t('pce.form.days')} value={days} onChange={(v) => setDays(v.trim())} inputMode="numeric" isRequired />}
      </div>
    </Dialog>
  );
}

function ProgressDialog({ customer, kind, onClose }: { customer: string; kind: string; onClose: () => void }) {
  const { t } = useText();
  const problem = useProblem();
  const state = useQuery({
    queryKey: ['platform', 'environments', 'progress', customer, kind], queryFn: ({ signal }) => environmentsApi.progress(customer, kind, signal),
    refetchInterval: (q) => ((q.state.data as OperationState | undefined)?.endedAt ? false : 2_000),
  });
  const s = state.data;
  return (
    <Dialog title={t('pce.progress', { code: `${customer}-${kind}` })} isOpen onOpenChange={(o) => { if (!o) onClose(); }}
      actions={(close) => <Button variant="primary" onPress={close}>{t('pce.close')}</Button>}>
      {state.isPending ? <Skeleton lines={4} /> : state.isError ? <Banner tone="info">{t('pce.why.gone')}</Banner> : !s ? <Banner tone="info">{t('pce.form.started')}</Banner> : (
        <div className="erp-stack">
          {s.status === 'failed' && (
            <Banner tone="danger">
              <p>{t('pce.failed', { error: problem(new ConsoleProblem(400, s.error ?? '')) })}</p>
              {s.places && s.places.length > 0 && <ul aria-label={t('pce.failed.places')}>{s.places.map((p) => <li key={p}><bdi className="erp-code">{p}</bdi></li>)}</ul>}
            </Banner>
          )}
          <ol className="erp-stack" aria-label={t('pce.progress', { code: `${customer}-${kind}` })}>
            {s.steps.map((step) => (
              <li key={step}>
                <StatusChip status={s.done.includes(step) ? 'approved' : s.failedStep === step ? 'rejected' : s.current === step ? 'pending' : 'draft'}
                  label={t(`pce.step.${step}` as MessageKey)} />
              </li>
            ))}
          </ol>
        </div>
      )}
    </Dialog>
  );
}

function ReportDialog({ code, onClose }: { code: string; onClose: () => void }) {
  const { t } = useText();
  const report = useQuery({ queryKey: ['platform', 'environments', 'report', code], queryFn: ({ signal }) => environmentsApi.report(code, signal) });
  return (
    <Dialog title={t('pce.report.for', { code })} isOpen onOpenChange={(o) => { if (!o) onClose(); }}
      actions={(close) => <Button variant="primary" onPress={close}>{t('pce.close')}</Button>}>
      {report.isPending ? <Skeleton lines={4} /> : report.isError ? <ErrorPanel message={t('pce.loadError')} />
        : <ScrollRegion label={t('pce.report.for', { code })}><pre className="erp-code">{JSON.stringify(report.data, null, 2)}</pre></ScrollRegion>}
    </Dialog>
  );
}
