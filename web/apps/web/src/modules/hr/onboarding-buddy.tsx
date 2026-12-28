// The buddy of a new hire (slice S1.96, FR-HRM-ONB-10): give one, end it, see who it was. The server decides who may be a buddy and refuses in its own words.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, EmptyState, ErrorPanel, Skeleton, TextField, useToast, type Option } from '@erp/ui';
import { formatDate, useLocaleSettings, useText } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { checklistsApi } from '../../api/checklists';
import { useShell } from '../../shell/context';
import { EmployeePicker } from './employee-pickers';
import '../hrm/checklists-messages';

export default function BuddyPanel({ employmentId }: { employmentId: string }) {
  const { t, server } = useText();
  const { can, writable } = useShell();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const toast = useToast();
  const client = useQueryClient();
  const [pick, setPick] = useState<Option | null>(null);
  const [reason, setReason] = useState('');
  const refusal = (e: unknown) => (e instanceof ApiProblem ? server(Object.values(e.fieldErrors)[0]?.[0] ?? e.key) ?? t('ck.error.generic') : t('ck.error.generic'));
  const key = ['hrm', 'checklists', 'buddies', employmentId];
  const list = useQuery({ queryKey: key, queryFn: ({ signal }) => checklistsApi.buddiesOf(employmentId, signal) });
  const act = useMutation({
    mutationFn: (what: 'assign' | 'end') => (what === 'assign' ? checklistsApi.assignBuddy(employmentId, pick?.id ?? '') : checklistsApi.endBuddy(employmentId, reason.trim())),
    onSuccess: async (_, what) => { setPick(null); setReason(''); toast.success(t(what === 'assign' ? 'ck.buddy.assigned' : 'ck.buddy.ended')); await client.invalidateQueries({ queryKey: key }); },
  });
  const day = (d: string) => formatDate(d, locale === 'ur' ? 'ur' : 'en', timeZone, numbers);
  if (list.isPending) return <Skeleton lines={3} />;
  if (list.isError) return <ErrorPanel message={list.error instanceof ApiProblem && list.error.status === 403 ? t('ck.buddy.denied') : refusal(list.error)} />;
  const active = list.data.items.find((b) => b.status === 'active');
  const may = writable && can('hrm.onboarding_buddies.manage');
  return (
    <section className="erp-stack" aria-label={t('ck.buddy.title')}>
      {list.data.items.length === 0 && <EmptyState title={t('ck.buddy.none')} />}
      {list.data.items.length > 0 && (
        <ul>{list.data.items.map((b) => (
          <li key={b.id}><bdi>{b.buddyName}</bdi> · {b.buddyEmployeeNo} · {t('ck.buddy.since', { date: day(b.assignedOn) })}
            {b.endedOn && <> · {t('ck.buddy.until', { date: day(b.endedOn) })}{b.endReason && <> · <bdi>{b.endReason}</bdi></>}</>}</li>))}</ul>)}
      {act.isError && <Banner tone="danger">{refusal(act.error)}</Banner>}
      {may && !active && (<div className="erp-stack">
        <EmployeePicker label={t('ck.buddy.person')} mode="employment" value={pick} onChange={setPick} />
        <div><Button variant="primary" isDisabled={!pick} isPending={act.isPending} onPress={() => act.mutate('assign')}>{t('ck.buddy.assign')}</Button></div>
      </div>)}
      {may && active && (<div className="erp-stack">
        <TextField label={t('ck.buddy.reason')} value={reason} onChange={setReason} maxLength={500} />
        <div><Button variant="secondary" isPending={act.isPending} onPress={() => act.mutate('end')}>{t('ck.buddy.end')}</Button></div>
      </div>)}
    </section>
  );
}
