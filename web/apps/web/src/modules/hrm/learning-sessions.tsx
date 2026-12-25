// Sessions (slice S1.50a; FR-HRM-LND-02): `/learning/sessions` the list HR works from (filter by status; open, change, cancel), `/learning/sessions/new` and `/:id/edit` the form, and
// `/learning/sessions/:id` the roster. The list is the learning service's answer; the roster and the results form are in their own files.
import { useState } from 'react';
import { Route, Routes, useNavigate } from 'react-router';
import { useQuery } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Button, EmptyState, ErrorPanel, Link, PageHeader, ScrollRegion, SelectField, Skeleton } from '@erp/ui';
import { useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { learningApi } from '../../api/learning';
import { useShell } from '../../shell/context';
import { SESSION_FILTERS, nameIn } from './learning-model';
import { LEARNING, SessionChip, isForbidden, useLearningRefusal, useWhen } from './learning-parts';
import { SessionActions } from './learning-session-actions';
import SessionForm from './learning-session-form';
import Roster from './learning-roster';
import './learning.css';
import './learning-messages';


export default function SessionsScreen() {
  return (
    <Routes>
      <Route index element={<SessionList />} />
      <Route path="new" element={<SessionForm />} />
      <Route path=":id/edit" element={<SessionForm />} />
      <Route path=":id" element={<Roster />} />
    </Routes>
  );
}

function SessionList() {
  const { t } = useText();
  const { can, writable } = useShell();
  const { locale } = useLocaleSettings();
  const navigate = useNavigate();
  const when = useWhen();
  const refusal = useLearningRefusal();
  const [status, setStatus] = useState('');
  useDocumentTitle(t('nav.learningSessions'));
  const allowed = can('hrm.course_sessions.read');
  const list = useQuery({ queryKey: ['hrm', 'learning', 'sessions', status], queryFn: ({ signal }) => learningApi.sessions(status, signal), enabled: allowed });
  const create = can('hrm.course_sessions.manage') && writable
    ? <Button variant="primary" onPress={() => { void navigate(`${LEARNING}/sessions/new`); }}>{t('lrn.sessions.new')}</Button> : undefined;
  const heading = <PageHeader title={t('nav.learningSessions')} description={t('lrn.sessions.description')} actions={create} />;
  if (!allowed) return <div className="erp-page">{heading}<EmptyState title={t('lrn.denied')}>{t('lrn.denied.body')}</EmptyState></div>;
  return (
    <div className="erp-page">
      {heading}
      <div className="erp-stack">
        <div className="erp-lrn-fields">
          <SelectField label={t('lrn.sessions.filter')} value={status} onChange={setStatus}
            options={SESSION_FILTERS.map((s) => ({ id: s, label: s === '' ? t('lrn.sessions.filter.all') : t(`lrn.session.${s}` as MessageKey) }))} />
        </div>
        {list.isPending && <Skeleton lines={6} />}
        {list.isError && (isForbidden(list.error) ? <EmptyState title={t('lrn.denied')}>{t('lrn.denied.body')}</EmptyState>
          : <ErrorPanel title={t('lrn.sessions.error')} message={refusal(list.error)} action={<Button onPress={() => { void list.refetch(); }}>{t('lrn.retry')}</Button>} />)}
        {list.data && list.data.items.length === 0 && <EmptyState title={t('lrn.sessions.empty')}>{t('lrn.sessions.empty.body')}</EmptyState>}
        {list.data && list.data.items.length > 0 && (
          <ScrollRegion label={t('nav.learningSessions')}>
            <table className="erp-table erp-lrn-table">
              <caption className="erp-visually-hidden">{t('nav.learningSessions')}</caption>
              <thead><tr>
                <th scope="col">{t('lrn.field.course')}</th><th scope="col">{t('lrn.field.start')}</th><th scope="col">{t('lrn.field.venue')}</th><th scope="col">{t('lrn.field.capacity')}</th>
                <th scope="col">{t('lrn.sessions.taken')}</th><th scope="col">{t('lrn.sessions.left')}</th><th scope="col">{t('lrn.sessions.waitlisted')}</th><th scope="col">{t('lrn.field.status')}</th>
                <th scope="col"><span className="erp-visually-hidden">{t('lrn.field.actions')}</span></th>
              </tr></thead>
              <tbody>
                {list.data.items.map(({ session: s, courseCode, courseName }) => {
                  const label = `${nameIn(courseName, locale)} ${when.time(s.startAt)}`.trim();
                  return (
                    <tr key={s.id}>
                      <th scope="row"><Link href={`${LEARNING}/sessions/${s.id}`}><bdi>{courseCode}</bdi> {nameIn(courseName, locale)}</Link></th>
                      <td>{when.time(s.startAt)}</td>
                      <td>{s.venue ? <bdi>{s.venue}</bdi> : <span className="erp-muted">{t('lrn.none')}</span>}</td>
                      <td>{s.capacity === null ? t('lrn.seats.unlimited') : s.capacity}</td>
                      <td>{s.seatsTaken}</td>
                      <td>{s.seatsLeft === null ? t('lrn.seats.unlimited') : s.seatsLeft}</td>
                      <td>{s.waitlisted}</td>
                      <td><SessionChip status={s.status} /></td>
                      <td><SessionActions session={s} label={label} /></td>
                    </tr>);
                })}
              </tbody>
            </table>
          </ScrollRegion>)}
      </div>
    </div>
  );
}
