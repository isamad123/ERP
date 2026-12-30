// My learning (slice S1.50a; FR-HRM-LND-02, LND-03, GHR-09): `/learning/my`, also for another person with `?employmentId=` (the link of the team view). Two tables: the enrolments (waiting for
// approval, enrolled, waitlisted, ended) with withdraw while it is allowed, and the learning records with the certificate to download. A record that a correction replaced is shown struck
// through and says so. Who may add or correct records is the server's `canRecord`.
import { useState } from 'react';
import { useSearchParams } from 'react-router';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Button, EmptyState, ErrorPanel, Link, PageHeader, ScrollRegion, Skeleton, useToast } from '@erp/ui';
import { useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { learningApi, type LearningRecord, type MyEnrolment, type MyLearning } from '../../api/learning';
import { useShell } from '../../shell/context';
import { END_REASONS, SOURCES, fractionToPct, isOneOf, nameIn } from './learning-model';
import { FeedbackDialog, FeedbackText } from './learning-feedback';
import { RecordDialog } from './learning-record-form';
import { MyTraining } from './training-my';
import { CertificateLink, EnrolmentChip, LEARNING, isForbidden, isMissing, useLearningRefusal, useNumber, useWhen } from './learning-parts';
import './learning.css';
import './learning-messages';

export default function MyLearningScreen() {
  const { t } = useText();
  const { can } = useShell();
  const [params] = useSearchParams();
  const other = params.get('employmentId') ?? undefined;
  const refusal = useLearningRefusal();
  useDocumentTitle(t('nav.myLearning'));
  const allowed = can('hrm.learning_records.read');
  const my = useQuery({ queryKey: ['hrm', 'learning', 'my', other ?? ''], queryFn: ({ signal }) => learningApi.my(other, signal), enabled: allowed });
  const heading = (who?: string) => <PageHeader title={who ? t('lrn.my.titleFor', { person: who }) : t('nav.myLearning')} description={t('lrn.my.description')} actions={other ? <Link href={`${LEARNING}/team`}>{t('lrn.my.backToTeam')}</Link> : undefined} />;
  if (!allowed) return <div className="erp-page">{heading()}<EmptyState title={t('lrn.denied')}>{t('lrn.denied.body')}</EmptyState></div>;
  if (my.isPending) return <div className="erp-page">{heading()}<Skeleton lines={8} /></div>;
  if (my.isError) {
    return (
      <div className="erp-page">{heading()}
        {isForbidden(my.error) ? <EmptyState title={t('lrn.denied')}>{t('lrn.denied.body')}</EmptyState>
          : isMissing(my.error) ? <EmptyState title={t('lrn.my.noEmployment')}>{t('lrn.my.noEmployment.body')}</EmptyState>
            : <ErrorPanel title={t('lrn.my.error')} message={refusal(my.error)} action={<Button onPress={() => { void my.refetch(); }}>{t('lrn.retry')}</Button>} />}
      </div>);
  }
  const person = other ? `${my.data.employeeNo ?? ''} ${my.data.name ?? ''}`.trim() : undefined;
  return <div className="erp-page">{heading(person)}<MyBody data={my.data} own={!other} /></div>;
}

function MyBody({ data, own }: { data: MyLearning; own: boolean }) {
  const { t } = useText();
  const { writable } = useShell();
  const { locale } = useLocaleSettings();
  const when = useWhen();
  const number = useNumber();
  const toast = useToast();
  const refusal = useLearningRefusal();
  const queryClient = useQueryClient();
  const [adding, setAdding] = useState(false);
  const [correcting, setCorrecting] = useState<LearningRecord | null>(null);
  const [telling, setTelling] = useState<MyEnrolment | null>(null);
  const withdraw = useMutation({
    mutationFn: (id: string) => learningApi.withdraw(id),
    onSuccess: async () => { toast.success(t('lrn.my.withdrawn')); await queryClient.invalidateQueries({ queryKey: ['hrm', 'learning'] }); await queryClient.invalidateQueries({ queryKey: ['wf'] }); },
    onError: (e) => toast.error(refusal(e)),
  });
  const reason = (code: string | null) => (code ? (isOneOf(END_REASONS, code) ? t(`lrn.ended.${code}` as MessageKey) : code) : '');
  return (
    <div className="erp-stack">
      <section className="erp-stack">
        <h2 id="erp-lrn-enrolments">{t('lrn.my.enrolments')}</h2>
        {data.enrolments.length === 0 ? <EmptyState title={t('lrn.my.enrolments.empty')}>{t('lrn.my.enrolments.empty.body')}</EmptyState> : (
          <ScrollRegion label={t('lrn.my.enrolments')}>
            <table className="erp-table erp-lrn-table">
              <caption className="erp-visually-hidden">{t('lrn.my.enrolments')}</caption>
              <thead><tr>
                <th scope="col">{t('lrn.field.course')}</th><th scope="col">{t('lrn.field.start')}</th><th scope="col">{t('lrn.field.venue')}</th><th scope="col">{t('lrn.field.status')}</th>
                <th scope="col"><span className="erp-visually-hidden">{t('lrn.field.actions')}</span></th>
              </tr></thead>
              <tbody>
                {data.enrolments.map((e) => (
                  <tr key={e.id}>
                    <th scope="row"><bdi>{e.courseCode}</bdi> {nameIn(e.courseName, locale)}</th>
                    <td>{when.time(e.startAt)}</td>
                    <td>{e.venue ? <bdi>{e.venue}</bdi> : <span className="erp-muted">{t('lrn.none')}</span>}</td>
                    <td>
                      <EnrolmentChip status={e.status} />
                      {e.status === 'nominated' && <p className="erp-small erp-muted">{t('lrn.my.waitingApproval')}{e.overBudget ? ` ${t('lrn.my.overBudget')}` : ''}</p>}
                      {e.status === 'waitlisted' && <p className="erp-small erp-muted">{t('lrn.my.waitlistNote')}</p>}
                      {e.sessionStatus === 'cancelled' && <p className="erp-small erp-muted">{t('lrn.my.sessionCancelled')}</p>}
                      {e.endReason && <p className="erp-small erp-muted">{t('lrn.my.endedBecause', { reason: reason(e.endReason) })}</p>}
                      {e.feedback && <p className="erp-small erp-muted"><FeedbackText value={e.feedback} /></p>}
                    </td>
                    <td>
                      {e.canWithdraw && <Button variant="quiet" isDisabled={!writable} isPending={withdraw.isPending && withdraw.variables === e.id} onPress={() => withdraw.mutate(e.id)}>{t('lrn.my.withdraw')}</Button>}
                      {e.status === 'nominated' && !e.canWithdraw && <Link href="/approvals">{t('lrn.my.toApprovals')}</Link>}
                      {e.canGiveFeedback && <Button variant="secondary" isDisabled={!writable} aria-label={`${t('lrn.feedback.give')}: ${nameIn(e.courseName, locale)}`} onPress={() => setTelling(e)}>{t('lrn.feedback.give')}</Button>}
                      {e.url && <Link href={e.url} target="_blank" rel="noreferrer noopener">{t('lrn.link.open')}</Link>}
                    </td>
                  </tr>))}
              </tbody>
            </table>
          </ScrollRegion>)}
      </section>
      <section className="erp-stack">
        <div className="erp-row erp-wrap">
          <h2 id="erp-lrn-records">{t('lrn.my.records')}</h2>
          {data.canRecord && <Button variant="secondary" isDisabled={!writable} onPress={() => setAdding(true)}>{t('lrn.my.addExternal')}</Button>}
        </div>
        {data.records.length === 0 ? <EmptyState title={t('lrn.my.records.empty')}>{t('lrn.my.records.empty.body')}</EmptyState> : (
          <ScrollRegion label={t('lrn.my.records')}>
            <table className="erp-table erp-lrn-table">
              <caption className="erp-visually-hidden">{t('lrn.my.records')}</caption>
              <thead><tr>
                <th scope="col">{t('lrn.record.title')}</th><th scope="col">{t('lrn.record.completedOn')}</th><th scope="col">{t('lrn.record.hours')}</th><th scope="col">{t('lrn.record.outcome')}</th>
                <th scope="col">{t('lrn.record.score')}</th><th scope="col">{t('lrn.record.certificate')}</th><th scope="col">{t('lrn.record.expiresOn')}</th><th scope="col">{t('lrn.record.source')}</th>
                <th scope="col"><span className="erp-visually-hidden">{t('lrn.field.actions')}</span></th>
              </tr></thead>
              <tbody>
                {data.records.map((r) => (
                  <tr key={r.id} className={r.replaced ? 'erp-lrn-replaced' : undefined}>
                    <th scope="row"><bdi>{r.title}</bdi>{r.replaced && <> <span className="erp-lrn-note">({t('lrn.record.corrected')})</span></>}{r.correctsRecordId && <> <span className="erp-lrn-note erp-muted">({t('lrn.record.isCorrection')})</span></>}</th>
                    <td>{when.day(r.completedOn)}</td>
                    <td>{r.hours ? number(r.hours) : ''}</td>
                    <td>{t(`lrn.outcome.${r.outcome}` as MessageKey)}{r.attendancePct ? <span className="erp-small erp-muted"> {t('lrn.record.attended', { percent: number(fractionToPct(r.attendancePct)) })}</span> : null}</td>
                    <td>{r.score ? number(r.score) : ''}</td>
                    <td><CertificateLink employmentId={data.employmentId} fileId={r.certificateFileId} /></td>
                    <td>{r.expiresOn ? when.day(r.expiresOn) : ''}</td>
                    <td>{isOneOf(SOURCES, r.source) ? t(`lrn.source.${r.source}` as MessageKey) : <bdi>{r.source}</bdi>}</td>
                    <td>{data.canRecord && !r.replaced && <Button variant="quiet" isDisabled={!writable} aria-label={t('lrn.record.correctFor', { title: r.title })} onPress={() => setCorrecting(r)}>{t('lrn.record.correct')}</Button>}</td>
                  </tr>))}
              </tbody>
            </table>
          </ScrollRegion>)}
      </section>
      {own && <MyTraining />}
      {telling && <FeedbackDialog enrolment={telling} course={nameIn(telling.courseName, locale)} onClose={() => setTelling(null)} />}
      {adding && <RecordDialog employmentId={data.employmentId} onClose={() => setAdding(false)} />}
      {correcting && <RecordDialog employmentId={data.employmentId} correcting={correcting} onClose={() => setCorrecting(null)} />}
    </div>
  );
}
