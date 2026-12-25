// Vendor support access on the console (slice S1.63b Build item 10; FR-KRN-TEN-12, FR-ADM-PLT-09): a support person asks a customer for read-only access to areas
// for a while with a reason; the customer's administrator decides in the customer's own application. An approved grant is opened here for a short read-only session
// of the customer's address in a new tab (the token rides in the address's fragment, never in storage). The server decides every rule and records every use.
import { useEffect, useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, CheckboxField, Dialog, EmptyState, ErrorPanel, PageHeader, SelectField, Skeleton, StatusChip, TextAreaField, TextField, useToast, type Status } from '@erp/ui';
import { formatDateTime, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ConsoleProblem, supportApi, supportSessionUrl, type SupportGrantRow } from './api';
import { useConsoleSession } from './ConsoleApp';
import { useProblem } from './sign-in';
import './customers-messages';
import './support-messages';
import '../modules/admin/users.css';

const CHIP: Record<SupportGrantRow['status'], Status> = { requested: 'pending', approved: 'active', rejected: 'rejected', revoked: 'blocked', expired: 'inactive', withdrawn: 'inactive' };
const AREAS = ['configuration', 'hrm'] as const;
const KEY = ['platform', 'support-grants'] as const;

export default function SupportPage() {
  const { t } = useText();
  const { me, can } = useConsoleSession();
  const { locale, numbers } = useLocaleSettings();
  const toast = useToast();
  const problem = useProblem();
  const client = useQueryClient();
  useEffect(() => { document.title = `${t('pcs.title')} – ${t('pc.product')}`; }, [t]);
  const [asking, setAsking] = useState(false);
  const list = useQuery({ queryKey: KEY, queryFn: ({ signal }) => supportApi.list(undefined, signal), refetchInterval: 30_000 });
  const lang = locale === 'ur' ? 'ur' : 'en';
  const when = (value: string | null, none: string) => (value ? formatDateTime(value, lang, 'UTC', numbers) : none);
  const failure = list.error instanceof ConsoleProblem ? list.error : null;
  const mine = (g: SupportGrantRow) => me?.id === g.platformUserId;
  const open = useMutation({
    mutationFn: (g: SupportGrantRow) => supportApi.open(g.id),
    onSuccess: (opened) => {
      window.open(supportSessionUrl(opened), '_blank', 'noopener,noreferrer');
      toast.success(t('pcs.opened', { code: opened.grant.code, time: when(opened.expiresAt, '') }));
    },
    onError: (e) => toast.error(problem(e)),
  });
  const withdraw = useMutation({
    mutationFn: (g: SupportGrantRow) => supportApi.withdraw(g.id),
    onSuccess: () => { toast.success(t('pcs.withdrawn')); void client.invalidateQueries({ queryKey: KEY }); },
    onError: (e) => toast.error(problem(e)),
  });
  const rows = list.data ?? [];
  return (
    <div className="erp-page erp-stack">
      <PageHeader title={t('pcs.title')} description={t('pcs.description')}
        actions={can('platform.support.request') ? <Button variant="primary" onPress={() => setAsking(true)}>{t('pcs.request')}</Button> : undefined} />
      {list.isPending ? <Skeleton lines={4} /> : list.isError ? (
        <ErrorPanel message={failure?.status === 403 ? t('pcs.denied') : t('pcs.loadError')} action={<Button variant="primary" onPress={() => { void list.refetch(); }}>{t('pcc.retry')}</Button>} />
      ) : rows.length === 0 ? <EmptyState title={t('pcs.empty')} /> : (
        <table className="erp-table erp-table-stack">
          <caption className="erp-visually-hidden">{t('pcs.title')}</caption>
          <thead><tr>
            <th scope="col">{t('pcs.col.customer')}</th><th scope="col">{t('pcs.col.person')}</th><th scope="col">{t('pcs.col.areas')}</th><th scope="col">{t('pcs.col.reason')}</th>
            <th scope="col">{t('pcs.col.status')}</th><th scope="col">{t('pcs.col.until')}</th><th scope="col">{t('pcs.col.used')}</th><th scope="col">{t('pcs.col.actions')}</th>
          </tr></thead>
          <tbody>
            {rows.map((g) => (
              <tr key={g.id}>
                <th scope="row"><bdi className="erp-code">{g.code}</bdi></th>
                <td><bdi>{g.vendorName}</bdi></td>
                <td>{g.areas.join(', ')}</td>
                <td><bdi>{g.reason}</bdi></td>
                <td><StatusChip status={CHIP[g.status]} label={t(`pcs.status.${g.status}` as MessageKey)} /></td>
                <td>{when(g.revokedAt ?? g.expiresAt, '')}</td>
                <td>{when(g.lastUsedAt, t('pcs.never'))}</td>
                <td>
                  <span className="erp-row erp-wrap">
                    {mine(g) && g.status === 'approved' && can('platform.support.request') && (
                      <Button variant="primary" aria-label={t('pcs.open.for', { code: g.code })} isPending={open.isPending} onPress={() => open.mutate(g)}>{t('pcs.open')}</Button>
                    )}
                    {mine(g) && (g.status === 'requested' || g.status === 'approved') && can('platform.support.request') && (
                      <Button variant="quiet" aria-label={t('pcs.withdraw.for', { code: g.code })} onPress={() => withdraw.mutate(g)}>{t('pcs.withdraw')}</Button>
                    )}
                  </span>
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      )}
      {asking && <AskDialog onClose={() => setAsking(false)} />}
    </div>
  );
}

function AskDialog({ onClose }: { onClose: () => void }) {
  const { t } = useText();
  const toast = useToast();
  const problem = useProblem();
  const client = useQueryClient();
  const [customer, setCustomer] = useState('');
  const [environment, setEnvironment] = useState('production');
  const [areas, setAreas] = useState<string[]>(['configuration']);
  const [reason, setReason] = useState('');
  const [minutes, setMinutes] = useState('60');
  const ask = useMutation({
    mutationFn: () => supportApi.request(customer.trim(), { environment, areas, reason: reason.trim(), durationMinutes: Number.parseInt(minutes, 10) || 0 }),
    onSuccess: () => { toast.success(t('pcs.form.sent')); void client.invalidateQueries({ queryKey: KEY }); onClose(); },
  });
  const ready = customer.trim() !== '' && areas.length > 0 && reason.trim() !== '' && /^\d+$/.test(minutes) && Number.parseInt(minutes, 10) >= 15;
  return (
    <Dialog title={t('pcs.form.title')} isOpen onOpenChange={(o) => { if (!o) onClose(); }}
      actions={(close) => (<>
        <Button variant="secondary" onPress={close}>{t('pcc.cancel')}</Button>
        <Button variant="primary" isDisabled={!ready} isPending={ask.isPending} onPress={() => ask.mutate()}>{t('pcs.form.submit')}</Button>
      </>)}>
      <div className="erp-stack">
        {ask.isError && <Banner tone="danger">{problem(ask.error)}</Banner>}
        <TextField label={t('pcs.form.customer')} value={customer} onChange={setCustomer} isRequired isCode />
        <SelectField label={t('pcs.form.environment')} value={environment} onChange={setEnvironment}
          options={['production', 'uat', 'sandbox'].map((id) => ({ id, label: t(`pce.kind.${id}` as MessageKey) }))} />
        <fieldset className="erp-stack">
          <legend>{t('pcs.form.areas')}</legend>
          {AREAS.map((a) => (
            <CheckboxField key={a} label={t(`pcs.form.area.${a}` as MessageKey)} isSelected={areas.includes(a)}
              onChange={(on) => setAreas((now) => (on ? [...now, a] : now.filter((x) => x !== a)))} />
          ))}
        </fieldset>
        <TextAreaField label={t('pcs.form.reason')} value={reason} onChange={setReason} maxLength={500} isRequired />
        <TextField label={t('pcs.form.minutes')} value={minutes} onChange={(v) => setMinutes(v.trim())} inputMode="numeric" isRequired help={t('pcs.form.minutes.help')} />
      </div>
    </Dialog>
  );
}
