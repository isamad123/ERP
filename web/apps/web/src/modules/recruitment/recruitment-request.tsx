// A hiring request written and changed (G15, CR-245, B48; FR-HRM-REC-01, FR-HRM-POS-02): for a position (then the unit, the grade and the place are the position's) or for a unit with a grade, with the
// place, the kind of job and the day it is needed by. The server checks everything; a list the person may not read is left out, never shown as empty.
import { useCallback, useMemo, useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { parseDate } from '@internationalized/date';
import { grades as gradeApi } from '@erp/generated/api/hrm';
import { locations as locationApi } from '@erp/generated/api/org';
import { Banner, Button, DateField, Dialog, SelectField, TextAreaField, TextField, useToast, type Option } from '@erp/ui';
import { useLocaleSettings, useText } from '@erp/i18n';
import { everyPage } from '../../api/every-page';
import { ApiProblem } from '../../api/client';
import { recruitmentApi, type Requisition, type RequisitionWrite } from '../../api/recruitment';
import { useShell } from '../../shell/context';
import { UnitPicker } from '../hrm/performance-pickers';
import { EmployeePicker, nameOf } from '../hr/employee-pickers';
import { PositionPicker } from '../hr/position-picker';
import { todayIn } from '../hr/policies-model';
import { wholeNumber } from '../payroll/salary-model';
import './recruitment-messages';

export function useRefusal() {
  const { t, server } = useText();
  return (e: unknown): string => (e instanceof ApiProblem ? server(Object.values(e.fieldErrors)[0]?.[0] ?? e.key) ?? t('rec.err.other') : t('rec.err.other'));
}

/** What the forms offer: the kinds of job and the templates by name. */
export const useChoices = () => useQuery({ queryKey: ['hrm', 'recruitment', 'choices'], queryFn: ({ signal }) => recruitmentApi.choices(signal), staleTime: 60_000 });

const NONE = '__none';
const optional = ['positionId', 'gradeId', 'locationId', 'employmentType', 'neededBy'] as const;
type Values = Record<(typeof optional)[number], string>;

function RequestForm({ companyId, row, onClose, onSaved }: { companyId: string; row: Requisition | null; onClose: () => void; onSaved: (r: Requisition) => void }) {
  const { t } = useText();
  const { can } = useShell();
  const { locale, timeZone } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const refusal = useRefusal();
  const client = useQueryClient();
  const [unit, setUnit] = useState(row?.orgUnitId ?? '');
  const [title, setTitle] = useState(row?.jobTitle ?? '');
  const [headcount, setHeadcount] = useState(String(row?.headcount ?? 1));
  const [justification, setJustification] = useState(row?.justification ?? '');
  const [manager, setManager] = useState<Option | null>(null);
  const colleagues = useCallback((text: string, signal: AbortSignal) => recruitmentApi.people(companyId, text, signal), [companyId]);
  const was: Values = { positionId: row?.positionId ?? '', gradeId: row?.gradeId ?? '', locationId: row?.locationId ?? '', employmentType: row?.employmentType ?? '', neededBy: row?.neededBy ?? '' };
  const [v, setV] = useState<Values>(was);
  const choices = useChoices();
  const mayGrades = can('hrm.grades.read', companyId);
  const mayPlaces = can('org.locations.read', companyId);
  const grades = useQuery({ queryKey: ['hrm', 'pick', 'grades', companyId], enabled: mayGrades, queryFn: async () => (await everyPage((page) => gradeApi.list({ companyId, sort: 'code', ...page }))).filter((g) => g.isActive) });
  const places = useQuery({ queryKey: ['hrm', 'pick', 'locations', companyId], enabled: mayPlaces, queryFn: () => everyPage((page) => locationApi.list({ companyId, isActive: true, sort: 'code', ...page })) });
  const named = (rows: { id: string; code: string; nameI18n: Record<string, string> }[] | undefined, id: string, shown: Record<string, string> | null | undefined): Option[] => {
    const list = (rows ?? []).map((x) => ({ id: x.id, label: nameOf(x.nameI18n, lang, x.code), detail: x.code }));
    return [{ id: NONE, label: t('rec.req.none') }, ...(id && !list.some((x) => x.id === id) ? [{ id, label: nameOf(shown, lang, t('rec.req.current')) }] : []), ...list];
  };
  const types = useMemo(() => {
    const list = (choices.data?.employmentTypes ?? []).map((x) => ({ id: x.code, label: nameOf(x.name, lang, x.code) }));
    return [{ id: NONE, label: t('rec.req.none') }, ...(row?.employmentType && !list.some((x) => x.id === row.employmentType) ? [{ id: row.employmentType, label: row.employmentType }] : []), ...list];
  }, [choices.data, lang, row?.employmentType, t]);
  const count = wholeNumber(headcount);
  const today = todayIn(timeZone);
  const save = useMutation({
    mutationFn: () => {
      const changed = optional.filter((k) => v[k] !== was[k]);
      const body: RequisitionWrite = {
        ...(v.positionId ? {} : { orgUnitId: unit }), jobTitle: title, headcount: count ?? 0, justification,
        ...Object.fromEntries(changed.filter((k) => v[k]).map((k) => [k, v[k]])),
      };
      // A new position brings its own grade and place unless somebody chose others.
      const swapped = v.positionId !== was.positionId && v.positionId !== '';
      const clear = [...changed.filter((k) => !v[k]), ...(swapped ? (['gradeId', 'locationId'] as const).filter((k) => v[k] === was[k] && was[k]) : [])];
      return row ? recruitmentApi.updateRequisition(row.id, { ...body, ...(clear.length > 0 ? { clear } : {}), rowVersion: row.rowVersion })
        : recruitmentApi.createRequisition({ companyId, ...body, justification: justification || null, ...(manager ? { hiringManagerEmploymentId: manager.id } : {}) });
    },
    onSuccess: async (saved) => { await client.invalidateQueries({ queryKey: ['hrm', 'recruitment'] }); onSaved(saved); },
  });
  const set = (k: keyof Values) => (id: string) => setV((s) => ({ ...s, [k]: id === NONE ? '' : id }));
  let day = null;
  try { day = v.neededBy ? parseDate(v.neededBy) : null; } catch { day = null; }
  return (
    <Dialog title={t(row ? 'rec.chg.requisition' : 'rec.req.new')} isOpen onOpenChange={(o) => { if (!o) onClose(); }}
      actions={() => <Button variant="primary" isPending={save.isPending} isDisabled={!(unit || v.positionId) || !title.trim() || count === null} onPress={() => save.mutate()}>{t('rec.save')}</Button>}>
      <div className="erp-stack">
        {can('hrm.positions.read', companyId) && <PositionPicker companyId={companyId} asOf={v.neededBy > today ? v.neededBy : today} value={v.positionId || null} onChange={(id) => setV((s) => ({ ...s, positionId: id ?? '' }))} />}
        {v.positionId ? <p className="erp-muted">{t('rec.req.fromPosition')}</p> : <UnitPicker companyId={companyId} label={t('rec.req.unit')} value={unit} onChange={setUnit} />}
        <TextField label={t('rec.req.jobTitle')} isRequired value={title} onChange={setTitle} maxLength={200} />
        <TextField label={t('rec.req.headcount')} isRequired inputMode="numeric" value={headcount} onChange={setHeadcount} error={count === null ? t('rec.err.whole') : null} />
        {mayGrades && <SelectField label={t('rec.req.grade')} options={named(grades.data, v.gradeId, row?.names?.grade)} value={v.gradeId || NONE} onChange={set('gradeId')} />}
        {mayPlaces && <SelectField label={t('rec.req.location')} options={named(places.data, v.locationId, row?.names?.location)} value={v.locationId || NONE} onChange={set('locationId')} />}
        <SelectField label={t('rec.req.type')} options={types} value={v.employmentType || NONE} onChange={set('employmentType')} />
        <DateField label={t('rec.req.neededBy')} value={day} onChange={(d) => setV((s) => ({ ...s, neededBy: d ? d.toString() : '' }))} />
        {!row && <EmployeePicker label={t('rec.req.manager')} mode="employment" colleagues={colleagues} value={manager} onChange={setManager} />}
        <TextAreaField label={t('rec.req.justification')} value={justification} onChange={setJustification} maxLength={2000} />
        {save.isError && <Banner tone="danger">{refusal(save.error)}</Banner>}
      </div>
    </Dialog>
  );
}

export function NewRequisition({ companyId, onCreated }: { companyId: string; onCreated: (id: string) => void }) {
  const { t } = useText();
  const [isOpen, setOpen] = useState(false);
  return <><Button variant="primary" onPress={() => setOpen(true)}>{t('rec.req.new')}</Button>
    {isOpen && <RequestForm companyId={companyId} row={null} onClose={() => setOpen(false)} onSaved={(r) => { setOpen(false); onCreated(r.id); }} />}</>;
}

export function ChangeRequisition({ row }: { row: Requisition }) {
  const { t } = useText();
  const toast = useToast();
  const [isOpen, setOpen] = useState(false);
  return <><Button variant="secondary" onPress={() => setOpen(true)}>{t('rec.chg.requisition')}</Button>
    {isOpen && <RequestForm companyId={row.companyId} row={row} onClose={() => setOpen(false)} onSaved={() => { setOpen(false); toast.success(t('rec.saved')); }} />}</>;
}
