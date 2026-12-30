// The windows of a roster that decide who gets a shift, copy it, hand it over and throw it away (gap part G25; FR-HRM-ATT-07; R-3780 to R-3784). The server decides everything; whom a planner may put on a roster is
// its answer (a manager reaches the direct team). A lost answer is "not known", never "not done": the roster is read again first (`app/answer.tsx`).
import { useState, type ReactNode } from 'react';
import { useQuery } from '@tanstack/react-query';
import { isEditableCustom, useCustomFields } from '@erp/engine';
import { Banner, Button, CheckboxField, Dialog, SelectField, TextField, useToast, type Option } from '@erp/ui';
import { formatDate, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { parseDate } from '@internationalized/date';
import { grades as gradeApi, type Roster } from '@erp/generated/api/hrm';
import { useAnswerWords, useChange, type Change } from '../../app/answer';
import { everyPage } from '../../api/every-page';
import { rosterApi, type RosterAssign } from '../../api/rosters';
import { useShell } from '../../shell/context';
import { EmployeePicker, IsoDateField, nameOf } from '../hr/employee-pickers';
import { RecordPicker } from '../organization/org-record-picker';
import { useUnitList } from './performance-pickers';
import './rosters-messages';

/** First and last day of the copy of a roster, as the server works them out (`RosterPeriods.Next`): whole months stay whole months, anything else keeps its number of days. */
export function nextPeriod(start: string, end: string): { start: string; end: string } {
  const [first, last] = [parseDate(start), parseDate(end)];
  const next = last.add({ days: 1 });
  if (first.day === 1 && next.day === 1) {
    const months = (last.year - first.year) * 12 + last.month - first.month + 1;
    return { start: next.toString(), end: next.add({ months }).subtract({ days: 1 }).toString() };
  }
  return { start: next.toString(), end: next.add({ days: last.compare(first) }).toString() };
}

/** Sends a change of the roster once, says what the answer was and reads the roster again. */
export function useRosterChange(refresh: () => Promise<unknown>): Change {
  const { t } = useText();
  return useChange(useAnswerWords(t('ros.error.generic')), refresh);
}

function Window({ title, change, send, ready, label, danger, onClose, children }: { title: string; change: Change; send: () => void; ready: boolean; label: string; danger?: boolean; onClose: () => void; children: ReactNode }) {
  const { t } = useText();
  return (
    <Dialog title={title} isOpen onOpenChange={(open) => { if (!open && !change.busy) onClose(); }}
      actions={(close) => (<><Button variant="quiet" isDisabled={change.busy} onPress={close}>{t('ros.cancel')}</Button>
        <Button variant={danger ? 'danger' : 'primary'} isPending={change.busy} isDisabled={!ready} onPress={send}>{label}</Button></>)}>
      {change.problem && <Banner tone="danger">{change.problem}</Banner>}
      {children}
    </Dialog>
  );
}

const TARGETS = ['everyone', 'people', 'unit', 'grade', 'field'] as const;
type Target = (typeof TARGETS)[number];

/** Gives a shift to everyone, to people chosen one by one, to a department, a grade or the people with one value of an extra field. On a published roster it adds whoever has no day yet, with a reason. */
export function AssignDialog({ roster, shifts, onClose, refresh }: { roster: Roster; shifts: { id: string; code: string; nameI18n: Record<string, string> }[]; onClose: () => void; refresh: () => Promise<void> }) {
  const { t } = useText();
  const { can } = useShell();
  const { locale } = useLocaleSettings();
  const toast = useToast();
  const change = useRosterChange(refresh);
  const published = roster.status === 'published';
  const [shift, setShift] = useState('');
  const [target, setTarget] = useState<Target>(published ? 'people' : 'everyone');
  const [people, setPeople] = useState<Option[]>([]);
  const [unit, setUnit] = useState('');
  const [sections, setSections] = useState(true);
  const [grade, setGrade] = useState('');
  const [key, setKey] = useState('');
  const [value, setValue] = useState('');
  const [from, setFrom] = useState(roster.periodStart);
  const [to, setTo] = useState(roster.periodEnd);
  const [weeklyOff, setWeeklyOff] = useState(true);
  const [replace, setReplace] = useState(false);
  const [reason, setReason] = useState('');
  const lang = locale === 'ur' ? 'ur' : 'en';
  const { units } = useUnitList(roster.companyId, can('org.org_units.read'));
  const gradeList = useQuery({ queryKey: ['hrm', 'pick', 'grades', roster.companyId], enabled: can('hrm.grades.read'), queryFn: () => everyPage((page) => gradeApi.list({ companyId: roster.companyId, isActive: true, sort: 'code', ...page })) });
  const grades = (gradeList.data ?? []).map((g) => ({ id: g.id, label: nameOf((g as { nameI18n?: Record<string, string> }).nameI18n, lang, g.code), detail: g.code }));
  // Extra fields with one value that can be typed or chosen; a field the person may only see hidden is no way to find people (the server asks the same).
  const fields = (useCustomFields('hrm.employments', roster.companyId, true).data ?? []).filter((f) => (isEditableCustom(f) || f.access === 'readonly') && !f.retired && ['choice', 'bool', 'text', 'number'].includes(f.dataType));
  const field = fields.find((f) => f.fieldKey === key);
  const values = field?.dataType === 'bool' ? [{ id: 'true', label: t('ros.value.yes') }, { id: 'false', label: t('ros.value.no') }] : (field?.options ?? []).map((o) => ({ id: o.code, label: nameOf(o.label, lang, o.code) }));
  const typed = (): unknown => (field?.dataType === 'bool' ? value === 'true' : field?.dataType === 'number' ? Number(value) : value.trim());
  const offered = TARGETS.filter((x) => (x === 'unit' ? units.length > 0 : x === 'grade' ? grades.length > 0 : x === 'field' ? fields.length > 0 : true));
  const chosen: Partial<RosterAssign> | null = target === 'everyone' ? { everyone: true }
    : target === 'people' ? (people.length > 0 ? { employmentIds: people.map((p) => p.id) } : null)
      : target === 'unit' ? (unit ? { orgUnitId: unit, subUnits: sections } : null)
        : target === 'grade' ? (grade ? { gradeId: grade } : null)
          : field && value.trim() !== '' && (field.dataType !== 'number' || /^-?\d+$/.test(value.trim())) ? { customField: { key, value: typed() } } : null;
  const send = () => {
    if (!chosen) return;
    void change.run(() => rosterApi.assign(roster.id, { shiftId: shift, ...chosen, from, to, weeklyOff, replace, ...(published ? { reason: reason.trim() } : {}) }), async (r) => {
      await refresh();
      const left = ([['lockedDays', r.lockedDays], ['plannedElsewhere', r.plannedElsewhere], ['outsideEmployment', r.outsideEmployment], ['shiftNotInForce', r.shiftNotInForce], ['beforeGroup', r.beforeGroup], ['onLeave', r.onLeave]] as const).filter(([, n]) => n > 0).map(([k, n]) => t(`ros.assign.${k}`, { days: n }));
      toast.success([t(r.people === 0 ? 'ros.assign.nobody' : 'ros.assign.done', { people: r.people, created: r.created + r.replaced, kept: r.kept }), ...left, ...(r.ownLeftOut ? [t('ros.ownLeftOut')] : [])].join(' '));
      onClose();
    });
  };
  return (
    <Window title={t(published ? 'ros.assign.add' : 'ros.assign.title')} label={t('ros.save')} change={change} send={send} onClose={onClose} ready={!!shift && !!chosen && !!from && !!to && (!published || reason.trim() !== '')}>
      {published && <p>{t('ros.assign.published')}</p>}
      <SelectField label={t('ros.field.shift')} isRequired options={shifts.map((s) => ({ id: s.id, label: `${s.code} ${s.nameI18n[locale] ?? s.nameI18n.en ?? ''}`.trim() }))} value={shift} onChange={setShift} />
      <SelectField label={t('ros.assign.who')} help={t('ros.assign.who.help')} isRequired options={offered.map((x) => ({ id: x, label: t(x === 'everyone' ? 'ros.field.everyone' : `ros.assign.who.${x}` as MessageKey) }))} value={target} onChange={(v) => setTarget(v as Target)} />
      {target === 'people' && (<>
        <EmployeePicker key={people.length} label={t('ros.assign.person')} mode="employment" companyId={roster.companyId} value={null} onChange={(o) => { if (o) setPeople((all) => (all.some((p) => p.id === o.id) ? all : [...all, o])); }} />
        {people.length > 0 && <ul className="erp-list" aria-label={t('ros.assign.chosen')}>{people.map((p) => (
          <li key={p.id} className="erp-row"><bdi>{p.detail ? `${p.label} · ${p.detail}` : p.label}</bdi> <Button variant="quiet" aria-label={t('ros.assign.takeOut', { name: p.label })} onPress={() => setPeople((all) => all.filter((x) => x.id !== p.id))}>{t('ros.assign.out')}</Button></li>))}</ul>}
      </>)}
      {target === 'unit' && (<>
        <RecordPicker label={t('ros.assign.unit')} isRequired options={units} value={unit || null} onChange={setUnit} />
        <CheckboxField label={t('ros.assign.sections')} isSelected={sections} onChange={setSections} />
      </>)}
      {target === 'grade' && <RecordPicker label={t('ros.assign.grade')} isRequired options={grades} value={grade || null} onChange={setGrade} />}
      {target === 'field' && (<>
        <SelectField label={t('ros.assign.field')} isRequired options={fields.map((f) => ({ id: f.fieldKey, label: nameOf(f.label, lang, f.fieldKey) }))} value={key} onChange={(v) => { setKey(v); setValue(''); }} />
        {field && (values.length > 0 ? <SelectField label={t('ros.assign.value')} isRequired options={values} value={value} onChange={setValue} /> : <TextField label={t('ros.assign.value')} isRequired value={value} onChange={setValue} />)}
      </>)}
      <IsoDateField label={t('ros.field.from')} isRequired value={from} onChange={setFrom} />
      <IsoDateField label={t('ros.field.to')} isRequired value={to} onChange={setTo} />
      <CheckboxField label={t('ros.assign.weeklyOff')} isSelected={weeklyOff} onChange={setWeeklyOff} />
      <CheckboxField label={t('ros.field.replace')} isSelected={replace} onChange={setReplace} />
      {published && <TextField label={t('ros.field.reason')} help={t('ros.field.reason.help')} isRequired value={reason} onChange={setReason} />}
    </Window>
  );
}

/** Copies the roster to the period after it. Both dates are shown before and can be changed (R-3784). */
export function CopyDialog({ roster, onClose, refresh, onCopied }: { roster: Roster; onClose: () => void; refresh: () => Promise<void>; onCopied: (id: string) => void }) {
  const { t } = useText();
  const toast = useToast();
  const change = useRosterChange(refresh);
  const proposed = nextPeriod(roster.periodStart, roster.periodEnd);
  const [name, setName] = useState('');
  const [start, setStart] = useState(proposed.start);
  const [end, setEnd] = useState(proposed.end);
  const send = () => { void change.run(() => rosterApi.copyForward(roster.id, { ...(name.trim() ? { name: name.trim() } : {}), periodStart: start, periodEnd: end }), (r) => {
    // Nobody is missing from the copy without a word (R-3812).
    const left = [r.peopleLeftOut && t('ros.copy.peopleLeftOut', { people: r.peopleLeftOut }), r.skipped && t('ros.copy.skipped', { days: r.skipped }), r.shiftNotInForce && t('ros.assign.shiftNotInForce', { days: r.shiftNotInForce }), r.ownLeftOut && t('ros.ownLeftOut')];
    toast.success([t('ros.copy.done'), ...left.filter(Boolean)].join(' '));
    onCopied(r.id);
  }); };
  return (
    <Window title={t('ros.copy.title')} label={t('ros.save')} change={change} send={send} onClose={onClose} ready={!!start && !!end}>
      <TextField label={t('ros.field.name')} value={name} onChange={setName} maxLength={200} />
      <IsoDateField label={t('ros.change.first')} isRequired value={start} onChange={setStart} />
      <IsoDateField label={t('ros.change.last')} isRequired value={end} onChange={setEnd} help={t('ros.copy.help')} />
    </Window>
  );
}

/** A draft goes with all its days; it is in force for nobody. */
export function ThrowAwayDialog({ roster, onClose, refresh, onGone }: { roster: Roster; onClose: () => void; refresh: () => Promise<void>; onGone: () => void }) {
  const { t } = useText();
  const toast = useToast();
  const change = useRosterChange(refresh);
  return (
    <Window title={t('ros.throw.title')} label={t('ros.throw.open')} danger ready change={change} onClose={onClose}
      send={() => { void change.run(() => rosterApi.throwAway(roster.id, roster.rowVersion), () => { toast.success(t('ros.throw.done')); onGone(); }); }}>
      <p>{t('ros.throw.help', { name: roster.name })}</p>
    </Window>
  );
}

/** The planner's word to HR that the draft is done, for somebody who may not publish it; and the mark of it for everybody who opens the draft. */
export function ReadyButton({ roster, blocked, refresh }: { roster: Roster; blocked: boolean; refresh: () => Promise<void> }) {
  const { t } = useText();
  const { writable } = useShell();
  const toast = useToast();
  const change = useRosterChange(refresh);
  return (<>
    <Button variant="primary" isPending={change.busy} isDisabled={!writable || blocked || !!roster.readyAt} onPress={() => { void change.run(() => rosterApi.ready(roster.id, roster.rowVersion), async () => { await refresh(); toast.success(t('ros.ready.done')); }); }}>{t('ros.ready.open')}</Button>
    {change.problem && <Banner tone="danger">{change.problem}</Banner>}
  </>);
}

export function ReadyNote({ roster }: { roster: Roster }) {
  const { t } = useText();
  const { locale, timeZone, numbers } = useLocaleSettings();
  if (roster.status !== 'draft' || !roster.readyAt) return null;
  return <Banner tone="info">{t('ros.ready.since', { day: formatDate(roster.readyAt, locale === 'ur' ? 'ur' : 'en', timeZone, numbers) })}</Banner>;
}
