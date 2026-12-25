// The customer list of the vendor console (slice S1.17b Build item 6; FR-ADM-PLT-01): every customer with its state, licence and health, filters, sorting,
// the person's saved views and a CSV export (recorded in the platform audit). Only what the control plane knows is shown; never a customer's business data.
import { useEffect, useState } from 'react';
import { Link as RouterLink, useNavigate } from 'react-router';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Download, Plus } from 'lucide-react';
import { Banner, Button, CheckboxField, Dialog, EmptyState, ErrorPanel, PageHeader, ScrollRegion, SelectField, Skeleton, StatusChip, TextField, useToast, type Status } from '@erp/ui';
import { formatDateTime, formatDecimal, formatInteger, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { customersApi, downloadCustomersCsv, ConsoleProblem, type CustomerFilters, type CustomerRow } from './api';
import { useConsoleSession } from './ConsoleApp';
import { cleanFilters, EDITIONS, HEALTHS, LICENCE_STATES, sameFilters, SORTS, sizeOf, STATUSES } from './customers-model';
import { useProblem } from './sign-in';
import './customers-messages';
import '../modules/admin/users.css';

const PAGE = 50;
const HEALTH_CHIP: Record<string, Status> = { healthy: 'approved', attention: 'pending', critical: 'rejected' };
const STATUS_CHIP: Record<string, Status> = { active: 'active', suspended: 'blocked', provisioning: 'pending', offboarding: 'inactive', deleted: 'inactive' };
const LICENCE_CHIP: Record<string, Status> = { active: 'active', warning: 'pending', grace: 'pending', read_only: 'blocked', locked: 'rejected', none: 'inactive' };

export default function CustomersPage() {
  const { t } = useText();
  const { can } = useConsoleSession();
  const { locale, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const toast = useToast();
  const navigate = useNavigate();
  const problem = useProblem();
  const client = useQueryClient();
  useEffect(() => { document.title = `${t('pcc.customers.title')} – ${t('pc.product')}`; }, [t]);
  const [draft, setDraft] = useState<CustomerFilters>({});
  const [applied, setApplied] = useState<CustomerFilters>({});
  const [limit, setLimit] = useState(PAGE);
  const [saving, setSaving] = useState(false);
  const list = useQuery({ queryKey: ['platform', 'customers', applied, limit], queryFn: ({ signal }) => customersApi.list(cleanFilters(applied), { limit, offset: 0 }, signal), placeholderData: (previous) => previous });
  const views = useQuery({ queryKey: ['platform', 'customer-views'], queryFn: ({ signal }) => customersApi.views(signal) });
  const exporting = useMutation({ mutationFn: () => downloadCustomersCsv(cleanFilters(applied)), onError: (e: unknown) => toast.error(problem(e)) });
  const remove = useMutation({
    mutationFn: (id: string) => customersApi.deleteView(id),
    onSuccess: () => { void client.invalidateQueries({ queryKey: ['platform', 'customer-views'] }); toast.success(t('pcc.views.deleted')); },
    onError: (e: unknown) => toast.error(problem(e)),
  });
  const any = { id: 'any', label: t('pcc.filter.any') };
  const set = (key: keyof CustomerFilters, value: string | boolean) => setDraft({ ...draft, [key]: value });
  const currentView = views.data?.find((v) => sameFilters(v.filters, draft));
  const apply = (filters: CustomerFilters) => { setDraft(filters); setApplied(filters); setLimit(PAGE); };
  const rows = list.data?.rows ?? [];
  const failure = list.error instanceof ConsoleProblem ? list.error : null;
  const options = (values: readonly string[], key: string) => [any, ...values.map((v) => ({ id: v, label: t(`pcc.${key}.${v}` as MessageKey) }))];
  const sortOptions = SORTS.map((s) => ({ id: s, label: t(`pcc.sort.${s}` as MessageKey) }));
  const bytes = (value: number | null) => {
    const size = sizeOf(value);
    return size ? `${formatDecimal(String(size.value), numbers)} ${size.unit}` : '';
  };
  return (
    <div className="erp-page erp-stack">
      <PageHeader title={t('pcc.customers.title')} description={t('pcc.customers.description')}
        actions={<>
          <Button variant="secondary" icon={<Download size={18} aria-hidden="true" />} isPending={exporting.isPending} onPress={() => exporting.mutate()}>{t('pcc.customers.export')}</Button>
          {can('platform.tenants.provision') && <Button variant="primary" icon={<Plus size={18} aria-hidden="true" />} onPress={() => { void navigate('/customers/new'); }}>{t('pcc.customers.new')}</Button>}
        </>} />
      <form className="erp-console-filters" onSubmit={(e) => { e.preventDefault(); apply(draft); }}>
        <TextField label={t('pcc.filter.search')} type="search" value={draft.q ?? ''} onChange={(v) => set('q', v)} maxLength={80} />
        <SelectField label={t('pcc.filter.status')} value={draft.status ?? 'any'} onChange={(v) => set('status', v)} options={options(STATUSES, 'status')} />
        <SelectField label={t('pcc.filter.edition')} value={draft.edition ?? 'any'} onChange={(v) => set('edition', v)} options={options(EDITIONS, 'edition')} />
        <SelectField label={t('pcc.filter.licence')} value={draft.licence ?? 'any'} onChange={(v) => set('licence', v)} options={options(LICENCE_STATES, 'licence')} />
        <SelectField label={t('pcc.filter.health')} value={draft.health ?? 'any'} onChange={(v) => set('health', v)} options={options(HEALTHS, 'health')} />
        <TextField label={t('pcc.filter.module')} value={draft.module ?? ''} onChange={(v) => set('module', v)} maxLength={40} isCode />
        <TextField label={t('pcc.filter.cluster')} value={draft.cluster ?? ''} onChange={(v) => set('cluster', v)} maxLength={40} isCode />
        <TextField label={t('pcc.filter.region')} value={draft.region ?? ''} onChange={(v) => set('region', v)} maxLength={40} isCode />
        <SelectField label={t('pcc.filter.sort')} value={draft.sort ?? 'code'} onChange={(v) => set('sort', v)} options={sortOptions} />
        <CheckboxField label={t('pcc.filter.descending')} isSelected={draft.desc === true} onChange={(v) => set('desc', v)} />
        <div className="erp-console-filter-actions">
          <Button type="submit" variant="primary">{t('pcc.filter.apply')}</Button>
          <Button variant="quiet" onPress={() => apply({})}>{t('pcc.filter.clear')}</Button>
        </div>
      </form>
      <div className="erp-console-filters">
        <SelectField label={t('pcc.views.label')} placeholder={t('pcc.views.none')} value={currentView?.id ?? null} onChange={(id) => { const view = views.data?.find((v) => v.id === id); if (view) apply(view.filters); }}
          options={(views.data ?? []).map((v) => ({ id: v.id, label: v.name }))} />
        <Button variant="secondary" onPress={() => setSaving(true)}>{t('pcc.views.save')}</Button>
        {currentView && <Button variant="quiet" isPending={remove.isPending} onPress={() => remove.mutate(currentView.id)}>{t('pcc.views.delete')}</Button>}
      </div>
      {list.isPending ? <Skeleton lines={6} /> : list.isError && !list.data ? (
        <ErrorPanel message={failure?.status === 403 ? t('pcc.customers.denied') : t('pcc.customers.loadError')} action={<Button variant="primary" onPress={() => { void list.refetch(); }}>{t('pcc.retry')}</Button>} />
      ) : rows.length === 0 ? <EmptyState title={t('pcc.customers.empty')} /> : (
        <>
          <p className="erp-muted" role="status">{t('pcc.customers.count', { shown: formatInteger(rows.length, numbers), total: formatInteger(list.data?.total ?? 0, numbers) })}</p>
          <ScrollRegion label={t('pcc.customers.region')}>
            <table className="erp-table erp-table-stack">
              <caption className="erp-visually-hidden">{t('pcc.customers.title')}</caption>
              <thead><tr>
                <th scope="col">{t('pcc.col.name')}</th><th scope="col">{t('pcc.col.status')}</th><th scope="col">{t('pcc.col.region')}</th><th scope="col">{t('pcc.col.cluster')}</th>
                <th scope="col">{t('pcc.col.edition')}</th><th scope="col">{t('pcc.col.modules')}</th><th scope="col">{t('pcc.col.users')}</th><th scope="col">{t('pcc.col.storage')}</th>
                <th scope="col">{t('pcc.col.licence')}</th><th scope="col">{t('pcc.col.version')}</th><th scope="col">{t('pcc.col.activity')}</th><th scope="col">{t('pcc.col.health')}</th>
              </tr></thead>
              <tbody>
                {rows.map((r: CustomerRow) => (
                  <tr key={r.code}>
                    <th scope="row"><RouterLink to={`/customers/${r.code}`}><bdi>{r.name}</bdi></RouterLink> <bdi className="erp-code erp-muted">{r.code}</bdi>{r.legalHold && <> <StatusChip status="blocked" label={t('pcc.legalHold')} /></>}</th>
                    <td><StatusChip status={STATUS_CHIP[r.status] ?? 'info'} label={t(`pcc.status.${r.status}` as MessageKey)} /></td>
                    <td><bdi className="erp-code">{r.region}</bdi></td>
                    <td><bdi className="erp-code">{r.cluster}</bdi></td>
                    <td>{r.edition ? t(`pcc.edition.${r.edition}` as MessageKey) : ''}</td>
                    <td><bdi className="erp-code">{r.modules.filter((m) => m !== 'kernel').join(', ')}</bdi></td>
                    <td>{r.users === null ? '' : formatInteger(r.users, numbers)}</td>
                    <td><bdi>{bytes(r.storageBytes)}</bdi></td>
                    <td><StatusChip status={LICENCE_CHIP[r.licenceState] ?? 'info'} label={t(`pcc.licence.${r.licenceState}` as MessageKey)} /></td>
                    <td><bdi className="erp-code">{r.version ?? ''}</bdi></td>
                    <td>{r.lastActivity ? formatDateTime(r.lastActivity, lang, 'UTC', numbers) : t('pcc.never')}</td>
                    <td><StatusChip status={HEALTH_CHIP[r.health] ?? 'info'} label={t(`pcc.health.${r.health}` as MessageKey)} /></td>
                  </tr>
                ))}
              </tbody>
            </table>
          </ScrollRegion>
          {list.data && rows.length < list.data.total && <Button variant="secondary" isPending={list.isFetching} onPress={() => setLimit(limit + PAGE)}>{t('pcc.customers.more')}</Button>}
        </>
      )}
      {saving && <SaveViewDialog filters={cleanFilters(draft)} onClose={() => setSaving(false)} onSaved={() => { setSaving(false); void client.invalidateQueries({ queryKey: ['platform', 'customer-views'] }); toast.success(t('pcc.views.saved')); }} />}
    </div>
  );
}

function SaveViewDialog({ filters, onClose, onSaved }: { filters: CustomerFilters; onClose: () => void; onSaved: () => void }) {
  const { t } = useText();
  const problem = useProblem();
  const [name, setName] = useState('');
  const save = useMutation({ mutationFn: () => customersApi.saveView(name, filters), onSuccess: onSaved });
  return (
    <Dialog title={t('pcc.views.save')} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => (<>
        <Button variant="secondary" onPress={close}>{t('pcc.cancel')}</Button>
        <Button variant="primary" isPending={save.isPending} isDisabled={!name.trim()} onPress={() => save.mutate()}>{t('pcc.save')}</Button>
      </>)}>
      <div className="erp-stack">
        {save.isError && <Banner tone="danger">{problem(save.error)}</Banner>}
        <TextField label={t('pcc.views.name')} value={name} onChange={setName} maxLength={80} isRequired />
      </div>
    </Dialog>
  );
}
