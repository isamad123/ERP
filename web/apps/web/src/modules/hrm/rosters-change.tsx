// Changing the name, unit and dates of a draft roster (slice S1.100 item 4; FR-HRM-ATT-07; R-3142, R-3145). The server decides everything: a published roster takes no such change, and unit and dates are
// fixed once the roster has days. What was typed stays until it is saved or put away. After an answer that never came nobody knows whether the change was made: the roster is read again and compared before
// anything is sent a second time. After somebody else's change the fields the person did not touch take the new values, and the next save names the new version.
import { useState } from 'react';
import { parseDate } from '@internationalized/date';
import { Banner, Button, DateField, Dialog, TextField, useToast } from '@erp/ui';
import type { Roster } from '@erp/generated/api/hrm';
import { useText } from '@erp/i18n';
import { ApiProblem, CANCELLED } from '../../api/client';
import { rosterApi, type RosterChange } from '../../api/rosters';
import { useUnitList } from './performance-pickers';
import './rosters-messages';
import { RecordPicker } from '../organization/org-record-picker';

const WHOLE = '__company';
type Field = 'name' | 'orgUnitId' | 'periodStart' | 'periodEnd';
type Form = Record<Field, string>;
const FIELDS: Field[] = ['name', 'orgUnitId', 'periodStart', 'periodEnd'];

const formOf = (r: Roster): Form => ({ name: r.name, orgUnitId: r.orgUnitId ?? WHOLE, periodStart: r.periodStart, periodEnd: r.periodEnd });
const HAS_DAYS = 'errors.hrm.roster.has_days';
const NOT_DRAFT = 'errors.hrm.roster.not_draft';

/** Only what differs from the roster as it was read; "the whole company" is said in words, because a missing unit means "keep it". */
export function changesOf(form: Form, saved: Form): RosterChange {
  return {
    ...(form.name === saved.name ? {} : { name: form.name }),
    ...(form.orgUnitId === saved.orgUnitId ? {} : form.orgUnitId === WHOLE ? { wholeCompany: true } : { orgUnitId: form.orgUnitId }),
    ...(form.periodStart === saved.periodStart && form.periodEnd === saved.periodEnd ? {} : { periodStart: form.periodStart, periodEnd: form.periodEnd }),
  };
}

/** No answer, or one that does not say what happened. A 4xx is always a refusal: nothing was changed. */
const isLost = (e: unknown, known: boolean) => !(e instanceof ApiProblem) || (e.key !== CANCELLED && (e.status === 0 || (e.status >= 500 && !(e.status === 503 && known))));

export function ChangeDialog({ roster, hasDays, refresh, onClose }: { roster: Roster; hasDays: boolean; refresh: () => Promise<void>; onClose: () => void }) {
  const { t, server } = useText();
  const toast = useToast();
  const { units, failed: unitsFailed, retry: loadUnits } = useUnitList(roster.companyId);
  const [base, setBase] = useState(roster);
  const [typed, setForm] = useState(() => formOf(roster));
  // Days may arrive while the dialog is open, seen by the page or told by the server's refusal: unit and dates then are what the roster has, and a changed name can still be saved.
  const [arrived, setArrived] = useState(false);
  const fixed = hasDays || arrived;
  const [reread, setReread] = useState(false); // the page behind may be older than what stands here
  const form: Form = fixed ? { ...formOf(base), name: typed.name } : typed;
  const [half, setHalf] = useState({ periodStart: false, periodEnd: false });
  const [errors, setErrors] = useState<Partial<Record<Field, string>>>({});
  const [said, setSaid] = useState<string | null>(null);
  const [doubt, setDoubt] = useState<{ wanted: Form; sent: Field[] } | null>(null); // what was sent and never answered, until the roster could be read again
  const [busy, setBusy] = useState(false);
  const set = (field: Field) => (value: string) => { setForm((f) => ({ ...f, [field]: value })); setErrors((e) => ({ ...e, [field]: undefined })); };
  const text = (key: string | undefined) => (key ? server(key) : null);
  const words = (keys: readonly string[]) => keys.map((k) => server(k) ?? t('ros.change.refused', { code: k })).join(' ');

  const done = async () => { toast.success(t('ros.change.done')); await refresh(); onClose(); };

  /** Reads the roster anew. Fields the person left alone follow it; what they changed stays. Answers null when it could not be read. */
  const readAgain = async (): Promise<Roster | null> => {
    try {
      const now = await rosterApi.read(base.id);
      const [before, after] = [formOf(base), formOf(now)];
      setForm((f) => Object.fromEntries(FIELDS.map((k) => [k, f[k] === before[k] ? after[k] : f[k]])) as Form);
      setBase(now);
      setReread(true);
      return now;
    } catch {
      return null;
    }
  };

  /** After a lost answer: is what was sent there now? Only this reading, never a guess, lets the person send again. What somebody else changed since does not count against it. */
  const settle = async (wanted: Form, sent: Field[]) => {
    const now = await readAgain();
    if (now && sent.every((f) => formOf(now)[f] === wanted[f])) { await done(); return; }
    setDoubt(now ? null : { wanted, sent });
    setSaid(now && now.status !== 'draft' ? words([NOT_DRAFT]) : t(now ? (now.rowVersion === base.rowVersion ? 'ros.change.notSaved' : 'ros.change.other') : 'ros.change.unknown'));
  };

  const save = async () => {
    if (doubt) { setBusy(true); await settle(doubt.wanted, doubt.sent); setBusy(false); return; }
    const wanted: Form = { ...form, name: form.name.trim() };
    const found: Partial<Record<Field, string>> = {};
    if (!wanted.name) found.name = text('errors.hrm.roster.name_required') ?? t('ros.change.unfinished');
    for (const f of ['periodStart', 'periodEnd'] as const) if (!fixed && (half[f] || !wanted[f])) found[f] = t('ros.change.unfinished');
    setErrors(found);
    setSaid(null);
    if (Object.keys(found).length > 0) return;
    const body = changesOf(wanted, formOf(base));
    // Nothing to change, nothing is sent. After a reading of its own the page behind shows an older roster: it is read again, and the person hears that this is what is saved.
    if (Object.keys(body).length === 0) { if (reread) await done(); else onClose(); return; }
    setBusy(true);
    try {
      await rosterApi.change(base.id, { ...body, rowVersion: base.rowVersion });
      await done();
      return;
    } catch (e) {
      const problem = e instanceof ApiProblem ? e : null;
      if (isLost(e, !!text(problem?.key))) await settle(wanted, FIELDS.filter((f) => wanted[f] !== formOf(base)[f]));
      else if (problem?.key === CANCELLED) setSaid(t(CANCELLED));
      else if (problem) {
        const fields = Object.entries(problem.fieldErrors);
        setErrors(Object.fromEntries(fields.filter(([k]) => FIELDS.includes(k as Field)).map(([k, keys]) => [k, words(keys)])));
        const rest = fields.filter(([k]) => !FIELDS.includes(k as Field)).map(([, keys]) => words(keys));
        if (problem.status === 409) {
          const now = await readAgain();
          // Published meanwhile raises the version as well, and the server looks at the version first: the word that helps is that it is no draft any more.
          if (now && now.status !== 'draft') rest.push(words([NOT_DRAFT]));
          else rest.push(words([problem.key]), ...(now && now.rowVersion !== base.rowVersion ? [t('ros.change.other')] : []));
        } else if (fields.length === 0) rest.push(words([problem.key]));
        if (fields.some(([, keys]) => keys.includes(HAS_DAYS))) { setArrived(true); await refresh(); }
        if (rest.length > 0) setSaid(rest.join(' '));
      }
    }
    setBusy(false);
  };

  const draft = base.status === 'draft';
  const locked = busy || !!doubt || !draft;
  const known = units.some((u) => u.id === form.orgUnitId);
  const options = [{ id: WHOLE, label: t('ros.change.whole') }, ...units, ...(known || form.orgUnitId === WHOLE ? [] : [{ id: form.orgUnitId, label: t('ros.change.present') }])];
  const day = (field: 'periodStart' | 'periodEnd', label: string) => (
    <DateField label={label} isRequired isDisabled={fixed || locked} value={form[field] ? parseDate(form[field]) : null} error={errors[field] ?? null}
      onChange={(v) => set(field)(v ? v.toString() : '')} onUnfinished={(is) => setHalf((h) => ({ ...h, [field]: is }))} />
  );
  return (
    <Dialog title={t('ros.change.title')} isOpen onOpenChange={(open) => { if (!open && !busy) { onClose(); void refresh(); } }}
      actions={(close) => (<>
        <Button variant="quiet" isDisabled={busy} onPress={close}>{t('ros.cancel')}</Button>
        <Button variant="primary" isPending={busy} isDisabled={!draft} onPress={() => { void save(); }}>{t(doubt ? 'ros.change.read' : 'ros.save')}</Button>
      </>)}>
      {said && <Banner tone="danger">{said}</Banner>}
      <TextField label={t('ros.change.name')} isRequired isDisabled={locked} maxLength={200} value={form.name} onChange={set('name')} error={errors.name ?? null} />
      {fixed && <p className="erp-help">{t('ros.change.fixed')}</p>}
      <RecordPicker label={t('ros.change.unit')} isRequired isDisabled={fixed || locked} options={options} value={form.orgUnitId} onChange={set('orgUnitId')} error={errors.orgUnitId ?? null} />
      {unitsFailed && <Banner tone="warning" action={<Button onPress={loadUnits}>{t('common.retry')}</Button>}>{t('ros.change.unitsMissing')}</Banner>}
      {day('periodStart', t('ros.change.first'))}
      {day('periodEnd', t('ros.change.last'))}
    </Dialog>
  );
}
