// Field duty assignments of attendance mode D (slice S1.96, FR-HRM-ATT-39; `/time/field-duty`): who is on field duty, at which approved sites and for which days; assign and
// cancel. A free area on a map is not offered here (R-2925). Nobody gives themselves a field duty and the server says so in its own words.
import { useState } from 'react';
import { parseDate } from '@internationalized/date';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, CheckboxField, Dialog, EmptyState, ErrorPanel, PageHeader, ScrollRegion, SelectField, Skeleton, StatusChip, TextAreaField, useToast, type Option } from '@erp/ui';
import { formatDate, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem, requestJson } from '../../api/client';
import { employeesApi } from '../../api/employees';
import type { PlaceName } from '../../api/attendance-requests';
import { companyName, useShell } from '../../shell/context';
import { EmployeePicker, IsoDateField, nameOf, personName } from '../hr/employee-pickers';
import './tasks-messages';

interface Duty { id: string; employmentId: string; validFrom: string; validTo: string | null; siteIds: string[]; hasArea: boolean; note: string | null; status: string; cancelReason: string | null; dutyRequestId: string | null; rowVersion: number }
const BASE = '/api/hrm/field-duty-assignments';

function useRefusal() {
  const { t, server } = useText();
  return (e: unknown) => (e instanceof ApiProblem ? server(Object.values(e.fieldErrors)[0]?.[0] ?? e.key) ?? t('tf.duty.error') : t('tf.duty.error'));
}

function useSiteLabel() {
  const { locale } = useLocaleSettings();
  return (s: PlaceName) => nameOf(s.name, locale === 'ur' ? 'ur' : 'en', s.code);
}

/** The server's end is the first day after the duty; people read and type the last day of it. */
const dayFrom = (iso: string, days: number) => parseDate(iso).add({ days }).toString();

export default function FieldDutyScreen() {
  const { t } = useText();
  const { me, can, writable, activeCompany } = useShell();
  const { locale } = useLocaleSettings();
  useDocumentTitle(t('tf.duty.title'));
  const companies = me.companies.filter((c) => can('hrm.field_duty_assignments.read', c.id));
  const [chosen, setChosen] = useState<string | null>(null);
  const company = chosen ?? companies.find((c) => c.id === activeCompany?.id)?.id ?? companies[0]?.id ?? '';
  const [adding, setAdding] = useState(false);
  if (company === '') return <div className="erp-page"><PageHeader title={t('tf.duty.title')} /><EmptyState title={t('tf.duty.denied')} /></div>;
  const manage = can('hrm.field_duty_assignments.manage', company);
  return (
    <div className="erp-page">
      <PageHeader title={t('tf.duty.title')} description={t('tf.duty.description')}
        actions={manage ? <Button variant="primary" isDisabled={!writable} onPress={() => setAdding(true)}>{t('tf.duty.new')}</Button> : undefined} />
      <div className="erp-stack">
        {companies.length > 1 && <SelectField label={t('tf.duty.company')} options={companies.map((c) => ({ id: c.id, label: companyName(c, locale) }))} value={company} onChange={setChosen} />}
        <Assignments key={company} company={company} manage={manage && writable} />
      </div>
      {adding && <NewDuty company={company} onClose={() => setAdding(false)} />}
    </div>
  );
}

function Assignments({ company, manage }: { company: string; manage: boolean }) {
  const { t } = useText();
  const { can } = useShell();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const refusal = useRefusal();
  const [cancelling, setCancelling] = useState<Duty | null>(null);
  const list = useQuery({ queryKey: ['hrm', 'field-duty', company], queryFn: ({ signal }) => requestJson<{ items: Duty[]; sites: PlaceName[] }>('GET', `${BASE}?companyId=${company}`, { signal }) });
  const ids = [...new Set((list.data?.items ?? []).map((d) => d.employmentId))].sort();
  const people = useQuery({ queryKey: ['hrm', 'field-duty', 'people', ids], enabled: ids.length > 0 && can('hrm.employments.read'), gcTime: 0, queryFn: async ({ signal }) => (await employeesApi.byIds(ids, signal)).items });
  const label = useSiteLabel();
  const who = (id: string) => { const p = people.data?.find((x) => x.id === id); return p ? `${personName(p) || p.employeeNo} · ${p.employeeNo}` : t('tf.duty.someone'); };
  const day = (v: string) => formatDate(v, locale === 'ur' ? 'ur' : 'en', timeZone, numbers);
  if (list.isPending) return <Skeleton lines={4} />;
  if (list.isError) return <ErrorPanel message={list.error instanceof ApiProblem && list.error.status === 403 ? t('tf.duty.denied') : refusal(list.error)} />;
  if (list.data.items.length === 0) return <EmptyState title={t('tf.duty.empty')} />;
  const caption = t('tf.duty.title');
  const names = new Map(list.data.sites.map((s) => [s.id, label(s)]));
  return (
    <>
      <ScrollRegion label={caption}>
        <table className="erp-table">
          <caption className="erp-visually-hidden">{caption}</caption>
          <thead><tr>
            <th scope="col">{t('tf.duty.person')}</th><th scope="col">{t('tf.duty.from')}</th><th scope="col">{t('tf.duty.to')}</th><th scope="col">{t('tf.duty.places')}</th>
            <th scope="col">{t('tf.duty.note')}</th><th scope="col">{t('tf.duty.status')}</th><th scope="col"><span className="erp-visually-hidden">{t('tf.duty.actions')}</span></th>
          </tr></thead>
          <tbody>{list.data.items.map((d) => (
            <tr key={d.id}>
              <th scope="row"><bdi>{who(d.employmentId)}</bdi></th><td>{day(d.validFrom)}</td><td>{d.validTo ? day(dayFrom(d.validTo, -1)) : t('tf.duty.open')}</td>
              <td><bdi>{[...d.siteIds.map((id) => names.get(id)).filter(Boolean), ...(d.hasArea ? [t('tf.duty.area')] : [])].join(', ')}</bdi></td>
              <td dir="auto">{d.note ?? ''}{d.cancelReason ? ` · ${d.cancelReason}` : ''}</td>
              <td><StatusChip status={d.status === 'active' ? 'approved' : 'inactive'} label={t(`tf.duty.state.${d.status}` as MessageKey)} /></td>
              <td>{manage && d.status === 'active' && <Button variant="quiet" aria-label={t('tf.duty.cancelNamed', { name: who(d.employmentId) })} onPress={() => setCancelling(d)}>{t('tf.duty.cancel')}</Button>}</td>
            </tr>))}</tbody>
        </table>
      </ScrollRegion>
      {cancelling && <CancelDuty duty={cancelling} onClose={() => setCancelling(null)} />}
    </>
  );
}

function CancelDuty({ duty, onClose }: { duty: Duty; onClose: () => void }) {
  const { t } = useText();
  const toast = useToast();
  const refusal = useRefusal();
  const client = useQueryClient();
  const [reason, setReason] = useState('');
  const cancel = useMutation({
    mutationFn: () => requestJson<unknown>('POST', `${BASE}/${duty.id}/cancel`, { body: { reason: reason.trim(), rowVersion: duty.rowVersion } }),
    onSuccess: async () => { toast.success(t('tf.duty.cancelled')); await client.invalidateQueries({ queryKey: ['hrm', 'field-duty'] }); onClose(); },
  });
  return (
    <Dialog title={t('tf.duty.cancel')} isOpen onOpenChange={(o) => { if (!o) onClose(); }}
      actions={() => <Button variant="danger" isPending={cancel.isPending} isDisabled={!reason.trim()} onPress={() => cancel.mutate()}>{t('tf.duty.cancel')}</Button>}>
      {cancel.isError && <Banner tone="danger">{refusal(cancel.error)}</Banner>}
      <TextAreaField label={t('tf.duty.reason')} isRequired value={reason} onChange={setReason} maxLength={2000} />
    </Dialog>
  );
}

function NewDuty({ company, onClose }: { company: string; onClose: () => void }) {
  const { t } = useText();
  const toast = useToast();
  const refusal = useRefusal();
  const client = useQueryClient();
  const label = useSiteLabel();
  const sites = useQuery({ queryKey: ['hrm', 'field-duty', 'sites', company], retry: false, queryFn: ({ signal }) => requestJson<{ sites: PlaceName[] }>('GET', `${BASE}/sites?companyId=${company}`, { signal }) });
  const [person, setPerson] = useState<Option | null>(null);
  const [from, setFrom] = useState('');
  const [to, setTo] = useState('');
  const [chosen, setChosen] = useState<string[]>([]);
  const [note, setNote] = useState('');
  const save = useMutation({
    mutationFn: () => requestJson<unknown>('POST', BASE, { body: { employmentId: person?.id, validFrom: from, validTo: to ? dayFrom(to, 1) : null, siteIds: chosen, note: note.trim() || null } }),
    onSuccess: async () => { toast.success(t('tf.duty.added')); await client.invalidateQueries({ queryKey: ['hrm', 'field-duty'] }); onClose(); },
  });
  const active = sites.data?.sites ?? [];
  return (
    <Dialog title={t('tf.duty.new')} isOpen onOpenChange={(o) => { if (!o) onClose(); }} drawer
      actions={(close) => (<><Button variant="quiet" onPress={close}>{t('common.cancel')}</Button>
        <Button variant="primary" isPending={save.isPending} isDisabled={!person || !from || chosen.length === 0} onPress={() => save.mutate()}>{t('tf.duty.assign')}</Button></>)}>
      <div className="erp-stack">
        {save.isError && <Banner tone="danger">{refusal(save.error)}</Banner>}
        <EmployeePicker label={t('tf.duty.person')} mode="employment" companyId={company} value={person} onChange={setPerson} isRequired />
        <IsoDateField label={t('tf.duty.from')} value={from} onChange={setFrom} isRequired />
        <IsoDateField label={t('tf.duty.until')} value={to} onChange={setTo} />
        <fieldset className="erp-stack">
          <legend>{t('tf.duty.sites')}</legend>
          {active.length === 0 ? <p className="erp-muted">{sites.isError ? t('tf.duty.sitesDenied') : t('tf.duty.noSites')}</p>
            : active.map((s) => <CheckboxField key={s.id} label={label(s)} isSelected={chosen.includes(s.id)} onChange={(on) => setChosen(on ? [...chosen, s.id] : chosen.filter((x) => x !== s.id))} />)}
        </fieldset>
        <TextAreaField label={t('tf.duty.note')} value={note} onChange={setNote} maxLength={2000} />
      </div>
    </Dialog>
  );
}
