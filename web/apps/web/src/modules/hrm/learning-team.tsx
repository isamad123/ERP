// The manager's team view (slice S1.50a; FR-HRM-LND-02, LND-03, FR-XM-32): `/learning/team`. The enrolments of the people in the manager's scope that are waiting for approval, enrolled or
// waitlisted (with the over-budget marker), the recent learning records, a link to each person's learning, and "Nominate for a course", which picks an open session and runs the same
// enrolment check and request for that person. What is shown is the server's scope; nothing is filtered by the screen. The two buttons of the heading take anybody of the team or, for HR, the company (G34, B163).
import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, Dialog, EmptyState, ErrorPanel, Link, PageHeader, ScrollRegion, SelectField, Skeleton } from '@erp/ui';
import { useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { learningApi } from '../../api/learning';
import { systemClock } from '../../session/clock';
import { useShell } from '../../shell/context';
import { EnrolDialog, type EnrolTarget } from './learning-enrol';
import { isBookable, nameIn } from './learning-model';
import { PickPerson, type Person } from './learning-person';
import { RecordDialog } from './learning-record-form';
import { EnrolmentChip, LEARNING, isForbidden, useLearningRefusal, useWhen } from './learning-parts';
import './learning.css';
import './learning-messages';

export default function TeamScreen() {
  const { t } = useText();
  const { can, writable } = useShell();
  const { locale } = useLocaleSettings();
  const when = useWhen();
  const refusal = useLearningRefusal();
  const [person, setPerson] = useState<Person | null>(null);
  const [target, setTarget] = useState<EnrolTarget | null>(null);
  const [picking, setPicking] = useState<'nominate' | 'record' | null>(null);
  const [recording, setRecording] = useState<Person | null>(null);
  useDocumentTitle(t('nav.learningTeam'));
  const allowed = can('hrm.session_enrollments.read');
  const team = useQuery({ queryKey: ['hrm', 'learning', 'team'], queryFn: ({ signal }) => learningApi.team(signal), enabled: allowed });
  const canNominate = writable && can('hrm.session_enrollments.request');
  const canRecord = writable && can('hrm.learning_records.record');
  const heading = <PageHeader title={t('nav.learningTeam')} description={t('lrn.team.description')} actions={<>
    {canRecord && <Button variant="secondary" onPress={() => setPicking('record')}>{t('lrn.my.addExternal')}</Button>}
    {canNominate && <Button variant="primary" onPress={() => setPicking('nominate')}>{t('lrn.team.nominate')}</Button>}
  </>} />;
  if (!allowed) return <div className="erp-page">{heading}<EmptyState title={t('lrn.denied')}>{t('lrn.denied.body')}</EmptyState></div>;
  const who = (no: string | null, name: string | null) => `${no ?? ''} ${name ?? ''}`.trim();
  const nominate = (employmentId: string, no: string | null, name: string | null) => (
    canNominate ? <Button variant="secondary" aria-label={t('lrn.team.nominateFor', { person: who(no, name) })} onPress={() => setPerson({ employmentId, label: who(no, name) })}>{t('lrn.team.nominate')}</Button> : null);
  return (
    <div className="erp-page">
      {heading}
      <div className="erp-stack">
        {team.isPending && <Skeleton lines={8} />}
        {team.isError && (isForbidden(team.error) ? <EmptyState title={t('lrn.denied')}>{t('lrn.denied.body')}</EmptyState>
          : <ErrorPanel title={t('lrn.team.error')} message={refusal(team.error)} action={<Button onPress={() => { void team.refetch(); }}>{t('lrn.retry')}</Button>} />)}
        {team.data && (
          <>
            <section className="erp-stack">
              <h2 id="erp-lrn-team-enrolments">{t('lrn.team.enrolments')}</h2>
              {team.data.enrolments.length === 0 ? <EmptyState title={t('lrn.team.enrolments.empty')}>{t('lrn.team.enrolments.empty.body')}</EmptyState> : (
                <ScrollRegion label={t('lrn.team.enrolments')}>
                  <table className="erp-table erp-lrn-table">
                    <caption className="erp-visually-hidden">{t('lrn.team.enrolments')}</caption>
                    <thead><tr>
                      <th scope="col">{t('lrn.field.employee')}</th><th scope="col">{t('lrn.field.course')}</th><th scope="col">{t('lrn.field.start')}</th><th scope="col">{t('lrn.field.status')}</th>
                      <th scope="col">{t('lrn.roster.overBudget')}</th><th scope="col"><span className="erp-visually-hidden">{t('lrn.field.actions')}</span></th>
                    </tr></thead>
                    <tbody>
                      {team.data.enrolments.map((e) => (
                        <tr key={e.id}>
                          <th scope="row"><Link href={`${LEARNING}/my?employmentId=${e.employmentId}`}><bdi>{who(e.employeeNo, e.name)}</bdi></Link></th>
                          <td><bdi>{e.courseCode}</bdi> {nameIn(e.courseName, locale)}</td>
                          <td>{when.time(e.startAt)}</td>
                          <td><EnrolmentChip status={e.status} /></td>
                          <td>{e.overBudget ? <span className="erp-lrn-warn">{t('lrn.team.overBudget')}</span> : <span className="erp-muted">{t('lrn.no')}</span>}</td>
                          <td>
                            <div className="erp-row erp-wrap">
                              {e.status === 'nominated' && <Link href="/approvals">{t('lrn.my.toApprovals')}</Link>}
                              {nominate(e.employmentId, e.employeeNo, e.name)}
                            </div>
                          </td>
                        </tr>))}
                    </tbody>
                  </table>
                </ScrollRegion>)}
            </section>
            <section className="erp-stack">
              <h2 id="erp-lrn-team-records">{t('lrn.team.records')}</h2>
              {team.data.recentRecords.length === 0 ? <EmptyState title={t('lrn.team.records.empty')}>{t('lrn.team.records.empty.body')}</EmptyState> : (
                <ScrollRegion label={t('lrn.team.records')}>
                  <table className="erp-table erp-lrn-table">
                    <caption className="erp-visually-hidden">{t('lrn.team.records')}</caption>
                    <thead><tr>
                      <th scope="col">{t('lrn.field.employee')}</th><th scope="col">{t('lrn.record.title')}</th><th scope="col">{t('lrn.record.completedOn')}</th><th scope="col">{t('lrn.record.outcome')}</th>
                      <th scope="col">{t('lrn.record.expiresOn')}</th><th scope="col"><span className="erp-visually-hidden">{t('lrn.field.actions')}</span></th>
                    </tr></thead>
                    <tbody>
                      {team.data.recentRecords.map((r) => (
                        <tr key={r.id}>
                          <th scope="row"><Link href={`${LEARNING}/my?employmentId=${r.employmentId}`}><bdi>{who(r.employeeNo, r.name)}</bdi></Link></th>
                          <td><bdi>{r.title}</bdi></td>
                          <td>{when.day(r.completedOn)}</td>
                          <td>{t(`lrn.outcome.${r.outcome}` as MessageKey)}</td>
                          <td>{r.expiresOn ? when.day(r.expiresOn) : ''}</td>
                          <td>{nominate(r.employmentId, r.employeeNo, r.name)}</td>
                        </tr>))}
                    </tbody>
                  </table>
                </ScrollRegion>)}
            </section>
          </>)}
      </div>
      {picking && <PickPerson title={picking === 'record' ? t('lrn.my.addExternal') : t('lrn.team.nominate')} onClose={() => setPicking(null)}
        onPick={(who) => { if (picking === 'record') setRecording(who); else setPerson(who); setPicking(null); }} />}
      {recording && <RecordDialog employmentId={recording.employmentId} person={recording.label} onClose={() => setRecording(null)} />}
      {person && !target && <PickSession person={person} onPick={setTarget} onClose={() => setPerson(null)} />}
      {person && target && <EnrolDialog target={target} employmentId={person.employmentId} personLabel={person.label} onClose={() => { setTarget(null); setPerson(null); }} />}
    </div>
  );
}

function PickSession({ person, onPick, onClose }: { person: Person; onPick: (target: EnrolTarget) => void; onClose: () => void }) {
  const { t } = useText();
  const { locale } = useLocaleSettings();
  const when = useWhen();
  const refusal = useLearningRefusal();
  const [chosen, setChosen] = useState('');
  const sessions = useQuery({ queryKey: ['hrm', 'learning', 'sessions', 'open'], queryFn: ({ signal }) => learningApi.sessions('open', signal) });
  const open = (sessions.data?.items ?? []).filter((x) => isBookable(x.session, systemClock.now()));
  const options = open.map(({ session: s, courseCode, courseName }) => ({ id: s.id, label: `${courseCode} ${nameIn(courseName, locale)} - ${when.time(s.startAt)}`.trim() }));
  const pick = () => {
    const row = open.find((x) => x.session.id === chosen);
    if (row) onPick({ sessionId: row.session.id, label: nameIn(row.courseName, locale), when: when.time(row.session.startAt) });
  };
  return (
    <Dialog title={t('lrn.team.pickTitle', { person: person.label })} isOpen onOpenChange={(isOpen) => { if (!isOpen) onClose(); }}
      actions={(close) => <>
        <Button variant="quiet" onPress={close}>{t('lrn.cancel')}</Button>
        <Button variant="primary" isDisabled={chosen === ''} onPress={pick}>{t('lrn.team.continue')}</Button>
      </>}>
      {sessions.isPending && <Skeleton lines={2} />}
      {sessions.isError && <Banner tone="danger" title={refusal(sessions.error)}>{null}</Banner>}
      {sessions.data && open.length === 0 && <p className="erp-muted">{t('lrn.team.noOpen')}</p>}
      {sessions.data && open.length > 0 && <SelectField label={t('lrn.team.session')} isRequired value={chosen} onChange={setChosen} options={options} />}
    </Dialog>
  );
}
