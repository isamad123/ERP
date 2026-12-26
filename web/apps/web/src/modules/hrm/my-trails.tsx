// The person's own work trail (slice S1.81d, CR-199 Part B; R-1936, R-1949): whether they are recorded and why not, the notice with who sees a trail in the company's
// words, the answer (accept, decline, withdraw) and their own sessions of one day. Only their own; positions are not kept after the page is left.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { parseDate, type CalendarDate } from '@internationalized/date';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, DateField, Dialog, EmptyState, ErrorPanel, PageHeader, SelectField, Skeleton, useToast } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { trailsApi, type MyTrail, type TrailDecision } from '../../api/trails';
import { useShell } from '../../shell/context';
import { useCompanyChoice } from './live-parts';
import { DaySessions } from './trail-day';
import { CONFIDENTIAL, TRAILS_KEY, useTrailFormat, useTrailRefusal } from './trail-parts';

export default function MyTrailsScreen() {
  const { t } = useText();
  const f = useTrailFormat();
  const refusal = useTrailRefusal();
  const { can } = useShell();
  const { company, setCompany, options } = useCompanyChoice();
  useDocumentTitle(t('trail.my.title'));
  const allowed = can('hrm.attendance.punch');
  const mine = useQuery({ queryKey: [...TRAILS_KEY, 'my', company, f.lang], queryFn: ({ signal }) => trailsApi.mine(company, f.lang, signal), enabled: allowed && !!company });
  if (!allowed) return <div className="erp-page"><PageHeader title={t('trail.my.title')} /><EmptyState title={t('trail.denied')} /></div>;
  return (
    <div className="erp-page">
      <PageHeader title={t('trail.my.title')} />
      <div className="erp-stack">
        {options.length > 1 && <SelectField label={t('trail.company')} options={options} value={company} onChange={setCompany} />}
        {mine.isLoading && <Skeleton lines={6} />}
        {mine.isError && <ErrorPanel title={t('trail.error.title')} message={refusal(mine.error)} />}
        {mine.data && (<><State data={mine.data} /><Notice data={mine.data} /><MyDay company={mine.data.companyId} /></>)}
      </div>
    </div>
  );
}

function State({ data }: { data: MyTrail }) {
  const { t } = useText();
  const f = useTrailFormat();
  return (
    <section className="erp-card erp-stack erp-trail-card" aria-labelledby="trail-state">
      <h2 id="trail-state">{t('trail.my.state')}</h2>
      <p role="status">{data.session ? t('trail.my.running', { from: f.instant(data.session.openedAt), to: f.instant(data.session.mustCloseAt) })
        : data.recorded ? t('trail.my.ready') : t(`trail.why.${data.why ?? 'off'}` as MessageKey)}</p>
      {data.assignedUntil && <p className="erp-small">{t('trail.my.until', { day: f.day(data.assignedUntil) })}</p>}
      {data.rules && <p className="erp-small erp-muted">{t('trail.my.rules', { minutes: data.rules.sampleIntervalMinutes, days: data.rules.retentionDays })}{data.rules.pauseAllowed ? ` ${t('trail.my.pause')}` : ''}</p>}
    </section>
  );
}

function Notice({ data }: { data: MyTrail }) {
  const { t } = useText();
  const f = useTrailFormat();
  const refusal = useTrailRefusal();
  const toast = useToast();
  const { writable } = useShell();
  const client = useQueryClient();
  const [withdrawing, setWithdrawing] = useState(false);
  const notice = data.notice;
  const decide = useMutation({
    mutationFn: (decision: TrailDecision) => trailsApi.decide({ companyId: data.companyId, versionNo: notice?.versionNo ?? 0, language: notice?.language ?? f.lang, decision }),
    onSuccess: async () => { toast.success(t('trail.saved')); setWithdrawing(false); await client.invalidateQueries({ queryKey: [...TRAILS_KEY, 'my'] }); },
    // The notice changed while the page was open (review L1): read the new one, and keep the server's words on show.
    onError: async (error) => { if (error instanceof ApiProblem && error.key === 'errors.hrm.trail.notice.not_current') await client.invalidateQueries({ queryKey: [...TRAILS_KEY, 'my'] }); },
  });
  if (!notice) return <EmptyState title={t('trail.my.noNotice')} />;
  const accepted = data.decision === 'accepted';
  return (
    <section className="erp-card erp-stack erp-trail-card" aria-labelledby="trail-notice">
      <h2 id="trail-notice"><span data-customer-data>{notice.title}</span></h2>
      <p className="erp-loc-use" lang={notice.language} dir={notice.language === 'ur' ? 'rtl' : 'ltr'} data-customer-data>{notice.body}</p>
      {notice.whoSees && (
        <div>
          <h3>{t('trail.who.title')}</h3>
          <p className="erp-loc-use">{notice.whoSees[f.lang] ?? notice.whoSees.en}</p>
        </div>
      )}
      {data.decision && data.decidedAt && <p role="status">{t(`trail.decided.${data.decision}` as MessageKey, { at: f.instant(data.decidedAt) })}</p>}
      {decide.isError && <Banner tone="danger" title={refusal(decide.error)}>{null}</Banner>}
      <p className="erp-small">{t('trail.my.answerSeen')}</p>
      <div className="erp-row erp-wrap">
        {!accepted && <Button variant="primary" isDisabled={!writable} isPending={decide.isPending} onPress={() => decide.mutate('accepted')}>{t('trail.accept')}</Button>}
        {!accepted && data.decision !== 'declined' && data.decision !== 'withdrawn' && <Button variant="secondary" isDisabled={!writable} isPending={decide.isPending} onPress={() => decide.mutate('declined')}>{t('trail.decline')}</Button>}
        {accepted && <Button variant="secondary" isDisabled={!writable} onPress={() => { decide.reset(); setWithdrawing(true); }}>{t('trail.withdraw')}</Button>}
      </div>
      {withdrawing && (
        <Dialog title={t('trail.withdraw')} role="alertdialog" isOpen onOpenChange={(open) => { if (!open) setWithdrawing(false); }}
          actions={(close) => (<>
            <Button variant="quiet" onPress={close}>{t('common.cancel')}</Button>
            <Button variant="primary" isPending={decide.isPending} onPress={() => decide.mutate('withdrawn')}>{t('trail.withdraw')}</Button>
          </>)}>
          {decide.isError && <Banner tone="danger" title={refusal(decide.error)}>{null}</Banner>}
          <p>{t('trail.withdraw.body')}</p>
        </Dialog>
      )}
    </section>
  );
}

function MyDay({ company }: { company: string }) {
  const { t } = useText();
  const f = useTrailFormat();
  const refusal = useTrailRefusal();
  const [day, setDay] = useState<CalendarDate | null>(null);
  const [typing, setTyping] = useState(false);
  const answer = useQuery({ queryKey: [...TRAILS_KEY, 'my-day', company, day?.toString()], queryFn: ({ signal }) => trailsApi.myDay(company, day?.toString(), signal), enabled: !typing, ...CONFIDENTIAL });
  const data = typing ? undefined : answer.data;
  return (
    <section className="erp-stack" aria-labelledby="trail-mine">
      <h2 id="trail-mine">{t('trail.my.days')}</h2>
      <DateField label={t('trail.day')} value={day} onChange={(v) => setDay(v ? parseDate(String(v)) : null)} onUnfinished={setTyping} />
      {answer.isLoading && <Skeleton lines={4} />}
      {answer.isError && !typing && <ErrorPanel title={t('trail.error.title')} message={refusal(answer.error)} />}
      {data && (data.sessions.length === 0 ? <EmptyState title={t('trail.empty')} /> : <DaySessions sessions={data.sessions} map={data.map} label={t('trail.my.caption', { day: f.day(data.date) })} />)}
    </section>
  );
}
