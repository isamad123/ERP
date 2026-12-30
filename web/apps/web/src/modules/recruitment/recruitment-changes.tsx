// What staff could only do by calling the server (slice S1.96): put a candidate in a talent pool (REC-12, the
// consent rule is the server's) and see what the interviewers already have that day (REC-06). Every refusal is shown in the server's words.
import { useCallback, useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { parseDate } from '@internationalized/date';
import { Banner, Button, ComboBoxField, DateField, TextField, useToast, type Option } from '@erp/ui';
import { formatDate, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { recruitmentApi } from '../../api/recruitment';
import { flowApi } from '../../api/recruitment-flow';
import { offersApi } from '../../api/recruitment-offers';
import './recruitment-messages';

function useRefusal() {
  const { t, server } = useText();
  return (e: unknown): string => (e instanceof ApiProblem ? server(Object.values(e.fieldErrors)[0]?.[0] ?? e.key) ?? t('rec.err.other') : t('rec.err.other'));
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
