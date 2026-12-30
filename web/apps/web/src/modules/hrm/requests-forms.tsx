// The two request forms of slice S1.30a (FR-HRM-ATT-11, ATT-14, GHR-09), shared by the request screen and the exception queue. A person asks for
// themselves; HR and managers type the employee number of someone in their scope (the server decides what is in scope and records who acted).
// Times are clock times of the company's day; the server turns them into instants in the company's time zone.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { parseDate, type CalendarDate } from '@internationalized/date';
import { Banner, Button, CheckboxField, DateField, Dialog, SelectField, TextAreaField, TextField, useToast, type Option } from '@erp/ui';
import { useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { PROOF_OWNER, attendanceRequestsApi, type ProofOwner, type Requested } from '../../api/attendance-requests';
import { useShell } from '../../shell/context';
import { ProofPicker, UploadProgress, useProofUploads, type ProofUploads } from './proof-files';
import './requests-messages';
import { EmployeePicker, nameOf } from '../hr/employee-pickers';
import { RecordPicker } from '../organization/org-record-picker';

export const DUTY_KINDS = ['on_duty', 'official_visit', 'work_from_home', 'field_duty'] as const;
const TIME = /^([01]\d|2[0-3]):[0-5]\d$/;
const withSeconds = (value: string) => (value.trim() === '' ? undefined : `${value.trim()}:00`);
const optional = <K extends string>(key: K, value: string | undefined): Partial<Record<K, string>> => (value === undefined ? {} : ({ [key]: value } as Record<K, string>));

export function useRefusal(): (error: unknown) => string {
  const { t, server } = useText();
  return (error) => {
    if (error instanceof ApiProblem) return error.status === 0 ? t('req.error.network') : server(error.key) ?? t('req.error.generic');
    return t('req.error.generic');
  };
}

/** After the request is made: send the chosen files to it; stay open (with a retry) when one fails, so the person knows what arrived. */
function useAfterRequest(owner: ProofOwner, onOpenChange: (open: boolean) => void) {
  const { t } = useText();
  const toast = useToast();
  const uploads = useProofUploads(owner);
  const [sent, setSent] = useState(false);
  const finish = (ok: boolean) => { if (ok) onOpenChange(false); };
  return {
    uploads,
    sent,
    /** True when the form can close at once (no files). */
    afterCreate: async (requested: Requested): Promise<void> => {
      toast.success(t('req.sent'));
      if (uploads.files.length === 0) { onOpenChange(false); return; }
      setSent(true);
      finish(await uploads.start(requested.id));
    },
    retry: async () => finish(await uploads.retry()),
  };
}

function Proof({ uploads, sent, retry, close }: { uploads: ProofUploads; sent: boolean; retry: () => void; close: () => void }) {
  return sent ? <UploadProgress uploads={uploads} onRetry={retry} onClose={close} /> : <ProofPicker uploads={uploads} />;
}

interface FormProps { company: string; isOpen: boolean; onOpenChange: (open: boolean) => void }

export function CorrectionDialog({ company, isOpen, onOpenChange, exceptionId, workDate, employmentId: fixedEmployment }: FormProps & { exceptionId?: string; workDate?: string; employmentId?: string }) {
  const { t, server } = useText();
  const { writable, can } = useShell();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const [person, setPerson] = useState<Option | null>(null);
  const [day, setDay] = useState<CalendarDate | null>(workDate ? parseDate(workDate) : null);
  const [timeIn, setTimeIn] = useState('');
  const [timeOut, setTimeOut] = useState('');
  const [nextDay, setNextDay] = useState(false);
  const [reason, setReason] = useState('');
  const [problem, setProblem] = useState<ApiProblem | null>(null);
  const after = useAfterRequest(PROOF_OWNER.correction, onOpenChange);
  const found = fixedEmployment ?? person?.id;
  const field = (name: string) => { const e = problem?.fieldErrors[name]?.[0]; return e ? server(e) ?? e : null; };
  const badTime = (v: string) => v.trim() !== '' && !TIME.test(v.trim());
  const ready = reason.trim() !== '' && (exceptionId !== undefined || day !== null) && (timeIn.trim() !== '' || timeOut.trim() !== '') && !badTime(timeIn) && !badTime(timeOut) ;
  const send = useMutation({
    mutationFn: () => attendanceRequestsApi.regularize({
      ...(found ? { employmentId: found } : {}),
      ...(exceptionId ? { exceptionId } : { workDate: day?.toString() ?? '' }),
      ...optional('requestedInTime', withSeconds(timeIn)),
      ...(withSeconds(timeOut) ? { requestedOutTime: withSeconds(timeOut) ?? '', requestedOutDayOffset: nextDay ? 1 : 0 } : {}),
      reason,
    }),
    onSuccess: async (requested) => {
      setProblem(null);
      void queryClient.invalidateQueries({ queryKey: ['hrm', 'attendance-requests'] });
      void queryClient.invalidateQueries({ queryKey: ['hrm', 'attendance-exceptions'] });
      await after.afterCreate(requested);
    },
    onError: (e) => setProblem(e instanceof ApiProblem ? e : null),
  });
  const general = problem && !Object.keys(problem.fieldErrors).length ? refusal(problem) : null;
  return (
    <Dialog title={t('req.form.correction.title')} isOpen={isOpen} onOpenChange={onOpenChange}
      actions={(close) => (after.sent ? null : <>
        <Button variant="quiet" onPress={close}>{t('req.cancel')}</Button>
        <Button variant="primary" isPending={send.isPending} isDisabled={!writable || !ready} onPress={() => send.mutate()}>{t('req.send')}</Button>
      </>)}>
      {general && <Banner tone="danger" title={general}>{null}</Banner>}
      {fixedEmployment === undefined && can('hrm.employments.read') && <EmployeePicker label={t('req.form.employee')} mode="employment" companyId={company} help={t('req.form.employee.help')} value={person} onChange={setPerson} error={field('employmentId')} />}
      {!exceptionId && <DateField label={t('req.form.day')} isRequired value={day} onChange={(v) => setDay(v ? parseDate(v.toString()) : null)} error={field('workDate')} />}
      <TextField label={t('req.form.in')} value={timeIn} onChange={setTimeIn} error={badTime(timeIn) ? t('req.error.generic') : field('requestedIn')} isCode inputMode="numeric" maxLength={5} />
      <TextField label={t('req.form.out')} value={timeOut} onChange={setTimeOut} error={badTime(timeOut) ? t('req.error.generic') : field('requestedOut')} isCode inputMode="numeric" maxLength={5} />
      <CheckboxField label={t('req.form.out.next')} isSelected={nextDay} onChange={setNextDay} />
      <TextAreaField label={t('req.form.reason')} isRequired value={reason} onChange={setReason} maxLength={500} error={field('reason')} />
      <Proof uploads={after.uploads} sent={after.sent} retry={() => { void after.retry(); }} close={() => onOpenChange(false)} />
    </Dialog>
  );
}

export function DutyDialog({ company, isOpen, onOpenChange }: FormProps) {
  const { t, server } = useText();
  const { locale } = useLocaleSettings();
  const { writable, can } = useShell();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const [person, setPerson] = useState<Option | null>(null);
  const [kind, setKind] = useState('');
  const [first, setFirst] = useState<CalendarDate | null>(null);
  const [last, setLast] = useState<CalendarDate | null>(null);
  const [from, setFrom] = useState('');
  const [until, setUntil] = useState('');
  const [purpose, setPurpose] = useState('');
  const [place, setPlace] = useState('');
  const [problem, setProblem] = useState<ApiProblem | null>(null);
  const after = useAfterRequest(PROOF_OWNER.duty, onOpenChange);
  const found = person?.id;
  // The place of a field duty (R-3786): its approval enters the field duty, so that the punch there is judged at that place.
  const atPlace = kind === 'field_duty';
  const places = useQuery({ queryKey: ['hrm', 'duty-places', found ?? 'own'], enabled: isOpen && atPlace, retry: false, queryFn: ({ signal }) => attendanceRequestsApi.dutyPlaces(found, signal) });
  const field = (name: string) => { const e = problem?.fieldErrors[name]?.[0]; return e ? server(e) ?? e : null; };
  const badTime = (v: string) => v.trim() !== '' && !TIME.test(v.trim());
  const ready = kind !== '' && first !== null && last !== null && purpose.trim() !== '' && !badTime(from) && !badTime(until) ;
  const send = useMutation({
    mutationFn: () => attendanceRequestsApi.duty({
      ...(found ? { employmentId: found } : {}), kind, startDate: first?.toString() ?? '', endDate: last?.toString() ?? '',
      ...optional('startTime', withSeconds(from)), ...optional('endTime', withSeconds(until)), purpose, ...(atPlace ? optional('siteId', place || undefined) : {}),
    }),
    onSuccess: async (requested) => {
      setProblem(null);
      void queryClient.invalidateQueries({ queryKey: ['hrm', 'attendance-requests'] });
      await after.afterCreate(requested);
    },
    onError: (e) => setProblem(e instanceof ApiProblem ? e : null),
  });
  const general = problem && !Object.keys(problem.fieldErrors).length ? refusal(problem) : null;
  return (
    <Dialog title={t('req.form.duty.title')} isOpen={isOpen} onOpenChange={onOpenChange}
      actions={(close) => (after.sent ? null : <>
        <Button variant="quiet" onPress={close}>{t('req.cancel')}</Button>
        <Button variant="primary" isPending={send.isPending} isDisabled={!writable || !ready} onPress={() => send.mutate()}>{t('req.send')}</Button>
      </>)}>
      {general && <Banner tone="danger" title={general}>{null}</Banner>}
      {can('hrm.employments.read') && <EmployeePicker label={t('req.form.employee')} mode="employment" companyId={company} help={t('req.form.employee.help')} value={person} onChange={(p) => { setPerson(p); setPlace(''); }} error={field('employmentId')} />}
      <SelectField label={t('req.form.kind')} isRequired options={DUTY_KINDS.map((k) => ({ id: k, label: t(`req.kind.${k}` as MessageKey) }))} value={kind} onChange={setKind} error={field('kind')} />
      {atPlace && <RecordPicker label={t('req.form.place')} help={t('req.form.place.help')} emptyId="" options={[{ id: '', label: t('req.form.place.none') }, ...(places.data ?? []).map((p) => ({ id: p.id, label: nameOf(p.name, locale === 'ur' ? 'ur' : 'en', p.code), detail: p.code }))]} value={place} onChange={setPlace} error={field('siteId')} />}
      <DateField label={t('req.form.first')} isRequired value={first} onChange={(v) => setFirst(v ? parseDate(v.toString()) : null)} error={field('startDate')} />
      <DateField label={t('req.form.last')} isRequired value={last} onChange={(v) => setLast(v ? parseDate(v.toString()) : null)} error={field('endDate')} />
      <TextField label={t('req.form.from')} help={t('req.form.time.help')} value={from} onChange={setFrom} error={badTime(from) ? t('req.error.generic') : field('startTime')} isCode inputMode="numeric" maxLength={5} />
      <TextField label={t('req.form.to')} value={until} onChange={setUntil} error={badTime(until) ? t('req.error.generic') : field('endTime')} isCode inputMode="numeric" maxLength={5} />
      <TextAreaField label={t('req.form.purpose')} isRequired value={purpose} onChange={setPurpose} maxLength={500} error={field('purpose')} />
      <Proof uploads={after.uploads} sent={after.sent} retry={() => { void after.retry(); }} close={() => onOpenChange(false)} />
    </Dialog>
  );
}
