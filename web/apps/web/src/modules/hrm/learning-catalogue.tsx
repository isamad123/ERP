// The course catalogue (slice S1.50a; FR-HRM-LND-01, LND-02): `/learning/catalogue`. A search box, the courses with their delivery, provider, duration, cost, prerequisites, competencies and (for
// an online course) the link, and under each its upcoming sessions with the seats left. "Enrol" opens the enrolment check and asks for the seat. With `?employmentId=` (a manager's
// link) the seat is asked for that person: a nomination. Words come from the lazy catalogue.
import { useEffect, useState } from 'react';
import { useSearchParams } from 'react-router';
import { useQuery } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, EmptyState, ErrorPanel, Link, PageHeader, ScrollRegion, Skeleton, TextField } from '@erp/ui';
import { useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { learningApi, type CatalogueCourse } from '../../api/learning';
import { systemClock } from '../../session/clock';
import { useShell } from '../../shell/context';
import { isBookable, nameIn } from './learning-model';
import { EnrolDialog, type EnrolTarget } from './learning-enrol';
import { Cost, Seats, SessionChip, isForbidden, useLearningRefusal, useNumber, useWhen } from './learning-parts';
import './learning.css';
import './learning-messages';

export default function CatalogueScreen() {
  const { t } = useText();
  const { can, writable } = useShell();
  const { locale } = useLocaleSettings();
  const when = useWhen();
  const refusal = useLearningRefusal();
  const [typed, setTyped] = useState('');
  const [search, setSearch] = useState('');
  const [target, setTarget] = useState<EnrolTarget | null>(null);
  const [params] = useSearchParams();
  const nominee = params.get('employmentId') ?? undefined;
  useDocumentTitle(t('nav.learningCatalogue'));
  useEffect(() => { const id = window.setTimeout(() => setSearch(typed), 250); return () => window.clearTimeout(id); }, [typed]);
  const allowed = can('hrm.courses.read');
  const list = useQuery({ queryKey: ['hrm', 'learning', 'catalogue', search], queryFn: ({ signal }) => learningApi.catalogue(search, signal), enabled: allowed });
  const canEnrol = writable && can('hrm.session_enrollments.request');
  const heading = <PageHeader title={t('nav.learningCatalogue')} description={t('lrn.catalogue.description')} />;
  if (!allowed) return <div className="erp-page">{heading}<EmptyState title={t('lrn.denied')}>{t('lrn.denied.body')}</EmptyState></div>;
  const now = systemClock.now();
  return (
    <div className="erp-page">
      {heading}
      <div className="erp-stack">
        {nominee && <Banner tone="info" title={t('lrn.catalogue.nominating')}>{t('lrn.catalogue.nominating.body')}</Banner>}
        <div className="erp-lrn-form"><TextField label={t('lrn.catalogue.search')} type="search" help={t('lrn.catalogue.search.help')} value={typed} onChange={setTyped} /></div>
        {list.isPending && <Skeleton lines={6} />}
        {list.isError && (isForbidden(list.error) ? <EmptyState title={t('lrn.denied')}>{t('lrn.denied.body')}</EmptyState>
          : <ErrorPanel title={t('lrn.catalogue.error')} message={refusal(list.error)} action={<Button onPress={() => { void list.refetch(); }}>{t('lrn.retry')}</Button>} />)}
        {list.data && list.data.length === 0 && <EmptyState title={t('lrn.catalogue.empty')}>{search ? t('lrn.catalogue.empty.search') : t('lrn.catalogue.empty.body')}</EmptyState>}
        {list.data && list.data.length > 0 && (
          <ul className="erp-lrn-courses" aria-label={t('lrn.catalogue.courses')}>
            {list.data.map((course) => (
              <li key={course.id} className="erp-card erp-lrn-course">
                <CourseCard course={course} locale={locale} />
                {course.sessions.length === 0 ? <p className="erp-muted">{t('lrn.catalogue.noSessions')}</p> : (
                  <ScrollRegion label={t('lrn.catalogue.sessionsOf', { course: nameIn(course.name, locale) })}>
                    <table className="erp-table erp-lrn-table">
                      <caption className="erp-visually-hidden">{t('lrn.catalogue.sessionsOf', { course: nameIn(course.name, locale) })}</caption>
                      <thead><tr>
                        <th scope="col">{t('lrn.field.start')}</th><th scope="col">{t('lrn.field.end')}</th><th scope="col">{t('lrn.field.venue')}</th><th scope="col">{t('lrn.field.trainer')}</th>
                        <th scope="col">{t('lrn.field.seats')}</th><th scope="col">{t('lrn.field.status')}</th><th scope="col"><span className="erp-visually-hidden">{t('lrn.field.actions')}</span></th>
                      </tr></thead>
                      <tbody>
                        {course.sessions.map((s) => (
                          <tr key={s.id}>
                            <th scope="row">{when.time(s.startAt)}</th>
                            <td>{when.time(s.endAt)}</td>
                            <td>{s.venue ? <bdi>{s.venue}</bdi> : <span className="erp-muted">{t('lrn.none')}</span>}</td>
                            <td>{s.trainer ? <bdi>{s.trainer}</bdi> : <span className="erp-muted">{t('lrn.none')}</span>}</td>
                            <td><Seats session={s} /></td>
                            <td><SessionChip status={s.status} /></td>
                            <td>{canEnrol && isBookable(s, now) && (
                              <Button variant="secondary" aria-label={t('lrn.enrol.for', { course: nameIn(course.name, locale), start: when.time(s.startAt) })}
                                onPress={() => setTarget({ sessionId: s.id, label: nameIn(course.name, locale), when: when.time(s.startAt) })}>{t('lrn.enrol.action')}</Button>)}</td>
                          </tr>))}
                      </tbody>
                    </table>
                  </ScrollRegion>)}
              </li>))}
          </ul>)}
      </div>
      {target && <EnrolDialog target={target} employmentId={nominee} onClose={() => setTarget(null)} />}
    </div>
  );
}

function CourseCard({ course, locale }: { course: CatalogueCourse; locale: string }) {
  const { t } = useText();
  const number = useNumber();
  const description = nameIn(course.description, locale);
  return (
    <>
      <h2>{nameIn(course.name, locale)} <span className="erp-muted"><bdi>{course.code}</bdi></span></h2>
      {description && <p>{description}</p>}
      <dl className="erp-facts">
        <dt>{t('lrn.field.delivery')}</dt><dd>{t(`lrn.delivery.${course.delivery}` as MessageKey)}</dd>
        <dt>{t('lrn.field.provider')}</dt><dd>{course.provider ? <bdi>{course.provider}</bdi> : <span className="erp-muted">{t('lrn.none')}</span>}</dd>
        <dt>{t('lrn.field.duration')}</dt><dd>{course.durationHours ? t('lrn.hours', { hours: number(course.durationHours) }) : <span className="erp-muted">{t('lrn.none')}</span>}</dd>
        <dt>{t('lrn.field.cost')}</dt><dd><Cost value={course.costPerParticipant} currency={course.currencyCode} /></dd>
        {course.awardsCertification && <><dt>{t('lrn.field.certification')}</dt><dd><bdi>{course.awardsCertification}</bdi></dd></>}
        {course.url && <><dt>{t('lrn.field.link')}</dt><dd><Link href={course.url} target="_blank" rel="noreferrer noopener">{t('lrn.link.open')}</Link></dd></>}
      </dl>
      {course.prerequisites.length > 0 && (
        <div><strong>{t('lrn.field.prerequisites')}</strong>
          <ul className="erp-lrn-tags" aria-label={t('lrn.field.prerequisites')}>{course.prerequisites.map((p) => <li key={p}><bdi>{p}</bdi></li>)}</ul></div>)}
      {course.competencies.length > 0 && (
        <div><strong>{t('lrn.field.competencies')}</strong>
          <ul className="erp-lrn-tags" aria-label={t('lrn.field.competencies')}>{course.competencies.map((p) => <li key={p}><bdi>{p}</bdi></li>)}</ul></div>)}
    </>
  );
}
