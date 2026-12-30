// Giving or changing a salary (slice S1.86 items 3 and 4; FR-HRM-PAY-04, -06, GHR-06, FR-XM-32): the structure, the day, the reason and a value for each component that takes one. Used by the Salary tab
// and by the step after a hire. Nothing typed here is kept in the browser; the server checks it all again and may hold the change for a second person.
import { useMemo, useState } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, SelectField, TextAreaField, TextField, useToast } from '@erp/ui';
import { useLocaleSettings, useText } from '@erp/i18n';
import { nameIn } from '@erp/engine';
import { employeesApi } from '../../api/employees';
import { salaryApi, type SalaryRow } from '../../api/salary';
import { formLines, isDay, lineBodies, lineProblems, type FormLine } from './salary-model';
import { ChangeDialog, CONFIDENTIAL, DayField, LoadProblem, Loading, SALARY_KEY, useShown, useTodayIso } from './salary-parts';

export function SalaryDialog({ employmentId, companyId, inForce, corrects = false, startOn, lockedUntil, onClose, onSaved }: {
  /** The newest salary was wrong from its first day: replaced from that day, always by two people (G7, R-3768). */ corrects?: boolean; employmentId: string; companyId: string; inForce: SalaryRow | null; /** The last day payroll has already locked without this employee, if any. */ lockedUntil: string | null; /** The day a first salary starts on (the joining date). */ startOn?: string; onClose: () => void; onSaved: () => void;
}) {
  const { t } = useText();
  const { locale } = useLocaleSettings();
  const toast = useToast();
  const shown = useShown();
  const today = useTodayIso();
  const queryClient = useQueryClient();
  const [structureId, setStructureId] = useState<string | null>(inForce?.structureId ?? null);
  const [from, setFrom] = useState(corrects ? inForce?.validFrom ?? '' : startOn ?? '');
  const [reasonCode, setReasonCode] = useState<string | null>(corrects ? 'correction' : inForce ? null : 'initial_pay');
  const [notes, setNotes] = useState('');
  const [reason, setReason] = useState('');
  const [typed, setTyped] = useState<Record<string, string>>({});
  const [tried, setTried] = useState(false);
  const structures = useQuery({ queryKey: [...SALARY_KEY, 'structures', companyId], queryFn: ({ signal }) => salaryApi.structures(companyId, signal) });
  const catalogue = useQuery({ queryKey: ['hrm', 'employment-catalogue'], queryFn: ({ signal }) => employeesApi.employmentCatalogue(signal), staleTime: 300_000 });
  const day = isDay(from) ? from : '';
  const ready = structureId !== null && day !== '';
  const structure = useQuery({ queryKey: [...SALARY_KEY, 'structure', structureId, day], queryFn: ({ signal }) => salaryApi.structure(structureId ?? '', day, signal), enabled: ready, ...CONFIDENTIAL });
  const versions = useQuery({ queryKey: [...SALARY_KEY, 'versions', day], queryFn: ({ signal }) => salaryApi.versions(day, signal), enabled: ready });
  const lines: FormLine[] = useMemo(() => {
    if (!structure.data || !versions.data) return [];
    return formLines(structure.data.components, new Map(versions.data.map((v) => [v.componentId, v])), inForce).map((l) => ({ ...l, value: typed[l.componentId] ?? l.value }));
  }, [structure.data, versions.data, inForce, typed]);
  const problems = lineProblems(lines);
  const empty = lines.length > 0 && lines.every((l) => l.value.trim() === '');
  // What the salary pays besides the values: worked out by payroll, or entered for each period.
  const without = (structure.data?.components ?? []).filter((c) => versions.isSuccess && lines.every((l) => l.componentId !== c.componentId)).map((c) => c.componentCode);
  const reasons = (catalogue.data?.kinds.find((k) => k.code === 'salary_revision')?.reasons ?? []).map((r) => ({ id: r.code, label: nameIn(r.name, locale) || r.code }));
  const loadError = structures.error ?? catalogue.error ?? structure.error ?? versions.error;
  const currency = structure.data?.components[0]?.currencyCode ?? '';
  const standard = (l: FormLine) => (l.standard === null || l.required ? undefined : t('sal.give.default', { value: l.field === 'percent' ? t('sal.percent', { value: shown.decimal(l.standard) }) : shown.money(l.standard, currency) }));
  return (
    <ChangeDialog title={t(corrects ? 'sal.fix' : inForce ? 'sal.give.change' : 'sal.give.first')} action={t('sal.save')} help={t(corrects ? 'sal.fix.help' : 'sal.give.help')} onClose={onClose}
      ready={() => { setTried(true); return ready && reasonCode !== null && structure.isSuccess && versions.isSuccess && problems.size === 0 && !empty; }}
      send={() => salaryApi.giveSalary(employmentId, {
        structureId: structureId ?? '', validFrom: from, reasonCode: reasonCode ?? '', ...(corrects ? { correction: true } : {}), lines: lineBodies(lines), ...(notes.trim() ? { notes: notes.trim() } : {}), ...(reason.trim() ? { reason: reason.trim() } : {}),
      })}
      onDone={async (answer) => { toast.success(t(answer.status === 'pending' ? 'sal.waiting' : 'sal.give.saved')); onSaved(); await queryClient.invalidateQueries({ queryKey: SALARY_KEY }); }}>
      <SelectField label={t('sal.structure')} isRequired options={(structures.data ?? []).filter((s) => s.isActive || s.id === structureId).map((s) => ({ id: s.id, label: `${s.code} ${shown.name(s.nameI18n)}`.trim() }))}
        value={structureId} onChange={setStructureId} error={tried && structureId === null ? t('sal.need.choice') : null} {...(structures.data?.length === 0 ? { help: t('sal.give.noStructures') } : {})} />
      <DayField label={t('sal.col.from')} value={from} onChange={setFrom} error={tried && day === '' ? t('sal.need.date') : null} />
      {day !== '' && lockedUntil !== null && day <= lockedUntil ? <Banner tone="warning">{t('sal.give.locked', { day: shown.day(lockedUntil) })}</Banner>
        : inForce && day !== '' && day < today && <Banner tone="info">{t('sal.give.past')}</Banner>}
      <SelectField label={t('sal.why')} isRequired options={reasons} value={reasonCode} onChange={setReasonCode} error={tried && reasonCode === null ? t('sal.need.choice') : null} />
      {ready && !loadError && (structure.isPending || versions.isPending) && <Loading />}
      {loadError && <LoadProblem error={loadError} retry={() => { void structures.refetch(); void catalogue.refetch(); void structure.refetch(); void versions.refetch(); }} />}
      {structure.data?.components.length === 0 && <Banner tone="warning">{t('sal.str.none', { day: shown.day(from) })}</Banner>}
      {lines.length > 0 && (
        <fieldset className="erp-stack"><legend>{t('sal.give.values', { currency })}</legend>
          {lines.map((l) => {
            const problem = tried ? problems.get(l.componentId) : undefined;
            const help = standard(l);
            return <TextField key={l.componentId} label={t(l.field === 'percent' ? 'sal.give.percentOf' : 'sal.give.amountOf', { code: l.code })} isRequired={l.required} autoComplete="off" maxLength={24} value={l.value}
              onChange={(value) => setTyped({ ...typed, [l.componentId]: value })} {...(help ? { help } : {})} error={problem ? t(problem === 'missing' ? 'sal.need.value' : 'sal.need.number') : null} />;
          })}
          {tried && empty && <Banner tone="danger">{t('sal.need.one')}</Banner>}
        </fieldset>
      )}
      {without.length > 0 && <p className="erp-muted">{t('sal.give.without', { codes: without.join(', ') })}</p>}
      <TextAreaField label={t('sal.give.notes')} maxLength={2000} value={notes} onChange={setNotes} help={t('sal.give.notes.help')} />
      <TextField label={t('sal.reason')} maxLength={500} value={reason} onChange={setReason} help={t('sal.reason.help')} />
    </ChangeDialog>
  );
}
