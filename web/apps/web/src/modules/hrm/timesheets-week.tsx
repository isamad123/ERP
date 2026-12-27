// My week (slice S1.90; FR-HRM-ATT-22, FR-XM-05): the person's own hours per day, project, task and billable mark. The grid is written with the keyboard alone (arrow keys between cells, F2 for the
// note of a cell); it is saved as a whole, so a refusal of the server stands at its cell. A sent week can be taken back while it waits; an approved one is corrected by a new version.
import { useCallback, useEffect, useMemo, useRef, useState, type KeyboardEvent, type RefObject } from 'react';
import { useBlocker, useLocation, useSearchParams, type Location } from 'react-router';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { ChevronLeft, ChevronRight, Trash2 } from 'lucide-react';
import type { DateValue } from 'react-aria-components';
import { Banner, Button, CheckboxField, ComboBoxField, DateField, Dialog, EmptyState, IconButton, ScrollRegion, SelectField, Skeleton, TextAreaField, TextField, useToast, type Option } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { ApiProblem, CANCELLED } from '../../api/client';
import { timesheetsApi, type MyWeekView, type SheetDay, type SheetProject } from '../../api/timesheets';
import { useShell } from '../../shell/context';
import { addDays, copyWeek, EMPTY, entriesOf, mayEnter, minutesOf, hoursText, newRow, problemsOf, refusalsOf, rowsOf, sum, written, type Cell, type GridRow } from './timesheets-model';
import { Answer, AttendanceRow, DayHeads, LineName, SheetChip, TS, useShow, useWords, WeekTable } from './timesheets-table';

const today = (timeZone: string) => new Intl.DateTimeFormat('en-CA', { timeZone, year: 'numeric', month: '2-digit', day: '2-digit' }).format(new Date());

/** Whether an address leads to the week on show: any day of it, its employment named or left to the server, which takes the first (R-2799). */
const shows = (view: MyWeekView | undefined, day: string, person: string | undefined) =>
  !!view && day >= view.weekStart && day <= view.weekEnd && (person ?? view.employments[0]?.id) === view.employmentId;

export function MyWeek() {
  const { t } = useText();
  const { me } = useShell();
  const show = useShow();
  const words = useWords();
  const [params, setParams] = useSearchParams();
  const at = useLocation();
  const dayOf = (q: URLSearchParams) => /^\d{4}-\d{2}-\d{2}$/.exec(q.get('week') ?? '')?.[0] ?? today(me.timeZone);
  const day = useMemo(() => dayOf(params), [at.key]); // eslint-disable-line react-hooks/exhaustive-deps -- "today" is the day the page was opened: midnight never takes a week away while it is written
  const person = params.get('person') ?? undefined;
  // The same week under another address (`/timesheets`, `?week=` with any of its days) stays as it was read, with what was typed; anything else is read anew.
  const [read, setRead] = useState({ day, person });
  const key = [...TS, 'mine', read.day, read.person ?? ''];
  const week = useQuery({ queryKey: key, queryFn: ({ signal }) => timesheetsApi.mine(read.day, read.person, signal), retry: false });
  if ((read.day !== day || read.person !== person) && !shows(week.data, day, person)) setRead({ day, person });
  // The router changes the page a moment after the button: until then this week gives way to "loading", so nothing is typed into a week that is about to go. `left` is the visit being left, until
  // the move is carried out, so the page never waits for a week that is already there.
  const [left, setLeft] = useState<string | null>(null);
  const moving = left === at.key;
  useEffect(() => setLeft(null), [at.key]); // the browser's Back button returns to the same visit
  const go = (to: string, who = person) => {
    if (!shows(week.data, to, who)) setLeft(at.key);
    setParams({ week: to, ...(who ? { person: who } : {}) });
  };
  const stays = (to: Location) => {
    const q = new URLSearchParams(to.search);
    return to.pathname === at.pathname && (q.get('tab') ?? 'mine') === 'mine' && shows(week.data, dayOf(q), q.get('person') ?? undefined);
  };
  const [choosing, setChoosing] = useState(false);
  const view = moving ? undefined : week.data;
  // Sending, taking back, correcting and giving up take the pressed button away; the keyboard goes on at the first open cell, or at what can be done with the week now (R-2796).
  const place = useRef<HTMLDivElement>(null);
  const moved = useRef(false);
  useEffect(() => {
    if (!moved.current) return;
    moved.current = false;
    place.current?.querySelector<HTMLElement>('input[data-cell]:enabled, .erp-ts-steps button')?.focus();
  }, [view]);
  if (week.error instanceof ApiProblem && week.error.status === 409) return <EmptyState title={t('ts.mine.none')}>{words(week.error)}</EmptyState>;
  return (
    <div className="erp-stack" ref={place}>
      <div className="erp-row">
        <IconButton label={t('ts.week.previous')} icon={<ChevronLeft className="erp-mirror" size={18} aria-hidden="true" />} isDisabled={!view} onPress={() => { if (view) go(addDays(view.weekStart, -1)); }} />
        <h2 aria-live="polite">{view ? t('ts.week.name', { from: show.day(view.weekStart), to: show.day(view.weekEnd) }) : t('ts.week.loading')}</h2>
        <IconButton label={t('ts.week.next')} icon={<ChevronRight className="erp-mirror" size={18} aria-hidden="true" />} isDisabled={!view} onPress={() => { if (view) go(addDays(view.weekEnd, 1)); }} />
        <Button variant="quiet" onPress={() => go(today(me.timeZone))}>{t('ts.week.this')}</Button>
        <Button variant="quiet" onPress={() => setChoosing(true)}>{t('ts.week.choose')}</Button>
        {view?.sheet && <SheetChip status={view.sheet.status} />}
        {view && view.employments.length > 1 && <SelectField label={t('ts.employment')} options={view.employments.map((e) => ({ id: e.id, label: e.employeeNo }))} value={view.employmentId} onChange={(id) => go(day, id)} />}
      </div>
      {moving && <Skeleton lines={6} />}
      <div hidden={moving}>
        <Answer query={week}>{(v) => <Week key={`${v.weekStart}|${v.employmentId}|${v.sheet?.versionNo ?? 1}`} view={v} queryKey={key} moved={moved} stays={stays} onLeave={(yes) => setLeft(yes ? at.key : null)} />}</Answer>
      </div>
      {choosing && <ChooseWeek onClose={() => setChoosing(false)} onChosen={(d) => { setChoosing(false); go(d); }} />}
    </div>
  );
}

function ChooseWeek({ onClose, onChosen }: { onClose: () => void; onChosen: (day: string) => void }) {
  const { t } = useText();
  const [day, setDay] = useState<DateValue | null>(null);
  const [unfinished, setUnfinished] = useState(false);
  return (
    <Dialog title={t('ts.week.choose')} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => <><Button variant="quiet" onPress={close}>{t('ts.cancel')}</Button><Button variant="primary" isDisabled={!day || unfinished} onPress={() => { if (day) onChosen(day.toString()); }}>{t('ts.week.open')}</Button></>}>
      <DateField label={t('ts.week.day')} value={day} onChange={setDay} onUnfinished={setUnfinished} />
    </Dialog>
  );
}

/** What the week lets its person do: write it, take it back, or correct it. */
function Week({ view, queryKey, moved, stays, onLeave }: { view: MyWeekView; queryKey: unknown[]; moved: RefObject<boolean>; stays: (to: Location) => boolean; onLeave: (yes: boolean) => void }) {
  const { t } = useText();
  const { writable } = useShell();
  const toast = useToast();
  const words = useWords();
  const client = useQueryClient();
  const [correcting, setCorrecting] = useState(false);
  const { sheet } = view;
  const fresh = async (next?: MyWeekView, stay = false) => {
    moved.current = !stay;
    if (next) client.setQueryData(queryKey, next);
    else await client.refetchQueries({ queryKey, exact: true });
    void client.invalidateQueries({ queryKey: [...TS, 'sent'] });
  };
  const back = useMutation({ mutationFn: () => timesheetsApi.withdraw(sheet?.instanceId ?? ''), onSuccess: async () => { await fresh(); toast.success(t('ts.back.done')); } });
  const giveUp = useMutation({
    // A correction that was given back still has its request: it ends first.
    mutationFn: async () => { if (sheet?.instanceId) await timesheetsApi.withdraw(sheet.instanceId); return timesheetsApi.giveUp(view.weekStart, view.employmentId); },
    onSuccess: async (next) => { await fresh(next); toast.success(t('ts.giveUp.done')); },
  });
  const problem = back.error ?? giveUp.error;
  const draft = !sheet || sheet.status === 'draft';
  const open = view.enabled && writable;
  return (
    <div className="erp-stack">
      {!view.enabled && <Banner tone="info" title={t('ts.off')}>{t('ts.off.body')}</Banner>}
      {problem && !(problem instanceof ApiProblem && problem.key === CANCELLED) && <Banner tone="danger">{words(problem)}</Banner>}
      {sheet?.correctionReason && <Banner tone="info" title={t('ts.correction.title', { no: sheet.versionNo })}><bdi dir="auto">{sheet.correctionReason}</bdi></Banner>}
      {draft && sheet?.returnNote && <Banner tone="warning" title={t('ts.returned')}><bdi dir="auto">{sheet.returnNote}</bdi></Banner>}
      {draft && open ? <Grid view={view} stays={stays} onLeave={onLeave} onSaved={(next, sent) => { void fresh(next, !sent); }} />
        : sheet ? <WeekTable week={{ ...view, sheet }} /> : view.enabled && <EmptyState title={t('ts.week.none')} />}
      {open && sheet && (
        <div className="erp-row erp-ts-steps">
          {sheet.status === 'submitted' && sheet.instanceId && <Button isPending={back.isPending} onPress={() => back.mutate()}>{t('ts.back')}</Button>}
          {sheet.status === 'approved' && <Button onPress={() => setCorrecting(true)}>{t('ts.correct')}</Button>}
          {sheet.status === 'draft' && sheet.versionNo > 1 && <Button variant="quiet" isPending={giveUp.isPending} onPress={() => giveUp.mutate()}>{t('ts.giveUp')}</Button>}
        </div>)}
      {correcting && <Correct view={view} onClose={() => setCorrecting(false)} onOpened={(next) => { setCorrecting(false); void fresh(next); }} />}
    </div>
  );
}

function Correct({ view, onClose, onOpened }: { view: MyWeekView; onClose: () => void; onOpened: (next: MyWeekView) => void }) {
  const { t } = useText();
  const words = useWords();
  const [reason, setReason] = useState('');
  const start = useMutation({ mutationFn: () => timesheetsApi.correct(view.weekStart, view.employmentId, reason.trim()), onSuccess: onOpened });
  return (
    <Dialog title={t('ts.correct')} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => <><Button variant="quiet" onPress={close}>{t('ts.cancel')}</Button><Button variant="primary" isDisabled={!reason.trim()} isPending={start.isPending} onPress={() => start.mutate()}>{t('ts.correct.start')}</Button></>}>
      {start.isError && <Banner tone="danger">{words(start.error)}</Banner>}
      <p>{t('ts.correct.body')}</p>
      <TextAreaField label={t('ts.correct.reason')} isRequired maxLength={500} value={reason} onChange={setReason} />
    </Dialog>
  );
}

/** The grid being written. It starts from what was read and stays as typed until it is saved or read again on request; another window that saved in between is refused by the version. */
function Grid({ view, stays, onLeave, onSaved }: { view: MyWeekView; stays: (to: Location) => boolean; onLeave: (yes: boolean) => void; onSaved: (next: MyWeekView, sent: boolean) => void }) {
  const { t, server } = useText();
  const show = useShow();
  const words = useWords();
  const toast = useToast();
  const { days, projects, limits } = view;
  const start = useMemo(() => rowsOf(view.sheet?.entries ?? [], projects), []); // eslint-disable-line react-hooks/exhaustive-deps -- the grid's own state from here on
  const [rows, setRows] = useState<GridRow[]>(start);
  const [base, setBase] = useState({ text: written(start), version: view.sheet?.rowVersion ?? null });
  const [at, setAt] = useState<{ row: string; date: string } | null>(null);
  const [writing, setWriting] = useState<string | null>(null);
  const [refused, setRefused] = useState<Map<string, string>>(new Map());
  const [told, setTold] = useState<string | null>(null);
  const root = useRef<HTMLDivElement>(null);
  const bar = useRef<HTMLDivElement>(null);
  // Where the keyboard goes on once a row was added or removed (R-2796).
  const next = useRef<(() => HTMLElement | null | undefined) | null>(null);
  useEffect(() => {
    next.current?.()?.focus();
    next.current = null;
  }, [rows]);
  // What stands in the draft or in the approved version may stay or shrink on a project that has closed (R-2729).
  const standing = useMemo(() => new Set([...(view.sheet?.entries ?? []), ...(view.before ?? [])].map((e) => `${e.projectId}|${e.taskId ?? ''}|${e.date}`)), [view]);
  const dirty = written(rows) !== base.text;

  const problems = problemsOf(rows);
  for (const [k, v] of refused) if (!problems.has(k)) problems.set(k, v);
  // A correction may keep or shrink what was approved above a limit set since (R-2797).
  const approved = (date?: string) => (view.before ?? []).reduce((n, e) => (date === undefined || e.date === date ? n + e.minutes : n), 0);
  for (const d of days) if (limits.dayMinutes !== null && sum(rows, d.date) > Math.max(limits.dayMinutes, approved(d.date))) problems.set(`@${d.date}`, 'errors.hrm.timesheet.day_limit');
  if (limits.weekMinutes !== null && sum(rows) > Math.max(limits.weekMinutes, approved())) problems.set('', 'errors.hrm.timesheet.week_limit');
  if (writing) problems.delete(writing); // not while it is being typed

  const project = (id: string) => projects.find((p) => p.id === id);
  const title = (row: GridRow) => {
    const p = project(row.projectId);
    const task = p?.tasks.find((k) => k.id === row.taskId);
    return [p ? show.name(p.name) || p.code : t('ts.unknown'), task ? show.name(task.name) || task.code : ''].filter(Boolean).join(', ');
  };
  const say = (key: string) => (key.startsWith('ts.') ? t(key as MessageKey) : server(key) ?? t('ts.error'));
  const where = (id: string) => {
    const [row, date] = id.split('@');
    const found = rows.find((r) => r.key === row);
    return [found ? title(found) : '', date ? show.long(date) : ''].filter(Boolean).join(', ');
  };

  const save = useMutation({
    mutationFn: async (submit: boolean) => {
      const { entries, cells } = entriesOf(rows);
      try {
        return await timesheetsApi.save(view.weekStart, { employmentId: view.employmentId, rowVersion: base.version, entries, submit });
      } catch (error) {
        if (error instanceof ApiProblem && Object.keys(error.fieldErrors).length > 0) setRefused(refusalsOf(error.fieldErrors, cells));
        throw error;
      }
    },
    onSuccess: (next, submit) => {
      setBase({ text: written(rows), version: next.sheet?.rowVersion ?? null });
      setRefused(new Map());
      if (!submit && bar.current?.contains(document.activeElement)) bar.current.focus(); // "Save draft" is switched off now: the next Tab leads to its neighbours, not to the top of the page
      onSaved(next, submit);
      toast.success(t(submit ? 'ts.sent' : 'ts.saved'));
    },
  });
  const read = useMutation({
    mutationFn: () => timesheetsApi.mine(view.weekStart, view.employmentId),
    onSuccess: (next) => {
      const stored = rowsOf(next.sheet?.entries ?? [], next.projects);
      setRows(stored);
      setBase({ text: written(stored), version: next.sheet?.rowVersion ?? null });
      setRefused(new Map());
      save.reset();
      onSaved(next, true);
    },
    onError: (error) => toast.error(words(error)),
  });
  const stale = save.error instanceof ApiProblem && save.error.status === 409;
  const ask = async (submit: boolean): Promise<boolean> => {
    setTold(null);
    if (problemsOf(rows).size > 0) {
      setTold(t('ts.fix'));
      window.setTimeout(() => root.current?.querySelector<HTMLElement>('[aria-invalid="true"]')?.focus(), 0);
      return false;
    }
    return save.mutateAsync(submit).then(() => true, () => false);
  };

  // Leaving with hours that are not saved asks first, whatever the way out (FR-ADM-UXA-05); the same week under another address is no way out (R-2799).
  const blocker = useBlocker(({ nextLocation }) => {
    const asks = dirty && !stays(nextLocation);
    if (asks) onLeave(false); // the week stays on show behind the question
    return asks;
  });
  const leave = () => { onLeave(true); blocker.proceed?.(); };
  useEffect(() => {
    if (!dirty) return;
    const warn = (event: BeforeUnloadEvent) => event.preventDefault();
    window.addEventListener('beforeunload', warn);
    return () => window.removeEventListener('beforeunload', warn);
  }, [dirty]);

  const change = (key: string, date: string, patch: Partial<Cell>) => {
    setRows((all) => all.map((r) => (r.key === key ? { ...r, cells: { ...r.cells, [date]: { ...(r.cells[date] ?? EMPTY), ...patch } } } : r)));
    if (refused.size > 0) setRefused((m) => new Map([...m].filter(([k]) => k !== `${key}@${date}` && k !== `@${date}` && k !== '')));
  };
  const cellAt = (r: number, d: number) => root.current?.querySelector<HTMLInputElement>(`[data-cell="${r}:${d}"]`);
  const move = (event: KeyboardEvent<HTMLInputElement>, r: number, d: number) => {
    const input = event.currentTarget;
    const whole = input.selectionStart === 0 && input.selectionEnd === input.value.length; // left and right move only when no caret stands in the text
    const side = getComputedStyle(input.closest('table') ?? input).direction === 'rtl' ? -1 : 1;
    const step = { ArrowUp: [-1, 0], ArrowDown: [1, 0], Enter: [1, 0], ...(whole ? { ArrowLeft: [0, -side], ArrowRight: [0, side] } : {}) }[event.key] as [number, number] | undefined;
    if (event.key === 'F2') { event.preventDefault(); root.current?.querySelector<HTMLInputElement>('.erp-ts-note input')?.focus(); return; }
    if (!step) return;
    event.preventDefault();
    for (let [y, x] = [r + step[0], d + step[1]]; y >= 0 && y < rows.length && x >= 0 && x < days.length; y += step[0], x += step[1]) {
      const next = cellAt(y, x);
      if (next && !next.disabled) { next.focus(); return; }
    }
  };

  const copy = useMutation({
    mutationFn: () => timesheetsApi.mine(addDays(view.weekStart, -1), view.employmentId),
    onSuccess: (last) => {
      const done = copyWeek(rows, last, view);
      setRows(done.rows);
      toast.success(`${t('ts.copy.done', { count: done.copied })}${done.left > 0 ? ` ${t('ts.copy.left', { count: done.left })}` : ''}`);
    },
    onError: (error) => toast.error(words(error)),
  });

  const add = (line: { projectId: string; taskId: string | null; billable: boolean }) => {
    next.current = () => root.current?.querySelector<HTMLElement>(`[data-cell^="${rows.length}:"]:enabled`) ?? removers()?.[rows.length];
    setRows([...rows, newRow(rows, rows.some((r) => r.projectId === line.projectId && r.taskId === line.taskId && r.billable === line.billable) ? { ...line, billable: !line.billable } : line)]);
  };
  const removers = () => root.current?.querySelectorAll<HTMLElement>('.erp-ts-table tbody td:last-child button');
  const remove = (r: number) => {
    next.current = () => removers()?.[r] ?? root.current?.querySelector<HTMLElement>('.erp-ts-fields input') ?? bar.current;
    setRows(rows.filter((_, i) => i !== r));
  };

  const noteRow = at && rows.find((r) => r.key === at.row);
  const total = sum(rows);
  return (
    <div className="erp-stack" ref={root}>
      <p className="erp-muted">{t('ts.grid.help')}</p>
      {told && <Banner tone="danger">{told}</Banner>}
      {save.isError && !told && !(save.error instanceof ApiProblem && save.error.key === CANCELLED) && (
        <Banner tone="danger" {...(stale ? { action: <Button variant="secondary" isPending={read.isPending} onPress={() => read.mutate()}>{t('ts.read')}</Button> } : {})}>{refused.size > 0 ? t('ts.fix') : words(save.error)}</Banner>)}
      {rows.length === 0 ? <EmptyState title={t('ts.grid.empty')}>{projects.some((p) => p.bookable) ? t('ts.grid.empty.body') : t('ts.grid.noProjects')}</EmptyState> : (
        <ScrollRegion label={t('ts.week.table')}>
          <table className="erp-table erp-ts-table">
            <caption className="erp-visually-hidden">{t('ts.week.table')}</caption>
            <thead><tr><th scope="col">{t('ts.col.project')}</th><th scope="col">{t('ts.col.billable')}</th><DayHeads days={days} /><th scope="col">{t('ts.col.total')}</th><th scope="col"><span className="erp-visually-hidden">{t('ts.col.actions')}</span></th></tr></thead>
            <tbody>
              {rows.map((row, r) => (
                <tr key={row.key}>
                  <th scope="row"><LineName project={project(row.projectId)} taskId={row.taskId} /></th>
                  <td><CheckboxField label={t('ts.billable')} isSelected={row.billable} onChange={(billable) => setRows((all) => all.map((x) => (x.key === row.key ? { ...x, billable } : x)))} /></td>
                  {days.map((d, c) => <GridCell key={d.date} row={row} day={d} place={`${r}:${c}`} name={title(row)} problem={problems.has(`${row.key}@${d.date}`)}
                    enabled={mayEnter(project(row.projectId), row.taskId, d) || standing.has(`${row.projectId}|${row.taskId ?? ''}|${d.date}`) || !!row.cells[d.date]?.text}
                    onFocus={() => { setAt({ row: row.key, date: d.date }); setWriting(`${row.key}@${d.date}`); }}
                    onChange={(text) => change(row.key, d.date, { text })}
                    onLeave={() => { setWriting(null); const m = minutesOf(row.cells[d.date]?.text ?? ''); if (m !== undefined && row.cells[d.date]) change(row.key, d.date, { text: m === null ? '' : hoursText(m) }); }}
                    onKeyDown={(e) => move(e, r, c)} />)}
                  <td>{show.hours(sum([row]))}</td>
                  <td><IconButton label={t('ts.row.remove', { row: title(row) })} icon={<Trash2 size={18} aria-hidden="true" />} onPress={() => remove(r)} /></td>
                </tr>))}
            </tbody>
            <tfoot>
              <tr>
                <th scope="row" colSpan={2}>{t('ts.col.total')}</th>
                {days.map((d) => <td key={d.date} className={problems.has(`@${d.date}`) ? 'erp-ts-over' : undefined}>{show.hours(sum(rows, d.date))}</td>)}
                <td className={problems.has('') ? 'erp-ts-over' : undefined}><strong>{show.hours(total)}</strong></td><td />
              </tr>
              {view.attendanceShown && <AttendanceRow days={days} before={2} after={1} />}
            </tfoot>
          </table>
        </ScrollRegion>)}
      <div role="status">{problems.size > 0 && (
        <ul className="erp-ts-problems">{[...problems].map(([id, key]) => <li key={id} id={`ts-p-${id}`}>{[where(id), say(key)].filter(Boolean).join(': ')}</li>)}</ul>)}</div>
      {rows.length > 0 && (
        <p>{t('ts.billable.sum', { hours: show.hours(sum(rows.filter((r) => r.billable))) })}
          {(limits.dayMinutes !== null || limits.weekMinutes !== null) && <> {[limits.dayMinutes !== null ? t('ts.limit.day', { hours: show.hours(limits.dayMinutes) }) : '', limits.weekMinutes !== null ? t('ts.limit.week', { hours: show.hours(limits.weekMinutes) }) : ''].filter(Boolean).join(' ')}</>}</p>)}
      {noteRow && at && (
        <div className="erp-ts-note" onKeyDown={(e) => { if (e.key === 'Escape') cellAt(rows.indexOf(noteRow), days.findIndex((d) => d.date === at.date))?.focus(); }} role="presentation">
          <TextField label={t('ts.note.of', { cell: `${title(noteRow)}, ${show.long(at.date)}` })} maxLength={500} value={noteRow.cells[at.date]?.note ?? ''} onChange={(note) => change(noteRow.key, at.date, { note })} />
        </div>)}
      <AddRow projects={projects} onAdd={add} />
      <div className="erp-row" ref={bar} tabIndex={-1}>
        <Button variant="quiet" isPending={copy.isPending} onPress={() => copy.mutate()}>{t('ts.copy')}</Button>
        <Button isDisabled={!dirty} isPending={save.isPending && !save.variables} onPress={() => { void ask(false); }}>{t('ts.save')}</Button>
        <Button variant="primary" isDisabled={total === 0 && (view.sheet?.versionNo ?? 1) === 1} isPending={save.isPending && save.variables} onPress={() => { void ask(true); }}>{t('ts.send')}</Button>
        {dirty && <span className="erp-muted">{t('ts.unsaved')}</span>}
      </div>
      {blocker.state === 'blocked' && (
        <Dialog role="alertdialog" title={t('ts.leave')} isOpen onOpenChange={(open) => { if (!open) blocker.reset(); }}
          actions={() => (<>
            <Button variant="quiet" onPress={() => blocker.reset()}>{t('ts.leave.stay')}</Button>
            <Button onPress={leave}>{t('ts.leave.drop')}</Button>
            <Button variant="primary" isPending={save.isPending} onPress={() => { void ask(false).then((ok) => (ok ? leave() : blocker.reset())); }}>{t('ts.leave.save')}</Button>
          </>)}>
          <p>{t('ts.leave.body')}</p>
        </Dialog>)}
    </div>
  );
}

function GridCell({ row, day, place, name, enabled, problem, onFocus, onChange, onLeave, onKeyDown }: {
  row: GridRow; day: SheetDay; place: string; name: string; enabled: boolean; problem: boolean; onFocus: () => void; onChange: (text: string) => void; onLeave: () => void; onKeyDown: (event: KeyboardEvent<HTMLInputElement>) => void;
}) {
  const { t } = useText();
  const show = useShow();
  const cell = row.cells[day.date] ?? EMPTY;
  const note = cell.note.trim() !== '';
  return (
    <td className="erp-ts-cell" data-note={note || undefined}>
      <input className="erp-input" dir="ltr" inputMode="decimal" autoComplete="off" data-cell={place} value={cell.text} disabled={!enabled} maxLength={6}
        aria-label={[name, show.long(day.date), note ? t('ts.note.has') : ''].filter(Boolean).join(', ')} aria-keyshortcuts="F2" aria-invalid={problem || undefined}
        aria-describedby={problem ? `ts-p-${row.key}@${day.date}` : undefined}
        onFocus={(e) => { e.currentTarget.select(); onFocus(); }} onChange={(e) => onChange(e.currentTarget.value)} onBlur={onLeave} onKeyDown={onKeyDown} />
    </td>
  );
}

function AddRow({ projects, onAdd }: { projects: readonly SheetProject[]; onAdd: (line: { projectId: string; taskId: string | null; billable: boolean }) => void }) {
  const { t } = useText();
  const show = useShow();
  const [chosen, setChosen] = useState<Option | null>(null);
  const [task, setTask] = useState('');
  const [round, setRound] = useState(0); // an empty field again after each row
  const search = useCallback((text: string): Promise<Option[]> => {
    const term = text.trim().toLocaleLowerCase();
    const options = projects.filter((p) => p.bookable).map((p) => ({ id: p.id, label: show.name(p.name) || p.code, detail: [p.code, p.clientName ? show.name(p.clientName) : ''].filter(Boolean).join(' · ') }));
    return Promise.resolve(options.some((o) => o.label.toLocaleLowerCase() === term) ? options : options.filter((o) => `${o.label} ${o.detail}`.toLocaleLowerCase().includes(term)));
  }, [projects]); // eslint-disable-line react-hooks/exhaustive-deps -- the language changes with a new page
  const project = projects.find((p) => p.id === chosen?.id);
  const tasks = project?.tasks.filter((k) => k.open) ?? [];
  if (!projects.some((p) => p.bookable)) return null;
  return (
    <div className="erp-ts-fields" role="group" aria-label={t('ts.add.group')}>
      <ComboBoxField key={round} label={t('ts.add.project')} search={search} value={chosen} onChange={(o) => { setChosen(o); setTask(''); }} />
      {tasks.length > 0 && <SelectField label={t('ts.add.task')} options={[{ id: '', label: t('ts.add.noTask') }, ...tasks.map((k) => ({ id: k.id, label: show.name(k.name) || k.code }))]} value={task} onChange={setTask} />}
      <Button isDisabled={!project} onPress={() => { if (project) { onAdd({ projectId: project.id, taskId: task || null, billable: project.billable }); setChosen(null); setTask(''); setRound((n) => n + 1); } }}>{t('ts.add')}</Button>
    </div>
  );
}
