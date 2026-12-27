// What staff could only do by calling the server (slice S1.96): change a hiring request while it is a draft (FR-HRM-REC-01), put a candidate in a talent pool (REC-12, the
// consent rule is the server's) and see what the interviewers already have that day (REC-06). Every refusal is shown in the server's words.
import { useCallback, useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { parseDate } from '@internationalized/date';
import { Banner, Button, ComboBoxField, DateField, Dialog, TextAreaField, TextField, useToast, type Option } from '@erp/ui';
import { formatDate, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { recruitmentApi, type Requisition } from '../../api/recruitment';
import { flowApi } from '../../api/recruitment-flow';
import { offersApi } from '../../api/recruitment-offers';
import { UnitPicker } from '../hrm/performance-pickers';
import { wholeNumber } from '../payroll/salary-model';
import './recruitment-messages';

function useRefusal() {
  const { t, server } = useText();
  return (e: unknown): string => (e instanceof ApiProblem ? server(Object.values(e.fieldErrors)[0]?.[0] ?? e.key) ?? t('rec.err.other') : t('rec.err.other'));
}

export function ChangeRequisition({ row }: { row: Requisition }) {
  const { t } = useText();
  const toast = useToast();
  const refusal = useRefusal();
  const client = useQueryClient();
  const [isOpen, setOpen] = useState(false);
  const [unit, setUnit] = useState(row.orgUnitId);
  const [title, setTitle] = useState(row.jobTitle);
  const [headcount, setHeadcount] = useState(String(row.headcount));
  const [justification, setJustification] = useState(row.justification ?? '');
  const count = wholeNumber(headcount);
  const save = useMutation({
    mutationFn: () => recruitmentApi.updateRequisition(row.id, { orgUnitId: unit, jobTitle: title, headcount: count ?? 0, justification, rowVersion: row.rowVersion }),
    onSuccess: async () => { setOpen(false); toast.success(t('rec.saved')); await client.invalidateQueries({ queryKey: ['hrm', 'recruitment'] }); },
  });
  return (
    <>
      <Button variant="secondary" onPress={() => setOpen(true)}>{t('rec.chg.requisition')}</Button>
      <Dialog title={t('rec.chg.requisition')} isOpen={isOpen} onOpenChange={setOpen}
        actions={() => <Button variant="primary" isPending={save.isPending} isDisabled={!unit || !title.trim() || count === null} onPress={() => save.mutate()}>{t('rec.save')}</Button>}>
        <div className="erp-stack">
          <UnitPicker companyId={row.companyId} label={t('rec.req.unit')} value={unit} onChange={setUnit} />
          <TextField label={t('rec.req.jobTitle')} isRequired value={title} onChange={setTitle} maxLength={200} />
          <TextField label={t('rec.req.headcount')} isRequired inputMode="numeric" value={headcount} onChange={setHeadcount} error={count === null ? t('rec.err.whole') : null} />
          <TextAreaField label={t('rec.req.justification')} value={justification} onChange={setJustification} maxLength={2000} />
          {save.isError && <Banner tone="danger">{refusal(save.error)}</Banner>}
        </div>
      </Dialog>
    </>
  );
}

export function AddPoolMember({ companyId, poolId }: { companyId: string; poolId: string }) {
  const { t } = useText();
  const toast = useToast();
  const refusal = useRefusal();
  const client = useQueryClient();
  const [candidate, setCandidate] = useState<Option | null>(null);
  const [review, setReview] = useState('');
  const [note, setNote] = useState('');
  const [added, setAdded] = useState(0);
  const search = useCallback(async (text: string, signal: AbortSignal): Promise<Option[]> => {
    if (text.trim().length < 2) return [];
    const page = await recruitmentApi.candidates(companyId, text.trim(), signal);
    return page.items.map((c) => ({ id: c.id, label: [c.firstName, c.lastName].filter(Boolean).join(' ') || c.id, ...(c.city ? { detail: c.city } : {}) }));
  }, [companyId]);
  const add = useMutation({
    mutationFn: () => offersApi.addMember(poolId, candidate?.id ?? '', review || null, note.trim()),
    onSuccess: async () => { setCandidate(null); setAdded((n) => n + 1); setReview(''); setNote(''); toast.success(t('rec.chg.member.added')); await client.invalidateQueries({ queryKey: ['hrm', 'recruitment'] }); },
  });
  let date = null;
  try { date = review ? parseDate(review) : null; } catch { date = null; }
  return (
    <fieldset className="erp-careers-actions">
      <legend>{t('rec.chg.member.title')}</legend>
      <ComboBoxField key={added} label={t('rec.chg.member.candidate')} search={search} value={candidate} onChange={setCandidate} />
      <DateField label={t('rec.chg.member.review')} value={date} onChange={(v) => setReview(v ? v.toString() : '')} />
      <TextField label={t('rec.chg.member.note')} value={note} onChange={setNote} maxLength={1000} />
      <Button variant="secondary" isPending={add.isPending} isDisabled={!candidate} onPress={() => add.mutate()}>{t('rec.chg.member.add')}</Button>
      {add.isError && <Banner tone="danger">{refusal(add.error)}</Banner>}
    </fieldset>
  );
}

/** What the chosen interviewers already have in the window; a warning only, the server never refuses for it (R-2924). */
export function Availability({ applicationId, panel, from, to }: { applicationId: string; panel: Option[]; from: string | null; to: string | null }) {
  const { t } = useText();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const refusal = useRefusal();
  const ids = panel.map((p) => p.id);
  const ready = ids.length > 0 && !!from && !!to && from < to;
  const found = useQuery({
    queryKey: ['hrm', 'recruitment', 'availability', applicationId, ids, from, to], enabled: ready, retry: false,
    queryFn: ({ signal }) => flowApi.availability(applicationId, ids, from ?? '', to ?? '', signal),
  });
  if (!ready) return null;
  if (found.isError) return <Banner tone="warning">{refusal(found.error)}</Banner>;
  if (!found.data) return null;
  const rows = found.data.items.flatMap((i) => i.conflicts.map((c, n) => ({ key: `${i.employmentId}-${n}`, who: panel.find((p) => p.id === i.employmentId)?.label ?? i.employeeNo, c })));
  if (rows.length === 0) return <p role="status">{t('rec.chg.free')}</p>;
  return (
    <Banner tone="warning" title={t('rec.chg.busy')}>
      <ul>{rows.map((r) => <li key={r.key}><bdi>{r.who}</bdi>: {t(`rec.chg.kind.${r.c.kind}` as MessageKey)}{r.c.date ? ` · ${formatDate(r.c.date, locale === 'ur' ? 'ur' : 'en', timeZone, numbers)}` : ''}</li>)}</ul>
    </Banner>
  );
}
