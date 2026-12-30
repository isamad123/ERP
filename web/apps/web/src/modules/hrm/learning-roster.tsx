// The session roster (slice S1.50a; FR-HRM-LND-02, LND-03): `/learning/sessions/:id`. The session's facts, the roster (waitlist position, who was nominated, who is over budget, attendance and score
// once recorded) and, for a manager once the session has begun, the form that records the result of every person who holds a seat. The server needs a result for every one of them.
import { useState } from 'react';
import { useNavigate, useParams } from 'react-router';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, EmptyState, ErrorPanel, Link, PageHeader, ScrollRegion, SelectField, Skeleton, TextAreaField, TextField, useToast } from '@erp/ui';
import { useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { learningApi, type SessionView } from '../../api/learning';
import { systemClock } from '../../session/clock';
import { useShell } from '../../shell/context';
import { OUTCOMES, checkResults, fractionToPct, isSeated, nameIn, resultBody, resultDrafts, type ResultDraft } from './learning-model';
import { EnrolmentChip, LEARNING, Seats, SessionChip, CertificateUpload, isForbidden, isMissing, useLearningRefusal, useNumber, useWhen } from './learning-parts';
import { FeedbackText } from './learning-feedback';
import { SessionActions } from './learning-session-actions';
import './learning.css';
import './learning-messages';

export default function RosterScreen() {
  const { id = '' } = useParams();
  const { t } = useText();
  const { can } = useShell();
  const navigate = useNavigate();
  const refusal = useLearningRefusal();
  const allowed = can('hrm.course_sessions.read');
  const view = useQuery({ queryKey: ['hrm', 'learning', 'session', id], queryFn: ({ signal }) => learningApi.session(id, signal), enabled: allowed && !!id });
  useDocumentTitle(t('lrn.roster.title'));
  const back = <Button variant="quiet" onPress={() => { void navigate(`${LEARNING}/sessions`); }}>{t('lrn.sessions.back')}</Button>;
  const heading = <PageHeader title={t('lrn.roster.title')} description={t('lrn.roster.description')} actions={back} />;
  if (!allowed) return <div className="erp-page">{heading}<EmptyState title={t('lrn.denied')}>{t('lrn.denied.body')}</EmptyState></div>;
  if (view.isPending) return <div className="erp-page">{heading}<Skeleton lines={8} /></div>;
  if (view.isError) {
    return (
      <div className="erp-page">{heading}
        {isMissing(view.error) ? <EmptyState title={t('lrn.sessions.gone')}>{t('lrn.sessions.gone.body')}</EmptyState>
          : isForbidden(view.error) ? <EmptyState title={t('lrn.denied')}>{t('lrn.denied.body')}</EmptyState>
            : <ErrorPanel title={t('lrn.sessions.error')} message={refusal(view.error)} action={<Button onPress={() => { void view.refetch(); }}>{t('lrn.retry')}</Button>} />}
      </div>);
  }
  return <div className="erp-page">{heading}<RosterBody view={view.data} /></div>;
}

function RosterBody({ view }: { view: SessionView }) {
  const { t } = useText();
  const { locale } = useLocaleSettings();
  const when = useWhen();
  const number = useNumber();
  const s = view.session;
  const course = nameIn(view.course.name, locale);
  const label = `${course} ${when.time(s.startAt)}`.trim();
  const begun = new Date(s.startAt).getTime() <= systemClock.now();
  const seated = view.roster.filter(isSeated);
  return (
    <div className="erp-stack">
      <dl className="erp-facts">
        <dt>{t('lrn.field.course')}</dt><dd><bdi>{view.course.code}</bdi> {course}</dd>
        <dt>{t('lrn.field.status')}</dt><dd><SessionChip status={s.status} /></dd>
        <dt>{t('lrn.field.start')}</dt><dd>{when.time(s.startAt)}</dd>
        <dt>{t('lrn.field.end')}</dt><dd>{when.time(s.endAt)}</dd>
        <dt>{t('lrn.field.venue')}</dt><dd>{s.venue ? <bdi>{s.venue}</bdi> : <span className="erp-muted">{t('lrn.none')}</span>}</dd>
        <dt>{t('lrn.field.trainer')}</dt><dd>{s.trainer ? <bdi>{s.trainer}</bdi> : <span className="erp-muted">{t('lrn.none')}</span>}</dd>
        <dt>{t('lrn.field.seats')}</dt><dd><Seats session={s} /> {s.capacity !== null && <span className="erp-muted">({t('lrn.roster.capacity', { taken: s.seatsTaken, capacity: s.capacity })})</span>}</dd>
        {s.pending > 0 && <><dt>{t('lrn.roster.pending')}</dt><dd>{s.pending}</dd></>}
        {s.cancelReason && <><dt>{t('lrn.roster.cancelReason')}</dt><dd>{s.cancelReason}</dd></>}
        {view.course.url && <><dt>{t('lrn.field.link')}</dt><dd><Link href={view.course.url} target="_blank" rel="noreferrer noopener">{t('lrn.link.open')}</Link></dd></>}
      </dl>
      {view.canManage && <SessionActions session={s} label={label} />}
      <h2>{t('lrn.roster.heading')}</h2>
      {view.roster.length === 0 ? <EmptyState title={t('lrn.roster.empty')}>{t('lrn.roster.empty.body')}</EmptyState> : (
        <ScrollRegion label={t('lrn.roster.heading')}>
          <table className="erp-table erp-lrn-table">
            <caption className="erp-visually-hidden">{t('lrn.roster.heading')}</caption>
            <thead><tr>
              <th scope="col">{t('lrn.field.employeeNo')}</th><th scope="col">{t('lrn.field.name')}</th><th scope="col">{t('lrn.field.status')}</th><th scope="col">{t('lrn.roster.position')}</th>
              <th scope="col">{t('lrn.roster.flags')}</th><th scope="col">{t('lrn.record.attendance.short')}</th><th scope="col">{t('lrn.record.score')}</th>
              {view.canManage && <th scope="col">{t('lrn.feedback')}</th>}
            </tr></thead>
            <tbody>
              {view.roster.map((r) => (
                <tr key={r.id}>
                  <th scope="row"><bdi>{r.employeeNo ?? ''}</bdi></th>
                  <td>{r.name ? <bdi>{r.name}</bdi> : ''}</td>
                  <td><EnrolmentChip status={r.status} /></td>
                  <td>{r.waitlistPosition === null ? '' : t('lrn.roster.waitlistPosition', { position: r.waitlistPosition })}</td>
                  <td>{r.nominated && <span>{t('lrn.roster.nominated')}</span>}{r.nominated && r.overBudget ? ', ' : ''}{r.overBudget && <span className="erp-lrn-warn">{t('lrn.roster.overBudget')}</span>}</td>
                  <td>{r.attendancePct ? t('lrn.record.attended', { percent: number(fractionToPct(r.attendancePct)) }) : ''}</td>
                  <td>{r.assessmentScore ? number(r.assessmentScore) : ''}</td>
                  {view.canManage && <td>{r.feedback && <FeedbackText value={r.feedback} />}</td>}
                </tr>))}
            </tbody>
          </table>
        </ScrollRegion>)}
      {view.canManage && begun && s.status === 'open' && seated.length > 0 && <ResultsForm view={view} />}
      {view.canManage && !begun && s.status === 'open' && <p className="erp-muted">{t('lrn.results.notYet')}</p>}
    </div>
  );
}

function ResultsForm({ view }: { view: SessionView }) {
  const { t } = useText();
  const { writable } = useShell();
  const toast = useToast();
  const refusal = useLearningRefusal();
  const queryClient = useQueryClient();
  const [rows, setRows] = useState<ResultDraft[]>(() => resultDrafts(view.roster));
  const [tried, setTried] = useState(false);
  const [message, setMessage] = useState<string | null>(null);
  const by = new Map(view.roster.map((r) => [r.id, r]));
  const errors = tried ? checkResults(rows) : new Map();
  const patch = (id: string, change: Partial<ResultDraft>) => setRows((all) => all.map((r) => (r.enrolmentId === id ? { ...r, ...change } : r)));
  const save = useMutation({
    mutationFn: () => learningApi.saveResults(view.session.id, resultBody(rows), view.session.rowVersion),
    onSuccess: async () => { toast.success(t('lrn.results.saved')); await queryClient.invalidateQueries({ queryKey: ['hrm', 'learning'] }); },
    onError: (e) => setMessage(refusal(e)),
  });
  const submit = () => {
    setTried(true);
    if (checkResults(rows).size > 0) { setMessage(t('lrn.results.fix')); return; }
    setMessage(null);
    save.mutate();
  };
  return (
    <section aria-labelledby="erp-lrn-results" className="erp-stack">
      <h2 id="erp-lrn-results">{t('lrn.results.title')}</h2>
      <p className="erp-muted">{t('lrn.results.help')}</p>
      {message && <Banner tone="danger" title={message}>{null}</Banner>}
      <ul className="erp-lrn-results">
        {rows.map((r) => {
          const e = errors.get(r.enrolmentId) ?? {};
          const person = `${r.employeeNo} ${r.name}`.trim();
          return (
            <li key={r.enrolmentId}>
              <div role="group" aria-label={t('lrn.results.for', { person })} className="erp-card erp-lrn-result">
                <strong><bdi>{person}</bdi></strong>
                <div className="erp-lrn-fields">
                  <SelectField label={t('lrn.record.outcome')} isRequired value={r.outcome} onChange={(v) => patch(r.enrolmentId, { outcome: v as ResultDraft['outcome'] })}
                    error={e.outcome ? t(e.outcome as MessageKey) : null} options={OUTCOMES.map((o) => ({ id: o, label: t(`lrn.outcome.${o}` as MessageKey) }))} />
                  <TextField label={t('lrn.record.attendance')} help={t('lrn.record.attendance.help')} isCode inputMode="numeric" value={r.attendance} onChange={(v) => patch(r.enrolmentId, { attendance: v })} error={e.attendance ? t(e.attendance as MessageKey) : null} />
                  <TextField label={t('lrn.record.score')} isCode inputMode="numeric" value={r.score} onChange={(v) => patch(r.enrolmentId, { score: v })} error={e.score ? t(e.score as MessageKey) : null} />
                </div>
                <TextAreaField label={t('lrn.record.result')} maxLength={1000} value={r.result} onChange={(v) => patch(r.enrolmentId, { result: v })} />
                <CertificateUpload employmentId={by.get(r.enrolmentId)?.employmentId ?? ''} fileId={r.certificateFileId} onChange={(id) => patch(r.enrolmentId, { certificateFileId: id })} />
              </div>
            </li>);
        })}
      </ul>
      <div><Button variant="primary" isDisabled={!writable} isPending={save.isPending} onPress={submit}>{t('lrn.results.save')}</Button></div>
    </section>
  );
}
