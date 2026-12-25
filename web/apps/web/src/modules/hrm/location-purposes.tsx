// The purpose register of location data (slice S1.64c Build items 17 and 19; FR-HRM-PRV-08, -09, GHR-11; R-977): each kind of location data with why it is kept, the
// legal basis (written by the customer's counsel: the product never ships one), how long it is kept, who may see it, when it is next reviewed and its status; the
// suggested draft rows the product offers; the sub-processors the customer listed; and the data protection impact assessment filled from the register as a PDF in
// English or Urdu. The server checks every change (a reviewed row needs its legal basis).
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { parseDate, type CalendarDate } from '@internationalized/date';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, DateField, Dialog, EmptyState, ErrorPanel, PageHeader, ScrollRegion, SelectField, Skeleton, StatusChip, TextAreaField, TextField, useToast, type Status } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { locationApi, type PurposeRow, type PurposeStatus } from '../../api/location';
import { useShell } from '../../shell/context';
import { useCompanyChoice } from './live-parts';
import { LOCATION_KEY, useLocationFormat, useLocationRefusal } from './location-parts';

const STATUS_CHIP: Record<PurposeStatus, Status> = { to_review: 'pending', reviewed: 'approved', retired: 'inactive' };
const STATUSES: PurposeStatus[] = ['to_review', 'reviewed', 'retired'];

export default function LocationPurposesScreen() {
  const { t } = useText();
  const { can, writable } = useShell();
  const f = useLocationFormat();
  const toast = useToast();
  const refusal = useLocationRefusal();
  const client = useQueryClient();
  useDocumentTitle(t('loc.purposes.title'));
  const allowed = can('hrm.location_purposes.read');
  const register = useQuery({ queryKey: [...LOCATION_KEY, 'purposes'], queryFn: ({ signal }) => locationApi.register(signal), enabled: allowed });
  const [editing, setEditing] = useState<PurposeRow | null>(null);
  const suggest = useMutation({
    mutationFn: () => locationApi.addSuggested(),
    onSuccess: async (a) => { toast.success(t('loc.purposes.added', { count: a.added })); await client.invalidateQueries({ queryKey: [...LOCATION_KEY, 'purposes'] }); },
    onError: (e) => toast.error(refusal(e)),
  });
  if (!allowed) return <div className="erp-page"><PageHeader title={t('loc.purposes.title')} /><EmptyState title={t('loc.purposes.denied')} /></div>;
  const data = register.data;
  const caption = t('loc.purposes.caption');
  return (
    <div className="erp-page">
      <PageHeader title={t('loc.purposes.title')} description={t('loc.purposes.description')}
        actions={data?.canManage && data.missingSuggestions > 0
          ? <Button variant="primary" isDisabled={!writable} isPending={suggest.isPending} onPress={() => suggest.mutate()}>{t('loc.purposes.suggest', { count: data.missingSuggestions })}</Button>
          : undefined} />
      <div className="erp-stack">
        <Banner tone="info" title={t('loc.purposes.counsel')}>{t('loc.purposes.counsel.body')}</Banner>
        {register.isPending && <Skeleton lines={5} />}
        {register.isError && <ErrorPanel title={t('loc.purposes.loadError')} message={refusal(register.error)} />}
        {data && (data.items.length === 0
          ? <EmptyState title={t('loc.purposes.empty')}>{data.canManage ? t('loc.purposes.empty.manage') : t('loc.purposes.empty.body')}</EmptyState>
          : (
            <ScrollRegion className="erp-loc-scroll" label={caption}>
              <table className="erp-table erp-loc-table">
                <caption>{caption}</caption>
                <thead><tr>
                  <th scope="col">{t('loc.purposes.col.category')}</th><th scope="col">{t('loc.purposes.col.purpose')}</th><th scope="col">{t('loc.purposes.col.basis')}</th>
                  <th scope="col">{t('loc.purposes.col.retention')}</th><th scope="col">{t('loc.purposes.col.roles')}</th><th scope="col">{t('loc.purposes.col.review')}</th>
                  <th scope="col">{t('loc.purposes.col.status')}</th>{data.canManage && <th scope="col">{t('loc.col.actions')}</th>}
                </tr></thead>
                <tbody>{data.items.map((row) => (
                  <tr key={row.id}>
                    <th scope="row" data-customer-data><bdi>{row.dataCategory}</bdi><div className="erp-small erp-muted"><bdi>{row.code}</bdi></div></th>
                    <td><bdi>{row.purpose}</bdi></td>
                    <td>{row.legalBasis ? <bdi>{row.legalBasis}</bdi> : <span className="erp-muted">{t('loc.purposes.basis.missing')}</span>}</td>
                    <td>{row.retentionMonths !== null ? t('loc.purposes.months', { count: row.retentionMonths }) : ''}</td>
                    <td><bdi>{row.accessRoles.join(', ')}</bdi></td>
                    <td>{row.reviewDate ? f.day(row.reviewDate) : ''}</td>
                    <td><StatusChip status={STATUS_CHIP[row.status] ?? 'draft'} label={t(`loc.purposes.status.${row.status}` as MessageKey)} /></td>
                    {data.canManage && <td><Button variant="quiet" isDisabled={!writable} onPress={() => setEditing(row)}>{t('loc.purposes.edit', { name: row.code })}</Button></td>}
                  </tr>))}</tbody>
              </table>
            </ScrollRegion>
          ))}
        {data && <SubProcessors names={data.subProcessors} />}
        <Dpia />
      </div>
      {editing && <EditDialog row={editing} onClose={() => setEditing(null)} />}
    </div>
  );
}

function SubProcessors({ names }: { names: string[] }) {
  const { t } = useText();
  return (
    <section className="erp-stack" aria-labelledby="loc-subprocessors">
      <h2 id="loc-subprocessors">{t('loc.purposes.sub')}</h2>
      {names.length === 0 ? <p className="erp-muted">{t('loc.purposes.sub.none')}</p> : <ul className="erp-loc-list">{names.map((n) => <li key={n} data-customer-data><bdi>{n}</bdi></li>)}</ul>}
      <p className="erp-small erp-muted">{t('loc.purposes.sub.help')}</p>
    </section>
  );
}

function Dpia() {
  const { t } = useText();
  const f = useLocationFormat();
  const refusal = useLocationRefusal();
  const { company, setCompany, options } = useCompanyChoice();
  const [language, setLanguage] = useState<'en' | 'ur'>(f.lang);
  const download = useMutation({ mutationFn: () => locationApi.dpia(company, language) });
  return (
    <section className="erp-stack" aria-labelledby="loc-dpia">
      <h2 id="loc-dpia">{t('loc.purposes.dpia')}</h2>
      <p>{t('loc.purposes.dpia.help')}</p>
      <div className="erp-row erp-loc-controls">
        {options.length > 1 && <SelectField label={t('loc.company')} options={options} value={company} onChange={setCompany} />}
        <SelectField label={t('loc.purposes.dpia.language')} value={language} onChange={(v) => setLanguage(v === 'ur' ? 'ur' : 'en')}
          options={[{ id: 'en', label: t('loc.language.en') }, { id: 'ur', label: t('loc.language.ur') }]} />
        <Button variant="secondary" isDisabled={!company} isPending={download.isPending} onPress={() => download.mutate()}>{t('loc.purposes.dpia.download')}</Button>
      </div>
      {download.isError && <Banner tone="danger" title={refusal(download.error)}>{null}</Banner>}
    </section>
  );
}

function EditDialog({ row, onClose }: { row: PurposeRow; onClose: () => void }) {
  const { t } = useText();
  const toast = useToast();
  const refusal = useLocationRefusal();
  const client = useQueryClient();
  const [category, setCategory] = useState(row.dataCategory);
  const [purpose, setPurpose] = useState(row.purpose);
  const [basis, setBasis] = useState(row.legalBasis ?? '');
  const [retention, setRetention] = useState(row.retentionMonths === null ? '' : String(row.retentionMonths));
  const [roles, setRoles] = useState(row.accessRoles.join(', '));
  const [review, setReview] = useState<CalendarDate | null>(row.reviewDate ? parseDate(row.reviewDate) : null);
  const [note, setNote] = useState(row.note ?? '');
  const [status, setStatus] = useState<PurposeStatus>(row.status);
  const months = retention.trim() === '' ? null : /^\d{1,4}$/.test(retention.trim()) ? Number(retention.trim()) : NaN;
  const save = useMutation({
    mutationFn: () => locationApi.updatePurpose(row.id, {
      dataCategory: category.trim(), purpose: purpose.trim(), legalBasis: basis.trim() || null, retentionMonths: months, note: note.trim() || null, status,
      accessRoles: roles.split(',').map((r) => r.trim()).filter((r) => r !== ''), reviewDate: review?.toString() ?? null, rowVersion: row.rowVersion,
    }),
    onSuccess: async () => { toast.success(t('loc.saved')); await client.invalidateQueries({ queryKey: [...LOCATION_KEY, 'purposes'] }); onClose(); },
  });
  const fieldError = (field: string) => {
    const key = save.error instanceof ApiProblem ? save.error.fieldErrors[field]?.[0] : undefined;
    return key ? refusal(new ApiProblem(400, key, [], {}, null)) : null;
  };
  const general = save.isError && !(save.error instanceof ApiProblem && Object.keys(save.error.fieldErrors).length > 0) ? refusal(save.error) : null;
  return (
    <Dialog title={t('loc.purposes.edit.title', { name: row.code })} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => (<>
        <Button variant="quiet" onPress={close}>{t('loc.cancel')}</Button>
        <Button variant="primary" isPending={save.isPending} isDisabled={Number.isNaN(months) || category.trim() === '' || purpose.trim() === ''} onPress={() => save.mutate()}>{t('loc.save')}</Button>
      </>)}>
      {general && <Banner tone="danger" title={general}>{null}</Banner>}
      <TextField label={t('loc.purposes.col.category')} isRequired value={category} onChange={setCategory} maxLength={1000} error={fieldError('dataCategory')} />
      <TextAreaField label={t('loc.purposes.col.purpose')} isRequired value={purpose} onChange={setPurpose} maxLength={1000} error={fieldError('purpose')} />
      <TextAreaField label={t('loc.purposes.col.basis')} help={t('loc.purposes.basis.help')} value={basis} onChange={setBasis} maxLength={1000} error={fieldError('legalBasis')} />
      <TextField label={t('loc.purposes.col.retention')} help={t('loc.purposes.retention.help')} value={retention} onChange={setRetention} inputMode="numeric" isCode maxLength={4}
        error={Number.isNaN(months) ? t('loc.error.retentionInvalid') : fieldError('retentionMonths')} />
      <TextField label={t('loc.purposes.col.roles')} help={t('loc.purposes.roles.help')} value={roles} onChange={setRoles} maxLength={1000} error={fieldError('accessRoles')} />
      <DateField label={t('loc.purposes.col.review')} value={review} onChange={(v) => setReview(v ? parseDate(v.toString()) : null)} />
      <TextAreaField label={t('loc.purposes.note')} value={note} onChange={setNote} maxLength={1000} error={fieldError('note')} />
      <SelectField label={t('loc.purposes.col.status')} value={status} onChange={(v) => setStatus(v as PurposeStatus)} error={fieldError('status')}
        options={STATUSES.map((s) => ({ id: s, label: t(`loc.purposes.status.${s}` as MessageKey) }))} />
    </Dialog>
  );
}
