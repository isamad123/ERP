// Leave restrictions (slice S1.73b; FR-HRM-LVE-09): blackout periods and the most people of one team on leave on one day, for the people a rule names and the leave types named by code. Every date,
// number and reason is the customer's own entry. A request a restriction refuses is refused when it is made; ending a restriction lifts it at once. The server checks everything again.
import { useMemo, useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Plus } from 'lucide-react';
import { useDocumentTitle } from '@erp/engine';
import { parseDate, type CalendarDate } from '@internationalized/date';
import { Banner, Button, DateField, Dialog, EmptyState, ErrorPanel, NumberField, PageHeader, ScrollRegion, SelectField, Skeleton, StatusChip, TextField, useToast } from '@erp/ui';
import { useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { leaveRestrictionsApi, type RestrictionBody, type RestrictionRow } from '../../api/leave-restrictions';
import { nameOf } from '../../api/workflow';
import { useShell } from '../../shell/context';
import { useAnswerWords, useChange } from '../../app/answer';
import { isDenied, useCompanyChoice } from './live-parts';
import { parseTypes, ruleWithTypes, typesOf } from './checklists-model';
import './leave-restrictions-messages';

const KEY = ['hrm', 'leave-restrictions'] as const;

export default function LeaveRestrictionsScreen() {
  const { t, server } = useText();
  const { locale } = useLocaleSettings();
  const { can, writable } = useShell();
  const toast = useToast();
  const queryClient = useQueryClient();
  useDocumentTitle(t('lrs.title'));
  const { company, setCompany, options } = useCompanyChoice();
  const allowed = can('hrm.leave_restrictions.read');
  const [form, setForm] = useState<RestrictionRow | 'new' | null>(null);
  const [removing, setRemoving] = useState<RestrictionRow | null>(null);
  const reread = () => queryClient.invalidateQueries({ queryKey: KEY });
  const removal = useChange(useAnswerWords(t('lrs.error')), reread);
  const canDelete = writable && can('hrm.leave_restrictions.delete');
  const list = useQuery({ queryKey: [...KEY, company], queryFn: ({ signal }) => leaveRestrictionsApi.list(company, signal), enabled: allowed && !!company });
  const rows = useMemo(() => list.data ?? [], [list.data]);
  const toggle = useMutation({
    mutationFn: (r: RestrictionRow) => leaveRestrictionsApi.update(r.id, bodyOf(r, { isActive: !r.isActive })),
    onSuccess: async () => { toast.success(t('lrs.saved')); await queryClient.invalidateQueries({ queryKey: KEY }); },
    onError: (e) => toast.error(e instanceof ApiProblem ? server(e.key) ?? t('lrs.error') : t('lrs.error')),
  });
  if (!allowed) return <div className="erp-page"><PageHeader title={t('lrs.title')} /><EmptyState title={t('lrs.denied')} /></div>;
  const canWrite = writable && can('hrm.leave_restrictions.update');
  return (
    <div className="erp-page">
      <PageHeader title={t('lrs.title')} description={t('lrs.description')}
        actions={writable && can('hrm.leave_restrictions.create') && company ? <Button variant="primary" icon={<Plus size={18} aria-hidden="true" />} onPress={() => setForm('new')}>{t('lrs.new')}</Button> : undefined} />
      <div className="erp-stack">
        {options.length > 1 && <SelectField label={t('lrs.company')} options={options} value={company} onChange={setCompany} />}
        {list.isPending && list.fetchStatus !== 'idle' && <Skeleton lines={4} />}
        {list.isError && <ErrorPanel title={t('lrs.loadError')} message={isDenied(list.error) ? t('lrs.denied') : t('lrs.error')} />}
        {list.isSuccess && rows.length === 0 && <EmptyState title={t('lrs.empty')}>{t('lrs.empty.body')}</EmptyState>}
        {list.isSuccess && rows.length > 0 && (
          <ScrollRegion label={t('lrs.table')}>
            <table className="erp-table">
              <caption className="erp-visually-hidden">{t('lrs.table')}</caption>
              <thead><tr>
                <th scope="col">{t('lrs.col.code')}</th><th scope="col">{t('lrs.col.name')}</th><th scope="col">{t('lrs.col.kind')}</th><th scope="col">{t('lrs.col.dates')}</th>
                <th scope="col">{t('lrs.col.types')}</th><th scope="col">{t('lrs.col.max')}</th><th scope="col">{t('lrs.col.status')}</th><th scope="col"><span className="erp-visually-hidden">{t('lrs.col.actions')}</span></th>
              </tr></thead>
              <tbody>
                {rows.map((r) => (
                  <tr key={r.id}>
                    <th scope="row"><span className="erp-code"><bdi>{r.code}</bdi></span></th>
                    <td>{nameOf(r.nameI18n, locale) || r.code}</td>
                    <td>{t(`lrs.kind.${r.kind}` as MessageKey)}</td>
                    <td><bdi>{r.fromDate}</bdi> – <bdi>{r.toDate}</bdi></td>
                    <td>{(r.leaveTypes ?? []).length === 0 ? t('lrs.allTypes') : <bdi>{(r.leaveTypes ?? []).join(', ')}</bdi>}</td>
                    <td>{r.maxPeople ?? ''}</td>
                    <td><StatusChip status={r.isActive ? 'active' : 'inactive'} label={t(r.isActive ? 'lrs.active' : 'lrs.ended')} /></td>
                    <td>
                      {canWrite && (
                        <>
                          <Button variant="secondary" aria-label={t('lrs.edit.aria', { code: r.code })} onPress={() => setForm(r)}>{t('lrs.edit')}</Button>
                          <Button variant="quiet" isPending={toggle.isPending} aria-label={t('lrs.toggle.aria', { code: r.code })} onPress={() => toggle.mutate(r)}>{t(r.isActive ? 'lrs.end' : 'lrs.restore')}</Button>
                        </>
                      )}
                      {canDelete && <Button variant="quiet" aria-label={t('lrs.delete.aria', { code: r.code })} onPress={() => { removal.clear(); setRemoving(r); }}>{t('lrs.delete')}</Button>}
                    </td>
                  </tr>
                ))}
              </tbody>
            </table>
          </ScrollRegion>
        )}
      </div>
      {removing && (
        <Dialog title={t('lrs.delete.aria', { code: removing.code })} role="alertdialog" isOpen onOpenChange={(open) => { if (!open && !removal.busy) setRemoving(null); }}
          actions={() => <><Button variant="secondary" isDisabled={removal.busy} onPress={() => setRemoving(null)}>{t('lrs.cancel')}</Button><Button variant="danger" isPending={removal.busy} onPress={() => {
            // The version as it was read last: after somebody else's change the list has been read again (R-3086).
            const row = rows.find((r) => r.id === removing.id) ?? removing;
            void removal.run(() => leaveRestrictionsApi.remove(row.id, row.rowVersion), async () => { toast.success(t('lrs.deleted')); setRemoving(null); await reread(); });
          }}>{t('lrs.delete')}</Button></>}>
          {removal.problem && <Banner tone="danger">{removal.problem}</Banner>}
          <p>{t('lrs.delete.body')}</p>
        </Dialog>
      )}
      {form !== null && <RestrictionForm companyId={company} row={form === 'new' ? null : form} onClose={() => setForm(null)} />}
    </div>
  );
}

function bodyOf(r: RestrictionRow, patch: Partial<RestrictionBody>): RestrictionBody {
  return {
    companyId: r.companyId, code: r.code, nameI18n: r.nameI18n, kind: r.kind, fromDate: r.fromDate, toDate: r.toDate, appliesRule: { conditions: r.appliesRule?.conditions ?? [] },
    leaveTypes: r.leaveTypes ?? [], maxPeople: r.maxPeople, reason: r.reason, isActive: r.isActive, rowVersion: r.rowVersion, ...patch,
  };
}

function RestrictionForm({ companyId, row, onClose }: { companyId: string; row: RestrictionRow | null; onClose: () => void }) {
  const { t, server } = useText();
  const toast = useToast();
  const queryClient = useQueryClient();
  const [code, setCode] = useState(row?.code ?? '');
  const [nameEn, setNameEn] = useState(row?.nameI18n.en ?? '');
  const [nameUr, setNameUr] = useState(row?.nameI18n.ur ?? '');
  const [kind, setKind] = useState<string>(row?.kind ?? 'blackout');
  const [from, setFrom] = useState<CalendarDate | null>(row ? parseDate(row.fromDate) : null);
  const [to, setTo] = useState<CalendarDate | null>(row ? parseDate(row.toDate) : null);
  const [types, setTypes] = useState((row?.leaveTypes ?? []).join(', '));
  const [employeeTypes, setEmployeeTypes] = useState(typesOf(row?.appliesRule as never).join(', '));
  const [max, setMax] = useState<number | null>(row?.maxPeople ?? null);
  const [reason, setReason] = useState(row?.reason ?? '');
  const [problem, setProblem] = useState<string | null>(null);
  const save = useMutation({
    mutationFn: () => {
      const body: RestrictionBody = {
        companyId, code: code.trim(), nameI18n: { en: nameEn.trim(), ...(nameUr.trim() ? { ur: nameUr.trim() } : {}) }, kind, fromDate: from?.toString() ?? '', toDate: to?.toString() ?? '',
        appliesRule: ruleWithTypes(row?.appliesRule as never, parseTypes(employeeTypes)), leaveTypes: parseTypes(types), maxPeople: kind === 'max_concurrent' ? max : null, reason: reason.trim() || null, isActive: row?.isActive ?? true,
        ...(row ? { rowVersion: row.rowVersion } : {}),
      };
      return row ? leaveRestrictionsApi.update(row.id, body) : leaveRestrictionsApi.create(body);
    },
    onSuccess: async () => { toast.success(t('lrs.saved')); await queryClient.invalidateQueries({ queryKey: KEY }); onClose(); },
    onError: (e) => setProblem(e instanceof ApiProblem ? (e.errors[0] ? server(e.errors[0]) : server(e.key)) ?? t('lrs.error') : t('lrs.error')),
  });
  const ready = nameEn.trim() !== '' && (row !== null || code.trim() !== '') && from !== null && to !== null && (kind !== 'max_concurrent' || (max ?? 0) >= 1);
  return (
    <Dialog title={t(row ? 'lrs.form.edit' : 'lrs.form.new')} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => (<>
        <Button variant="quiet" onPress={close}>{t('lrs.cancel')}</Button>
        <Button variant="primary" isPending={save.isPending} isDisabled={!ready} onPress={() => { if (from && to && to.compare(from) < 0) setProblem(server('errors.hrm.leave.report.range_order')); else save.mutate(); }}>{t('lrs.save')}</Button>
      </>)}>
      {problem && <Banner tone="danger">{problem}</Banner>}
      {!row && <TextField label={t('lrs.form.code')} isCode isRequired value={code} onChange={setCode} maxLength={40} />}
      <TextField label={t('lrs.form.nameEn')} isRequired value={nameEn} onChange={setNameEn} maxLength={200} />
      <TextField label={t('lrs.form.nameUr')} value={nameUr} onChange={setNameUr} maxLength={200} />
      <SelectField label={t('lrs.form.kind')} options={[{ id: 'blackout', label: t('lrs.kind.blackout') }, { id: 'max_concurrent', label: t('lrs.kind.max_concurrent') }]} value={kind} onChange={setKind} />
      <DateField label={t('lrs.form.from')} isRequired value={from} onChange={(v) => setFrom(v ? parseDate(v.toString()) : null)} />
      <DateField label={t('lrs.form.to')} isRequired value={to} onChange={(v) => setTo(v ? parseDate(v.toString()) : null)} />
      {kind === 'max_concurrent' && <NumberField label={t('lrs.form.max')} isRequired value={max ?? undefined} onChange={(v) => setMax(Number.isFinite(v) ? v : null)} minValue={1} />}
      <TextField label={t('lrs.form.types')} help={t('lrs.form.types.help')} value={types} onChange={setTypes} />
      <TextField label={t('lrs.form.employeeTypes')} help={t('lrs.form.employeeTypes.help')} value={employeeTypes} onChange={setEmployeeTypes} />
      <TextField label={t('lrs.form.reason')} value={reason} onChange={setReason} maxLength={500} />
    </Dialog>
  );
}
