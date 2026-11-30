// The session form (slice S1.50a; FR-HRM-LND-02): `/learning/sessions/new` and `/learning/sessions/:id/edit`. Start and end are clock times of the company's time zone; the capacity is
// empty for no limit. The server checks again (period, capacity below the seats already taken, a session that can no longer be changed).
import { useState } from 'react';
import { useNavigate, useParams } from 'react-router';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { parseDate } from '@internationalized/date';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, DateField, EmptyState, ErrorPanel, PageHeader, SelectField, Skeleton, TextField, useToast } from '@erp/ui';
import { useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { learningApi, type LearningSession } from '../../api/learning';
import { useShell } from '../../shell/context';
import { checkSession, emptySession, nameIn, sessionBody, sessionDraftOf, type SessionDraft } from './learning-model';
import { LEARNING, isForbidden, isMissing, useLearningRefusal } from './learning-parts';
import { todayIn } from '../hr/policies-model';
import './learning.css';
import './learning-messages';

export default function SessionFormScreen() {
  const { id } = useParams();
  const { t } = useText();
  const { can } = useShell();
  const { timeZone } = useLocaleSettings();
  const navigate = useNavigate();
  const refusal = useLearningRefusal();
  const allowed = can('hrm.course_sessions.manage');
  useDocumentTitle(id ? t('lrn.sessions.editTitle') : t('lrn.sessions.newTitle'));
  const back = <Button variant="quiet" onPress={() => { void navigate(`${LEARNING}/sessions`); }}>{t('lrn.sessions.back')}</Button>;
  const heading = <PageHeader title={id ? t('lrn.sessions.editTitle') : t('lrn.sessions.newTitle')} description={t('lrn.sessions.form.description')} actions={back} />;
  const existing = useQuery({ queryKey: ['hrm', 'learning', 'session', id ?? ''], queryFn: ({ signal }) => learningApi.session(id as string, signal), enabled: allowed && !!id });
  if (!allowed) return <div className="erp-page">{heading}<EmptyState title={t('lrn.denied')}>{t('lrn.denied.body')}</EmptyState></div>;
  if (id && existing.isPending) return <div className="erp-page">{heading}<Skeleton lines={6} /></div>;
  if (id && existing.isError) {
    return (
      <div className="erp-page">{heading}
        {isMissing(existing.error) ? <EmptyState title={t('lrn.sessions.gone')}>{t('lrn.sessions.gone.body')}</EmptyState>
          : isForbidden(existing.error) ? <EmptyState title={t('lrn.denied')}>{t('lrn.denied.body')}</EmptyState>
            : <ErrorPanel title={t('lrn.sessions.error')} message={refusal(existing.error)} action={<Button onPress={() => { void existing.refetch(); }}>{t('lrn.retry')}</Button>} />}
      </div>);
  }
  const session = existing.data?.session;
  return <div className="erp-page">{heading}<SessionForm session={session} initial={session ? sessionDraftOf(session, timeZone) : emptySession(todayIn(timeZone))} timeZone={timeZone} /></div>;
}

function SessionForm({ session, initial, timeZone }: { session: LearningSession | undefined; initial: SessionDraft; timeZone: string }) {
  const { t } = useText();
  const { writable } = useShell();
  const { locale } = useLocaleSettings();
  const navigate = useNavigate();
  const toast = useToast();
  const refusal = useLearningRefusal();
  const queryClient = useQueryClient();
  const [draft, setDraft] = useState<SessionDraft>(initial);
  const [tried, setTried] = useState(false);
  const [message, setMessage] = useState<string | null>(null);
  const courses = useQuery({ queryKey: ['hrm', 'learning', 'courses'], queryFn: ({ signal }) => learningApi.courses(signal), staleTime: 60_000 });
  const patch = (change: Partial<SessionDraft>) => setDraft((d) => ({ ...d, ...change }));
  const errors = tried ? checkSession(draft, timeZone) : {};
  const say = (key: string | undefined) => (key ? t(key as MessageKey) : null);
  const save = useMutation({
    mutationFn: () => (session ? learningApi.updateSession(session.id, sessionBody(draft, timeZone, session.rowVersion)) : learningApi.createSession(sessionBody(draft, timeZone))),
    onSuccess: async (saved) => {
      toast.success(session ? t('lrn.sessions.saved') : t('lrn.sessions.created'));
      await queryClient.invalidateQueries({ queryKey: ['hrm', 'learning'] });
      void navigate(`${LEARNING}/sessions/${saved.id}`, { replace: true });
    },
    onError: (e) => setMessage(refusal(e)),
  });
  const submit = () => {
    setTried(true);
    if (Object.keys(checkSession(draft, timeZone)).length > 0) { setMessage(t('lrn.fix')); return; }
    setMessage(null);
    save.mutate();
  };
  const active = (courses.data ?? []).filter((c) => c.isActive || c.id === draft.courseId);
  return (
    <div className="erp-lrn-form">
      {message && <Banner tone="danger" title={message}>{null}</Banner>}
      {courses.isError && <ErrorPanel title={t('lrn.sessions.courses.error')} message={refusal(courses.error)} action={<Button onPress={() => { void courses.refetch(); }}>{t('lrn.retry')}</Button>} />}
      <SelectField label={t('lrn.field.course')} isRequired value={draft.courseId} onChange={(v) => patch({ courseId: v })} error={say(errors.course)}
        options={active.map((c) => ({ id: c.id, label: `${c.code} ${nameIn(c.nameI18n, locale)}`.trim() }))} />
      <div className="erp-lrn-fields">
        <DateField label={t('lrn.sessions.startDate')} isRequired value={draft.startDate ? parseDate(draft.startDate) : null} onChange={(v) => patch({ startDate: v ? v.toString() : '' })} error={say(errors.start)} />
        <TextField label={t('lrn.sessions.startTime')} help={t('lrn.sessions.time.help')} isRequired isCode inputMode="numeric" maxLength={5} value={draft.startTime} onChange={(v) => patch({ startTime: v })} error={say(errors.start)} />
        <DateField label={t('lrn.sessions.endDate')} isRequired value={draft.endDate ? parseDate(draft.endDate) : null} onChange={(v) => patch({ endDate: v ? v.toString() : '' })} error={say(errors.end)} />
        <TextField label={t('lrn.sessions.endTime')} isRequired isCode inputMode="numeric" maxLength={5} value={draft.endTime} onChange={(v) => patch({ endTime: v })} error={say(errors.end)} />
      </div>
      <TextField label={t('lrn.field.venue')} maxLength={200} value={draft.venue} onChange={(v) => patch({ venue: v })} />
      <TextField label={t('lrn.field.trainer')} maxLength={200} value={draft.trainer} onChange={(v) => patch({ trainer: v })} />
      <TextField label={t('lrn.field.capacity')} help={t('lrn.sessions.capacity.help')} isCode inputMode="numeric" value={draft.capacity} onChange={(v) => patch({ capacity: v })} error={say(errors.capacity)} />
      <div className="erp-row erp-wrap">
        <Button variant="primary" isDisabled={!writable} isPending={save.isPending} onPress={submit}>{t('lrn.save')}</Button>
        <Button variant="quiet" onPress={() => { void navigate(`${LEARNING}/sessions`); }}>{t('lrn.cancel')}</Button>
      </div>
    </div>
  );
}
