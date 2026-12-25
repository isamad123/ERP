// The compliance obligations (slice S1.46a Build item 1; FR-HRM-CPL-01): per company the authority, how often it recurs (frequency, the month a yearly cycle starts in, months after the period end and the
// due day), reminder days, owner role and the template it produces. Nothing is preselected (Q5): the list is the customer's, or a validated pack's. A pack's obligation the customer changes keeps
// the customer's change on an upgrade. Obligations are retired, never deleted; their tasks are made by the daily job and by "make tasks now".
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { parseDate, type CalendarDate } from '@internationalized/date';
import { Banner, Button, DateField, Dialog, EmptyState, ErrorPanel, NumberField, ScrollRegion, SelectField, Skeleton, StatusChip, TextAreaField, TextField, useToast } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { access } from '../../api/access';
import { complianceApi, FREQUENCIES, type Frequency, type Obligation } from '../../api/compliance';
import { useShell } from '../../shell/context';
import { leadText, parseLeadDays, textIn } from './compliance-model';
import { OBLIGATIONS_KEY, useDateText, useRefusal } from './compliance-common';

export default function ObligationsTab() {
  const { t } = useText();
  const { can, writable } = useShell();
  const refusal = useRefusal();
  const toast = useToast();
  const queryClient = useQueryClient();
  const text = useDateText();
  const [editing, setEditing] = useState<Obligation | 'new' | null>(null);
  const list = useQuery({ queryKey: OBLIGATIONS_KEY, queryFn: ({ signal }) => complianceApi.obligations(signal) });
  const refresh = () => queryClient.invalidateQueries({ queryKey: ['hrm', 'compliance'] });
  const retire = useMutation({ mutationFn: (x: Obligation) => complianceApi.retireObligation(x.id), onSuccess: async () => { toast.success(t('cpl.obl.retired')); await refresh(); }, onError: (e) => toast.error(refusal(e)) });
  const generate = useMutation({ mutationFn: (x: Obligation) => complianceApi.generate(x.id), onSuccess: async (r) => { toast.success(t('cpl.obl.generated', { n: r.made })); await refresh(); }, onError: (e) => toast.error(refusal(e)) });
  const items = list.data ?? [];
  return (
    <div className="erp-stack">
      {can('hrm.compliance_obligations.create') && <div><Button variant="primary" isDisabled={!writable} onPress={() => setEditing('new')}>{t('cpl.obl.add')}</Button></div>}
      {list.isPending && <Skeleton lines={4} />}
      {list.isError && <ErrorPanel title={t('cpl.loadError')} message={refusal(list.error)} action={<Button variant="primary" onPress={() => { void list.refetch(); }}>{t('cpl.retry')}</Button>} />}
      {list.data && items.length === 0 && <EmptyState title={t('cpl.obl.empty')}>{t('cpl.obl.empty.body')}</EmptyState>}
      {items.length > 0 && (
        <ScrollRegion label={t('cpl.obl.region')}>
          <table className="erp-table erp-cpl-table">
            <caption className="erp-visually-hidden">{t('cpl.obl.region')}</caption>
            <thead><tr>
              <th scope="col">{t('cpl.obl.col.code')}</th><th scope="col">{t('cpl.obl.col.name')}</th><th scope="col">{t('cpl.col.authority')}</th><th scope="col">{t('cpl.obl.col.recurrence')}</th>
              <th scope="col">{t('cpl.obl.col.leads')}</th><th scope="col">{t('cpl.obl.col.role')}</th><th scope="col">{t('cpl.obl.col.open')}</th><th scope="col">{t('cpl.col.actions')}</th>
            </tr></thead>
            <tbody>{items.map((x) => (
              <tr key={x.id}>
                <td><bdi>{x.code}</bdi></td>
                <td><bdi>{textIn(x.name, text.lang)}</bdi>{x.source === 'pack' ? <> <StatusChip status="pending" label={t('cpl.obl.pack')} /></> : null}{!x.isActive ? <> <StatusChip status="inactive" label={t('cpl.obl.inactive')} /></> : null}</td>
                <td><bdi>{x.authority}</bdi></td>
                <td>{t(`cpl.freq.${x.recurrence.frequency}` as MessageKey)} · {x.recurrence.frequency === 'weekly'
                  ? t('cpl.obl.recurrenceWeekly', { day: t(`cpl.weekday.${x.recurrence.weekEndsOn ?? 7}` as MessageKey), after: x.recurrence.dueDaysAfter ?? 0 })
                  : t('cpl.obl.recurrence', { after: x.recurrence.dueMonthsAfter ?? 0, day: x.recurrence.dueDay ?? 31 })}</td>
                <td><bdi>{x.leadDays.length ? leadText(x.leadDays) : t('cpl.obl.noLeads')}</bdi></td>
                <td><bdi>{x.ownerRoleCode ?? t('cpl.obl.noRole')}</bdi></td>
                <td>{x.openTasks}</td>
                <td className="erp-row erp-wrap">
                  {can('hrm.compliance_obligations.update') && x.isActive && <Button variant="quiet" isDisabled={!writable} onPress={() => setEditing(x)}>{t('cpl.obl.edit')}</Button>}
                  {can('hrm.compliance_obligations.update') && x.isActive && <Button variant="quiet" isDisabled={!writable || generate.isPending} onPress={() => generate.mutate(x)}>{t('cpl.obl.generate')}</Button>}
                  {can('hrm.compliance_obligations.delete') && x.isActive && <Button variant="quiet" isDisabled={!writable || retire.isPending} onPress={() => retire.mutate(x)}>{t('cpl.obl.retire')}</Button>}
                </td>
              </tr>))}
            </tbody>
          </table>
        </ScrollRegion>)}
      {editing && <ObligationDialog row={editing === 'new' ? null : editing} onOpenChange={(open) => { if (!open) setEditing(null); }} />}
    </div>
  );
}

function ObligationDialog({ row, onOpenChange }: { row: Obligation | null; onOpenChange: (open: boolean) => void }) {
  const { t, server } = useText();
  const { writable, me, activeCompany } = useShell();
  const toast = useToast();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const text = useDateText();
  const roles = useQuery({ queryKey: ['iam', 'roles', 'options'], queryFn: () => access.roles() });
  const templates = useQuery({ queryKey: ['hrm', 'compliance', 'templates'], queryFn: ({ signal }) => complianceApi.templates(signal) });
  const [company, setCompany] = useState(row?.companyId ?? activeCompany?.id ?? me.companies[0]?.id ?? '');
  const [code, setCode] = useState(row?.code ?? '');
  const [nameEn, setNameEn] = useState(row?.name.en ?? '');
  const [nameUr, setNameUr] = useState(row?.name.ur ?? '');
  const [authority, setAuthority] = useState(row?.authority ?? '');
  const [frequency, setFrequency] = useState<Frequency>(row?.recurrence.frequency ?? 'monthly');
  const [anchor, setAnchor] = useState(row?.recurrence.anchorMonth ?? 1);
  const [after, setAfter] = useState(row?.recurrence.dueMonthsAfter ?? 1);
  const [day, setDay] = useState(row?.recurrence.dueDay ?? 15);
  const [weekEnds, setWeekEnds] = useState(String(row?.recurrence.weekEndsOn ?? 7));
  const [daysAfter, setDaysAfter] = useState(row?.recurrence.dueDaysAfter ?? 7);
  const weekly = frequency === 'weekly';
  const [leads, setLeads] = useState(leadText(row?.leadDays ?? []));
  const [role, setRole] = useState(row?.ownerRoleId ?? '');
  const [template, setTemplate] = useState(row?.templateCode ?? '');
  const [starts, setStarts] = useState<CalendarDate | null>(row?.startsOn ? parseDate(row.startsOn) : null);
  const [ends, setEnds] = useState<CalendarDate | null>(row?.endsOn ? parseDate(row.endsOn) : null);
  const [description, setDescription] = useState(row?.description ?? '');
  const [problem, setProblem] = useState<ApiProblem | null>(null);
  const parsedLeads = parseLeadDays(leads);
  const save = useMutation({
    mutationFn: () => {
      const body = {
        name: { en: nameEn.trim(), ...(nameUr.trim() ? { ur: nameUr.trim() } : {}) }, authority: authority.trim(), recurrence: weekly ? { frequency, weekEndsOn: Number(weekEnds), dueDaysAfter: daysAfter } : { frequency, anchorMonth: anchor, dueMonthsAfter: after, dueDay: day },
        leadDays: parsedLeads ?? [], ownerRoleId: role || null, templateCode: template || null, startsOn: starts?.toString() ?? null, endsOn: ends?.toString() ?? null, description: description.trim() || null,
      };
      return row ? complianceApi.changeObligation(row.id, { ...body, rowVersion: row.rowVersion }) : complianceApi.createObligation({ ...body, companyId: company, code: code.trim() });
    },
    onSuccess: async () => { toast.success(t('cpl.obl.saved')); await queryClient.invalidateQueries({ queryKey: ['hrm', 'compliance'] }); onOpenChange(false); },
    onError: (e) => setProblem(e instanceof ApiProblem ? e : null),
  });
  const field = (name: string) => { const e = problem?.fieldErrors[name]?.[0]; return e ? server(e) ?? e : null; };
  const general = problem && !Object.keys(problem.fieldErrors).length ? refusal(problem) : null;
  const roleOptions = [{ id: '', label: t('cpl.obl.noRole') }, ...(roles.data ?? []).filter((r) => r.isActive).map((r) => ({ id: r.id, label: textIn(r.nameI18n as Record<string, string>, text.lang) || r.code }))];
  const templateOptions = [{ id: '', label: t('cpl.obl.noTemplate') }, ...(templates.data ?? []).filter((x) => x.isActive && x.companyId === company).map((x) => ({ id: x.code, label: `${x.code} · ${textIn(x.name, text.lang)}` }))];
  return (
    <Dialog title={t(row ? 'cpl.obl.form.edit' : 'cpl.obl.form.add')} isOpen onOpenChange={onOpenChange}
      actions={(close) => (<>
        <Button variant="quiet" onPress={close}>{t('cpl.dialog.cancel')}</Button>
        <Button variant="primary" isPending={save.isPending} isDisabled={!writable || nameEn.trim() === '' || authority.trim() === '' || (!row && code.trim() === '') || parsedLeads === null} onPress={() => save.mutate()}>{t('cpl.obl.form.save')}</Button>
      </>)}>
      {general && <Banner tone="danger" title={general}>{null}</Banner>}
      {!row && me.companies.length > 1 && <SelectField label={t('cpl.obl.form.company')} options={me.companies.map((c) => ({ id: c.id, label: c.name.en ?? c.code }))} value={company} onChange={setCompany} error={field('companyId')} />}
      {!row && <TextField label={t('cpl.obl.form.code')} isCode isRequired value={code} onChange={setCode} maxLength={40} error={field('code')} />}
      <TextField label={t('cpl.obl.form.nameEn')} isRequired value={nameEn} onChange={setNameEn} maxLength={200} error={field('name')} />
      <TextField label={t('cpl.obl.form.nameUr')} value={nameUr} onChange={setNameUr} maxLength={200} />
      <TextField label={t('cpl.obl.form.authority')} isRequired value={authority} onChange={setAuthority} maxLength={200} error={field('authority')} />
      <SelectField label={t('cpl.obl.form.frequency')} options={FREQUENCIES.map((f) => ({ id: f, label: t(`cpl.freq.${f}` as MessageKey) }))} value={frequency} onChange={(v) => setFrequency(v as Frequency)} error={field('recurrence')} />
      {weekly ? (<>
        <SelectField label={t('cpl.obl.form.weekEnds')} help={t('cpl.obl.form.weekEnds.help')} options={[1, 2, 3, 4, 5, 6, 7].map((d) => ({ id: String(d), label: t(`cpl.weekday.${d}` as MessageKey) }))} value={weekEnds} onChange={setWeekEnds} />
        <NumberField label={t('cpl.obl.form.daysAfter')} help={t('cpl.obl.form.daysAfter.help')} value={daysAfter} onChange={setDaysAfter} minValue={0} maxValue={60} />
      </>) : (<>
        <NumberField label={t('cpl.obl.form.anchor')} help={t('cpl.obl.form.anchor.help')} value={anchor} onChange={setAnchor} minValue={1} maxValue={12} />
        <NumberField label={t('cpl.obl.form.after')} help={t('cpl.obl.form.after.help')} value={after} onChange={setAfter} minValue={0} maxValue={12} />
        <NumberField label={t('cpl.obl.form.day')} help={t('cpl.obl.form.day.help')} value={day} onChange={setDay} minValue={1} maxValue={31} />
      </>)}
      <TextField label={t('cpl.obl.form.leads')} help={t('cpl.obl.form.leads.help')} value={leads} onChange={setLeads} error={parsedLeads === null ? t('cpl.obl.form.leads.bad') : field('leadDays')} />
      <SelectField label={t('cpl.obl.form.role')} options={roleOptions} value={role} onChange={setRole} error={field('ownerRoleId')} />
      <SelectField label={t('cpl.obl.form.template')} options={templateOptions} value={template} onChange={setTemplate} error={field('templateCode')} />
      <DateField label={t('cpl.obl.form.starts')} value={starts} onChange={(v) => setStarts(v ? parseDate(v.toString()) : null)} />
      <DateField label={t('cpl.obl.form.ends')} value={ends} onChange={(v) => setEnds(v ? parseDate(v.toString()) : null)} error={field('endsOn')} />
      <TextAreaField label={t('cpl.obl.form.description')} value={description} onChange={setDescription} maxLength={1000} />
    </Dialog>
  );
}
