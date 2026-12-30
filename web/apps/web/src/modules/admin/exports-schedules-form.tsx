// Making or changing a scheduled report (slice S1.99; FR-ADM-OPS-10, R-3040, R-3041). It offers the lists and standard reports this person may export; each file is made with the rights of whoever receives it.
// What the form does not show of a schedule (filters, search, sort, language) stays as it is, and the form says so. A change somebody else made meanwhile is named, and only a second press puts this one in its place.
import { useRef, useState } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, CheckboxField, Dialog, RadioGroupField, SelectField, Skeleton, StatusChip, TextField, useToast, type Option } from '@erp/ui';
import { useLabel } from '@erp/engine';
import { useLocaleSettings, useText, webMessages, type MessageKey } from '@erp/i18n';
import { ApiProblem, CANCELLED, unclear } from '../../api/client';
import { fileExchangesApi, type ExportSourceColumn } from '../../api/connectors-files';
import { schedulesApi, type ReportSchedule, type ScheduleWrite } from '../../api/exports-admin';
import { hrReportsApi } from '../../api/hr-reports';
import { nameOf } from '../../api/workflow';
import { companyName, useShell } from '../../shell/context';
import '../hrm/attendance-reports-messages';
import '../hrm/hr-reports-messages';
import '../hrm/leave-reports-messages';
import '../hrm/mobile-reports-messages';
import '../hrm/tasks-messages';
import '../recruitment/recruitment-reports-messages';
import { partText } from './exports-areas';
import { useProblemText } from './ops-parts';
import { PersonPicker } from './users-parts';

const KEY = ['itg', 'scheduled-reports'];
const TIME = /^([01]\d|2[0-3]):[0-5]\d$/;
const MOST_PEOPLE = 50;
/** Columns that say how the system keeps a row, not what it is about. */
const KEEPING = ['id', 'row_version', 'created_by', 'updated_by', 'is_deleted', 'deleted_at', 'deleted_by'];
/** Where the headings of the standard reports stand; a report of another kind has no headings to offer and is left out. */
const HEADINGS: [string, string][] = [['hrm.rpt_hr_', 'hrRep.col.'], ['hrm.rpt_att_', 'arep.col.'], ['hrm.rpt_leave_', 'lrep.col.'], ['hrm.rpt_rec_', 'rrp.col.'], ['hrm.rpt_tfa_', 'tf.reports.col.'], ['hrm.rpt_mob_', 'mobRep.col.']];
const headingOf = (source: string) => HEADINGS.find(([prefix]) => source.startsWith(prefix))?.[1];
/** Asked before the text is: a text that does not exist would end the page. */
const hasText = (key: string): key is MessageKey => Object.hasOwn(webMessages('en'), key);

export default function ScheduleForm({ id, onClose }: { id: string | null; onClose: () => void }) {
  const { t } = useText();
  const problemText = useProblemText();
  // Read when the form opens and never again behind it: what is being typed stays.
  const read = useQuery({ queryKey: [...KEY, 'form', id], queryFn: () => schedulesApi.one(id ?? ''), enabled: id !== null, gcTime: 0, staleTime: Infinity, retry: false, refetchOnWindowFocus: false, refetchOnReconnect: false });
  if (id === null) return <Form schedule={null} onClose={onClose} />;
  if (read.data) return <Form schedule={read.data} onClose={onClose} />;
  return (
    <Dialog title={t('sched.change')} isOpen onOpenChange={(open) => { if (!open) onClose(); }} actions={(close) => <Button variant="secondary" onPress={close}>{t('common.close')}</Button>}>
      {read.isError ? <Banner tone="danger" action={<Button onPress={() => { void read.refetch(); }}>{t('common.retry')}</Button>}>{problemText(read.error)}</Banner> : <Skeleton lines={5} />}
    </Dialog>
  );
}

/** What a person can change here; a run of the schedule changes its version and none of this. */
const written = (s: ReportSchedule) => JSON.stringify([s.name, s.source, s.format, s.companyId, s.definition, s.recipients.map((r) => r.userId).sort(), s.frequency, s.runTime, s.timeZone, s.weekday, s.monthDay]);
const sorted = (o: object | null | undefined) => JSON.stringify(Object.entries(o ?? {}).sort(([a], [b]) => a.localeCompare(b)));
/** Whether what stands there is what this form sent: after a lost answer it was done then, and is not sent again. */
const isWhatWasSent = (s: ReportSchedule, b: ScheduleWrite) => [
  [s.name, b.name], [s.source, b.source], [s.format, b.format], [s.companyId, b.companyId], [s.frequency, b.frequency], [s.runTime, b.runTime], [s.timeZone, b.timeZone], [s.weekday ?? null, b.weekday], [s.monthDay ?? null, b.monthDay],
  [s.definition?.columns?.join(), b.columns.join()], [sorted(s.definition?.query), sorted(b.query)], [b.columns.map((c) => s.definition?.labels?.[c] ?? '').join('|'), b.columns.map((c) => b.labels[c] ?? '').join('|')], [s.recipients.map((x) => x.userId).sort().join(), [...b.recipients].sort().join()],
].every(([stands, wanted]) => stands === wanted);

function Form({ schedule, onClose }: { schedule: ReportSchedule | null; onClose: () => void }) {
  const { t, server } = useText();
  const label = useLabel();
  const { locale, timeZone } = useLocaleSettings();
  const { me, can, activeCompany } = useShell();
  const companies = me.companies.filter((c) => can('itg.report_schedules.manage', c.id)); // the right may cover some companies only
  const toast = useToast();
  const client = useQueryClient();
  const problemText = useProblemText();
  const [base, setBase] = useState(schedule); // what stands there now, as far as this form knows
  const saved = schedule?.definition;
  const savedCompany = Object.entries(saved?.query ?? {}).some(([k, v]) => k.toLowerCase() === 'companyid' && v !== null && v !== '');
  const [v, setV] = useState({
    name: schedule?.name ?? '', companyId: schedule?.companyId ?? companies.find((c) => c.id === activeCompany?.id)?.id ?? (companies.length === 1 ? companies[0]?.id : null) ?? '', source: schedule?.source ?? '', format: schedule?.format ?? 'xlsx',
    columns: saved?.columns ?? ([] as string[]), only: schedule === null || savedCompany, frequency: schedule?.frequency ?? ('monthly' as ReportSchedule['frequency']), runTime: schedule?.runTime ?? '', timeZone: schedule?.timeZone ?? timeZone,
    weekday: String(schedule?.weekday ?? 1), monthDay: String(schedule?.monthDay ?? 1),
  });
  const [people, setPeople] = useState<(Option & { left?: boolean })[]>(() => (schedule?.recipients ?? []).map((r) => ({ id: r.userId, label: r.name ?? t('sched.form.unknownPerson'), left: r.active === false })));
  const [failure, setFailure] = useState<string | null>(null);
  const tried = useRef<ScheduleWrite[]>([]); // sent, and the answer was lost: each of them may stand there now
  const [busy, setBusy] = useState(false);
  const set = (change: Partial<typeof v>) => setV((old) => ({ ...old, ...change }));
  const mayRun = can('itg.exports.run');
  const still = { staleTime: Infinity, retry: false, refetchOnWindowFocus: false } as const;
  const sources = useQuery({ queryKey: ['itg', 'exports', 'sources'], queryFn: fileExchangesApi.sources, enabled: mayRun, ...still });
  const reports = useQuery({ queryKey: ['hrm', 'hr-reports', 'catalogue'], queryFn: ({ signal }) => hrReportsApi.catalogue(signal), enabled: mayRun && can('hrm.reports.hr.read'), ...still });
  const columns = useQuery({ queryKey: ['itg', 'exports', 'sources', v.source, v.companyId], queryFn: () => fileExchangesApi.columns(v.source, v.companyId), enabled: mayRun && v.source !== '' && v.companyId !== '', ...still });
  const entries = reports.data?.entries.filter((e) => e.kind === 'report' && !e.filters.includes('runId') && headingOf(e.exportType)) ?? [];
  const reportName = (code: string) => { const e = entries.find((x) => x.exportType === code); return e ? server(e.nameKey) ?? e.code : null; };
  const listName = (code: string) => (label(`entities.${code}`) === `entities.${code}` ? null : label(`entities.${code}`));
  const offer = (sources.data ?? []).filter((s) => !s.alwaysHeld).flatMap((s) => {
    const report = reportName(s.code);
    if (report) return [{ id: s.code, label: t('sched.form.isReport', { name: report }), report: 0 }];
    const list = listName(s.code);
    return list ? [{ id: s.code, label: `${list} (${partText(t, 'area', s.area)})`, report: 1 }] : [];
  });
  const options = offer.map((o) => (offer.some((x) => x.id !== o.id && x.label === o.label) ? { ...o, label: `${o.label} ${o.id}` } : o)).sort((a, b) => a.report - b.report || a.label.localeCompare(b.label, locale));
  const limited = sources.data?.find((s) => s.code === v.source)?.limitedToCompany ?? false;
  // A standard report also answers what it links its rows with (the number of a company or of an employment): that has no heading, on its own page neither.
  const family = headingOf(v.source);
  const offered = (columns.data ?? []).filter((c) => !KEEPING.includes(c.key) && (!family || !!c.names || hasText(family + c.field)));
  const free = offered.filter((c) => c.fieldClass === null);
  const personal = offered.filter((c) => c.personName); // left out of the files by the server, also of a schedule made with them (R-3902)
  const held = offered.filter((c) => c.fieldClass !== null && !c.personName);
  const sent = v.columns.filter((c) => !personal.some((o) => o.field === c));
  const others = columns.data ? sent.filter((c) => !free.some((o) => o.field === c)) : []; // in the schedule, and not offered to this person: named, so it can be taken out, never dropped in silence
  const heading = (c: ExportSourceColumn): string => {
    if (c.names) return nameOf(c.names, locale);
    const own = family ? family + c.field : '';
    if (hasText(own)) return t(own);
    const key = `fields.${v.source}.${c.key}`;
    return label(key) === key ? c.field : label(key);
  };
  const dated = entries.find((e) => e.exportType === v.source)?.filters.some((f) => ['from', 'to', 'asOf', 'days'].includes(f)) ?? false;
  const kept = schedule !== null && (Object.keys(saved?.query ?? {}).some((k) => k.toLowerCase() !== 'companyid') || !!saved?.search || !!saved?.sort);
  const missing = (): MessageKey | null => (v.name.trim() === '' || v.companyId === '' ? 'sched.need.name' : !mayRun ? 'sched.need.right' : v.source === '' ? 'sched.need.list' : !columns.data || !sources.data ? 'sched.need.read'
    : sent.length === 0 ? 'sched.need.columns' : people.length === 0 ? 'sched.need.people' : people.length > MOST_PEOPLE ? 'sched.need.fewer' : !TIME.test(v.runTime.trim()) ? 'sched.need.time' : null);
  const body = (rowVersion: number | null): ScheduleWrite => {
    const filter = Object.fromEntries(Object.entries(saved?.query ?? {}).filter(([k]) => k.toLowerCase() !== 'companyid'));
    // A column that stays keeps its place and its heading, in whatever language they were saved; only one that is added now gets the reader's heading, at the end (R-3121).
    const stays = (saved?.columns ?? []).filter((c) => sent.includes(c));
    const added = free.filter((c) => v.columns.includes(c.field) && !stays.includes(c.field));
    return {
      name: v.name.trim(), source: v.source, format: v.format, query: limited && v.only ? { ...filter, companyId: v.companyId } : filter, search: saved?.search ?? null, sort: saved?.sort ?? null, language: saved?.language ?? locale, columns: [...stays, ...added.map((c) => c.field)],
      labels: { ...Object.fromEntries(Object.entries(saved?.labels ?? {}).filter(([c]) => stays.includes(c))), ...Object.fromEntries(added.map((c) => [c.field, heading(c)])) }, companyId: v.companyId, recipients: people.map((p) => p.id), frequency: v.frequency, runTime: v.runTime.trim(), timeZone: v.timeZone,
      weekday: v.frequency === 'weekly' ? Number(v.weekday) : null, monthDay: v.frequency === 'monthly' ? Number(v.monthDay) : null, rowVersion,
    };
  };
  const save = async () => {
    const need = missing();
    const left = people.find((p) => p.left);
    setFailure(need ? t(need) : left ? t('sched.need.left', { name: left.label }) : null);
    if (need || left) return;
    const wanted = body(null);
    const isOurs = (s: ReportSchedule) => tried.current.some((b) => isWhatWasSent(s, b));
    const send = async (on: ReportSchedule | null) => {
      try { await (on === null ? schedulesApi.create(wanted) : schedulesApi.change(on.id, { ...wanted, rowVersion: on.rowVersion })); } catch (e) {
        if (unclear(e) && !(e instanceof ApiProblem && e.key === CANCELLED)) tried.current.push(wanted);
        throw e;
      }
    };
    setBusy(true);
    try {
      // A new one whose answer was lost may have been made: it is looked for, and what was typed since is a change of it.
      const made = base === null && tried.current.length > 0 ? (await schedulesApi.list()).find(isOurs) : undefined;
      if (made) setBase(made);
      const on = made ?? base;
      if (!(made && isWhatWasSent(made, wanted))) {
        try { await send(on); } catch (e) {
          if (on === null || !(e instanceof ApiProblem) || e.status !== 409 || e.key !== 'errors.data.concurrency_conflict') throw e;
          const now = await schedulesApi.one(on.id);
          setBase(now);
          if (!isOurs(now) && written(now) !== written(on)) { setFailure(t('sched.form.changed', { name: now.name })); return; }
          if (!(isOurs(now) && isWhatWasSent(now, wanted))) await send(now); // a run of the schedule in between, or what this form sent before
        }
      }
      toast.success(t('sched.form.saved'));
      onClose();
    } catch (e) {
      setFailure(e instanceof ApiProblem && e.key === CANCELLED ? t(CANCELLED) : unclear(e) ? t('sched.form.unsure') : problemText(e));
    } finally {
      setBusy(false);
      void client.invalidateQueries({ queryKey: KEY, predicate: (q) => q.queryKey[2] !== 'form' });
    }
  };
  const days = Array.from({ length: 28 }, (_, i) => ({ id: String(i + 1), label: String(i + 1) }));
  const unread = [sources, columns].find((q) => q.isError);
  return (
    <Dialog drawer title={schedule ? t('sched.change.of', { name: schedule.name }) : t('sched.new')} isOpen onOpenChange={(open) => { if (!open && !busy) onClose(); }}
      actions={() => (<><Button variant="secondary" isDisabled={busy} onPress={onClose}>{t('common.cancel')}</Button><Button variant="primary" isPending={busy} onPress={() => { void save(); }}>{t('sched.form.save')}</Button></>)}>
      <form className="erp-stack" noValidate onSubmit={(e) => { e.preventDefault(); if (!busy) void save(); }}>
        <p>{t('sched.form.rights')}</p>
        {!mayRun && <Banner tone="warning">{t('sched.need.right')}</Banner>}
        <TextField label={t('sched.form.name')} isRequired maxLength={100} value={v.name} onChange={(name) => set({ name })} />
        {companies.length > 1 && <SelectField label={t('sched.form.company')} isRequired value={v.companyId || null} onChange={(companyId) => set({ companyId })} options={companies.map((c) => ({ id: c.id, label: companyName(c, locale) }))} />}
        {schedule ? <p>{t('sched.form.list')}: <strong><bdi>{reportName(v.source) ?? listName(v.source) ?? v.source}</bdi></strong></p>
          : sources.isLoading || reports.isLoading ? <Skeleton lines={2} />
            : sources.data && <SelectField label={t('sched.form.list')} help={t('sched.form.list.help')} isRequired value={v.source || null} onChange={(source) => set({ source, columns: [] })} options={options} />}
        {unread && <Banner tone="danger" action={<Button onPress={() => { void unread.refetch(); }}>{t('common.retry')}</Button>}>{problemText(unread.error)}</Banner>}
        {dated && <p className="erp-small erp-muted">{t('sched.form.dates')}</p>}
        {kept && <Banner tone="info">{t('sched.form.kept')}</Banner>}
        {v.source !== '' && sources.data && (limited ? <CheckboxField label={t('sched.form.only')} isSelected={v.only} onChange={(only) => set({ only })} /> : <Banner tone="info">{t('sched.form.everywhere')}</Banner>)}
        {columns.isLoading && <Skeleton lines={4} />}
        {columns.data && (
          <fieldset className="erp-fieldset">
            <legend className="erp-label">{t('sched.form.columns')}</legend>
            {free.length > 1 && <div className="erp-row"><Button variant="quiet" onPress={() => set({ columns: [...others, ...free.map((c) => c.field)] })}>{t('sched.form.columns.all')}</Button></div>}
            {free.map((c) => <CheckboxField key={c.field} label={heading(c)} isSelected={v.columns.includes(c.field)} onChange={(on) => set({ columns: on ? [...v.columns, c.field] : v.columns.filter((f) => f !== c.field) })} />)}
            {others.map((c) => <CheckboxField key={c} label={saved?.labels?.[c] ?? c} help={t('sched.form.column.other')} isSelected onChange={() => set({ columns: v.columns.filter((f) => f !== c) })} />)}
            {personal.length > 0 && <p className="erp-small">{t('sched.form.columns.names', { names: personal.map(heading).join(locale === 'ur' ? '، ' : ', ') })}</p>}
            {held.length > 0 && <p className="erp-small erp-muted">{t('sched.form.columns.sensitive', { names: held.map(heading).join(locale === 'ur' ? '، ' : ', ') })}</p>}
          </fieldset>
        )}
        <RadioGroupField label={t('sched.form.format')} value={v.format} onChange={(format) => set({ format })} options={[{ id: 'xlsx', label: 'Excel' }, { id: 'csv', label: 'CSV' }]} />
        <fieldset className="erp-fieldset">
          <legend className="erp-label">{t('sched.form.people')}</legend>
          {people.length === 0 ? <p className="erp-small erp-muted">{t('sched.form.people.none')}</p> : (
            <ul className="erp-config-list">{people.map((p) => <li key={p.id} className="erp-row erp-wrap"><bdi>{p.label}</bdi>{p.left && <StatusChip status="blocked" label={t('sched.left')} />}<Button variant="quiet" aria-label={t('sched.form.people.removeOne', { name: p.label })} onPress={() => setPeople(people.filter((x) => x.id !== p.id))}>{t('sched.form.people.remove')}</Button></li>)}</ul>
          )}
          <PersonPicker key={people.length} label={t('sched.form.people.add')} help={t('sched.form.people.help')} value={null} onChange={(o) => { if (o && !people.some((p) => p.id === o.id)) setPeople([...people, o]); }} />
        </fieldset>
        <SelectField label={t('sched.form.often')} value={v.frequency} onChange={(f) => set({ frequency: f as ReportSchedule['frequency'] })} options={(['daily', 'weekly', 'monthly'] as const).map((f) => ({ id: f, label: t(`sched.form.often.${f}`) }))} />
        {v.frequency === 'weekly' && <SelectField label={t('sched.form.weekday')} value={v.weekday} onChange={(weekday) => set({ weekday })} options={['1', '2', '3', '4', '5', '6', '7'].map((d) => ({ id: d, label: t(`sched.day.${d}` as MessageKey) }))} />}
        {v.frequency === 'monthly' && <SelectField label={t('sched.form.monthDay')} help={t('sched.form.monthDay.help')} value={v.monthDay} onChange={(monthDay) => set({ monthDay })} options={days} />}
        <TextField label={t('sched.form.time')} help={t('sched.form.time.help', { zone: v.timeZone })} isRequired isCode maxLength={5} value={v.runTime} onChange={(runTime) => set({ runTime })} />
        {failure && <Banner tone="danger">{failure}</Banner>}
        <button type="submit" hidden aria-hidden="true" tabIndex={-1} />
      </form>
    </Dialog>
  );
}
