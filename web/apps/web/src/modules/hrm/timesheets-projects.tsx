// The lists behind the timesheets (slice S1.90; FR-HRM-ATT-22, R-2721, R-2722): clients, projects with their tasks, and who may enter hours on a project that is not open to everybody. Nothing is deleted:
// approved hours name these entries, so they are closed.
import { useCallback, useMemo, useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { parseDate, type CalendarDate } from '@internationalized/date';
import { Plus } from 'lucide-react';
import { Banner, Button, CheckboxField, ComboBoxField, DateField, Dialog, EmptyState, RadioGroupField, ScrollRegion, SelectField, StatusChip, SwitchField, TextField, useToast, type Option } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { employeesApi } from '../../api/employees';
import { timesheetsApi, type ListKind, type ListRow, type Member, type Members, type ProjectRow, type TaskRow } from '../../api/timesheets';
import { useShell } from '../../shell/context';
import { Answer, TS, useShow, useWords } from './timesheets-table';

type Form = { kind: ListKind; row: Partial<ProjectRow & TaskRow> };
const PERMISSION: Record<ListKind, string> = { clients: 'hrm.timesheet_clients', projects: 'hrm.timesheet_projects', 'project-tasks': 'hrm.timesheet_project_tasks' };

export default function TimesheetProjects() {
  const { t } = useText();
  const { can, writable, me, activeCompany } = useShell();
  const show = useShow();
  const [company, setCompany] = useState(activeCompany?.id ?? me.defaultCompanyId ?? me.companies[0]?.id ?? '');
  const [closed, setClosed] = useState(false);
  const [form, setForm] = useState<Form | null>(null);
  const [people, setPeople] = useState<ProjectRow | null>(null);
  const [tasksOf, setTasksOf] = useState<ProjectRow | null>(null);
  const list = <T extends ListRow>(kind: ListKind) => ({ queryKey: [...TS, 'list', kind, company], queryFn: ({ signal }: { signal: AbortSignal }) => timesheetsApi.list<T>(kind, company, signal), enabled: !!company && can(`${PERMISSION[kind]}.read`), retry: false });
  const clients = useQuery(list<ListRow>('clients'));
  const projects = useQuery(list<ProjectRow>('projects'));
  const tasks = useQuery(list<TaskRow>('project-tasks'));
  const may = (kind: ListKind, what: 'create' | 'update') => writable && can(`${PERMISSION[kind]}.${what}`);
  const clientName = (id: string | null) => { const c = clients.data?.find((x) => x.id === id); return c ? show.name(c.nameI18n) || c.code : ''; };
  const seen = <T extends ListRow>(rows: T[]) => rows.filter((r) => closed || r.isActive);
  const dates = (p: ProjectRow) => (p.firstDay || p.lastDay ? t('ts.week.name', { from: p.firstDay ? show.day(p.firstDay) : '…', to: p.lastDay ? show.day(p.lastDay) : '…' }) : t('ts.project.anyDay'));
  const add = (kind: ListKind, row: Form['row'] = {}) => may(kind, 'create') && company && <Button icon={<Plus size={18} aria-hidden="true" />} onPress={() => setForm({ kind, row })}>{t(`ts.new.${kind}`)}</Button>;
  const edit = (kind: ListKind, row: ListRow) => may(kind, 'update') && <Button variant="quiet" aria-label={t('ts.edit.of', { name: row.code })} onPress={() => setForm({ kind, row })}>{t('ts.edit')}</Button>;
  const taskCount = (p: ProjectRow) => t('ts.tasks', { count: (tasks.data ?? []).filter((k) => k.projectId === p.id && k.isActive).length });
  const chip = (row: ListRow) => <StatusChip status={row.isActive ? 'active' : 'inactive'} label={t(row.isActive ? 'ts.open' : 'ts.closed')} />;
  return (
    <div className="erp-stack">
      <div className="erp-ts-fields">
        {me.companies.length > 1 && <SelectField label={t('ts.company')} options={me.companies.map((c) => ({ id: c.id, label: show.name(c.name) || c.code }))} value={company} onChange={setCompany} />}
        <SwitchField label={t('ts.closed.show')} isSelected={closed} onChange={setClosed} />
      </div>
      <section className="erp-stack" aria-labelledby="ts-projects">
        <div className="erp-row"><h2 id="ts-projects">{t('ts.list.projects')}</h2>{add('projects', { openTo: 'everyone', billableDefault: false })}</div>
        <Answer query={projects}>{(rows) => (seen(rows).length === 0 ? <EmptyState title={t('ts.list.none')} /> : (
          <ScrollRegion label={t('ts.list.projects')}>
            <table className="erp-table">
              <caption className="erp-visually-hidden">{t('ts.list.projects')}</caption>
              <thead><tr>{(['code', 'name', 'client', 'days', 'who', 'status'] as const).map((c) => <th key={c} scope="col">{t(`ts.col.${c}`)}</th>)}<th scope="col"><span className="erp-visually-hidden">{t('ts.col.actions')}</span></th></tr></thead>
              <tbody>{seen(rows).map((p) => (
                <tr key={p.id}>
                  <th scope="row"><bdi className="erp-code">{p.code}</bdi></th><td><bdi>{show.name(p.nameI18n)}</bdi></td><td><bdi>{clientName(p.clientId)}</bdi></td><td>{dates(p)}</td>
                  <td>{t(`ts.openTo.${p.openTo}`)}</td><td>{chip(p)}</td>
                  <td><div className="erp-row">
                    {edit('projects', p)}
                    {tasks.isSuccess && <Button variant="quiet" aria-label={`${taskCount(p)}: ${p.code}`} onPress={() => setTasksOf(p)}>{taskCount(p)}</Button>}
                    {p.openTo === 'members' && <Button variant="quiet" aria-label={t('ts.people.of', { name: p.code })} onPress={() => setPeople(p)}>{t('ts.people')}</Button>}
                  </div></td>
                </tr>))}</tbody>
            </table>
          </ScrollRegion>))}</Answer>
      </section>
      <section className="erp-stack" aria-labelledby="ts-clients">
        <div className="erp-row"><h2 id="ts-clients">{t('ts.list.clients')}</h2>{add('clients')}</div>
        <Answer query={clients}>{(rows) => (seen(rows).length === 0 ? <EmptyState title={t('ts.list.none')} /> : <Simple caption={t('ts.list.clients')} rows={seen(rows)} chip={chip} edit={(r) => edit('clients', r)} />)}</Answer>
      </section>
      {tasksOf && !form && (
        <Dialog title={t('ts.tasks.of', { name: show.name(tasksOf.nameI18n) || tasksOf.code })} isOpen onOpenChange={(open) => { if (!open) setTasksOf(null); }} actions={(close) => <Button onPress={close}>{t('ts.done')}</Button>}>
          <div className="erp-row">{add('project-tasks', { projectId: tasksOf.id })}</div>
          <Answer query={tasks}>{(rows) => { const own = rows.filter((k) => k.projectId === tasksOf.id); return own.length === 0 ? <p>{t('ts.tasks.none')}</p> : <Simple caption={t('ts.col.task')} rows={own} chip={chip} edit={(r) => edit('project-tasks', r)} />; }}</Answer>
        </Dialog>)}
      {form && <Edit key={`${form.kind}${form.row.id ?? ''}`} form={form} company={company} clients={clients.data ?? []} onClose={() => setForm(null)} />}
      {people && <People project={people} mayChange={may('projects', 'update')} onClose={() => setPeople(null)} />}
    </div>
  );
}

function Simple({ caption, rows, chip, edit }: { caption: string; rows: ListRow[]; chip: (row: ListRow) => React.ReactNode; edit: (row: ListRow) => React.ReactNode }) {
  const { t } = useText();
  const show = useShow();
  return (
    <ScrollRegion label={caption}>
      <table className="erp-table">
        <caption className="erp-visually-hidden">{caption}</caption>
        <thead><tr>{(['code', 'name', 'status'] as const).map((c) => <th key={c} scope="col">{t(`ts.col.${c}`)}</th>)}<th scope="col"><span className="erp-visually-hidden">{t('ts.col.actions')}</span></th></tr></thead>
        <tbody>{rows.map((r) => <tr key={r.id}><th scope="row"><bdi className="erp-code">{r.code}</bdi></th><td><bdi>{show.name(r.nameI18n)}</bdi></td><td>{chip(r)}</td><td>{edit(r)}</td></tr>)}</tbody>
      </table>
    </ScrollRegion>
  );
}

const day = (iso: string | null | undefined): CalendarDate | null => (iso ? parseDate(iso) : null);

function Edit({ form: { kind, row }, company, clients, onClose }: { form: Form; company: string; clients: ListRow[]; onClose: () => void }) {
  const { t } = useText();
  const show = useShow();
  const toast = useToast();
  const words = useWords();
  const queryClient = useQueryClient();
  const [code, setCode] = useState(row.code ?? '');
  const [en, setEn] = useState(row.nameI18n?.en ?? '');
  const [ur, setUr] = useState(row.nameI18n?.ur ?? '');
  const [active, setActive] = useState(row.isActive ?? true);
  const option = useCallback((c: ListRow): Option => ({ id: c.id, label: show.name(c.nameI18n) || c.code, detail: c.code }), []); // eslint-disable-line react-hooks/exhaustive-deps -- the language changes with a new page
  const own = clients.find((c) => c.id === row.clientId);
  const [client, setClient] = useState<Option | null>(own ? option(own) : null);
  const [first, setFirst] = useState(day(row.firstDay));
  const [last, setLast] = useState(day(row.lastDay));
  const [openTo, setOpenTo] = useState<string>(row.openTo ?? 'everyone');
  const [billable, setBillable] = useState(row.billableDefault ?? false);
  const project = kind === 'projects';
  const search = useCallback((text: string) => Promise.resolve(clients.filter((c) => c.isActive || c.id === row.clientId).map(option).filter((o) => `${o.label} ${o.detail}`.toLocaleLowerCase().includes(text.trim().toLocaleLowerCase()))), [clients, option, row.clientId]);
  const save = useMutation({
    mutationFn: () => timesheetsApi.keep(kind, {
      ...row, companyId: row.companyId ?? company, code: code.trim(), nameI18n: { en: en.trim(), ...(ur.trim() ? { ur: ur.trim() } : {}) }, isActive: active,
      ...(project ? { clientId: client?.id ?? null, firstDay: first?.toString() ?? null, lastDay: last?.toString() ?? null, openTo: openTo as 'everyone', billableDefault: billable } : {}),
    }),
    onSuccess: async () => { toast.success(t('ts.kept')); await queryClient.invalidateQueries({ queryKey: [...TS, 'list'] }); onClose(); },
  });
  return (
    <Dialog title={t((row.id ? `ts.change.${kind}` : `ts.new.${kind}`) as MessageKey)} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => <><Button variant="quiet" onPress={close}>{t('ts.cancel')}</Button><Button variant="primary" isDisabled={!code.trim() || !en.trim()} isPending={save.isPending} onPress={() => save.mutate()}>{t('ts.keep')}</Button></>}>
      {save.isError && <Banner tone="danger">{words(save.error)}</Banner>}
      <TextField label={t('ts.col.code')} isCode isRequired maxLength={40} value={code} onChange={setCode} />
      <TextField label={t('ts.name.en')} isRequired maxLength={200} value={en} onChange={setEn} />
      <TextField label={t('ts.name.ur')} maxLength={200} value={ur} onChange={setUr} />
      {project && <>
        <ComboBoxField label={t('ts.project.client')} help={t('ts.project.client.help')} search={search} value={client} onChange={setClient} />
        <DateField label={t('ts.project.first')} value={first} onChange={(v) => setFirst(v ? parseDate(v.toString()) : null)} />
        <DateField label={t('ts.project.last')} value={last} onChange={(v) => setLast(v ? parseDate(v.toString()) : null)} />
        <RadioGroupField label={t('ts.col.who')} options={(['everyone', 'members'] as const).map((o) => ({ id: o, label: t(`ts.openTo.${o}`) }))} value={openTo} onChange={setOpenTo} />
        <CheckboxField label={t('ts.project.billable')} isSelected={billable} onChange={setBillable} />
      </>}
      {row.id && <CheckboxField label={t('ts.open.mark')} help={t('ts.open.help')} isSelected={active} onChange={setActive} />}
    </Dialog>
  );
}

function People({ project, mayChange, onClose }: { project: ProjectRow; mayChange: boolean; onClose: () => void }) {
  const { t } = useText();
  const show = useShow();
  const members = useQuery({ queryKey: [...TS, 'members', project.id], queryFn: ({ signal }) => timesheetsApi.members(project.id, signal), retry: false, gcTime: 0 });
  return (
    <Dialog title={t('ts.people.of', { name: show.name(project.nameI18n) || project.code })} isOpen onOpenChange={(open) => { if (!open) onClose(); }}>
      <Answer query={members} lines={3}>{(m) => <PeopleList members={m} mayChange={mayChange} onClose={onClose} />}</Answer>
    </Dialog>
  );
}

function PeopleList({ members, mayChange, onClose }: { members: Members; mayChange: boolean; onClose: () => void }) {
  const { t } = useText();
  const toast = useToast();
  const words = useWords();
  const queryClient = useQueryClient();
  const [people, setPeople] = useState<Member[]>(members.people);
  const [round, setRound] = useState(0);
  const find = useCallback(async (text: string, signal: AbortSignal): Promise<Option[]> => (text.trim().length < 2 ? []
    : (await employeesApi.list({ search: text.trim(), limit: 15 }, signal)).items.map((e) => ({ id: e.id, label: [e.person?.firstName, e.person?.lastName].filter(Boolean).join(' ') || e.employeeNo, detail: e.employeeNo }))), []);
  const same = useMemo(() => people.length === members.people.length && people.every((p) => members.people.some((m) => m.employmentId === p.employmentId)), [people, members]);
  const save = useMutation({
    mutationFn: () => timesheetsApi.setMembers(members.projectId, people.map((p) => p.employmentId), members.rowVersion),
    onSuccess: async () => { toast.success(t('ts.kept')); await queryClient.invalidateQueries({ queryKey: [...TS, 'list'] }); onClose(); },
  });
  return (
    <>
      {save.isError && <Banner tone="danger">{words(save.error)}</Banner>}
      {mayChange && <ComboBoxField key={round} label={t('ts.people.add')} search={find} value={null}
        onChange={(o) => { if (o) { setPeople((all) => (all.some((p) => p.employmentId === o.id) ? all : [...all, { employmentId: o.id, employeeNo: o.detail ?? '', name: o.label }])); setRound((n) => n + 1); } }} />}
      {people.length === 0 ? <p>{t('ts.people.none')}</p> : (
        <ul>{people.map((p) => (
          <li key={p.employmentId}><bdi>{p.employeeNo}</bdi> <bdi>{p.name}</bdi>{mayChange && <Button variant="quiet" aria-label={t('ts.people.remove.of', { name: p.employeeNo })} onPress={() => setPeople((all) => all.filter((x) => x !== p))}>{t('ts.people.remove')}</Button>}</li>))}</ul>)}
      {mayChange && <div className="erp-dialog-actions"><Button variant="primary" isDisabled={same} isPending={save.isPending} onPress={() => save.mutate()}>{t('ts.keep')}</Button></div>}
    </>
  );
}
