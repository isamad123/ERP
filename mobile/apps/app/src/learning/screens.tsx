// The learning screens of the app (slice S1.71b Build item 7; FR-HRM-MOB-120, LND-10, MUX-05, MUX-08, OFF-01). Three tabs: what the person must do and where they are enrolled, their
// certificates and records, and the course catalogue with enrolment. They show what the controller and the server say; text from the catalogues (English and Urdu), logical layout only,
// status as a word plus a mark, a refusal in plain words. Without a connection the last answer is shown with its time; enrolling needs the server.
import { useState } from 'react';
import { Linking, StyleSheet, View } from 'react-native';
import { learningChip, learningReasonCode } from '@erp/mobile-api-client';
import type { CatalogueCourse, Certification, EnrolmentCheck, LearningSessionSummary, MyEnrolment, TrainingRequirement } from '@erp/mobile-api-client';
import { formatDay, formatNumber, hasMessage } from '@erp/mobile-i18n';
import type { Language, MessageKey } from '@erp/mobile-i18n';
import { theme } from '@erp/mobile-theme';
import { Body, Button, Card, Chip, colours, useLook, TextInput } from '../shell/ui';
import type { Translate } from '../shell/ui';
import type { LearningController, LearningView } from './controller';
import type { Acted, Loaded } from '../work/base';
import { useLoaded } from '../work/useLoaded';

type Tab = 'todo' | 'records' | 'courses';

const pick = (name: Record<string, string>, language: Language, fallback = '') => name[language] ?? name.en ?? Object.values(name)[0] ?? fallback;
const dayOf = (language: Language, iso: string) => (iso ? formatDay(language, iso.slice(0, 10)) : '');
const textOf = (t: Translate, key: string, fallback: MessageKey) => (hasMessage(key) ? t(key) : t(fallback));
export const learningReasonText = (t: Translate, code: string | null) => textOf(t, `ln.reason.${learningReasonCode(code)}`, 'ln.reason.generic');

/** A course link is opened by the phone's own browser, and only when it is an https address; the app never fetches it. */
export function openCourseLink(url: string | null): void {
  if (url && /^https:\/\//i.test(url)) void Linking.openURL(url);
}

export function LearningScreen({ controller }: { controller: LearningController }) {
  const { t, language } = useLook();
  const [tab, setTab] = useState<Tab>('todo');
  const { value, reload } = useLoaded(() => controller.load(), [controller]);
  const tabs: [Tab, MessageKey][] = [['todo', 'ln.tab.todo'], ['records', 'ln.tab.records'], ['courses', 'ln.tab.courses']];
  let content;
  if (value === null) content = <Body muted>{t('ln.loading')}</Body>;
  else if (value.kind === 'offline') content = <Card title={t('ln.title')}><Body muted>{t('ln.needs_connection')}</Body><Button label={t('ln.retry')} secondary onPress={reload} /></Card>;
  else if (value.kind === 'error') content = <Body>{learningReasonText(t, value.code)}</Body>;
  else content = tab === 'courses' ? <Courses controller={controller} onChanged={reload} offline={value.kind === 'kept'} /> : tab === 'records' ? <Records view={value.value} /> : <Todo view={value.value} controller={controller} onChanged={reload} offline={value.kind === 'kept'} />;
  return (
    <View style={styles.gap}>
      <View accessibilityRole="tablist" style={styles.row}>
        {tabs.map(([code, label]) => <Button key={code} label={t(label)} secondary={tab !== code} role="tab" selected={tab === code} onPress={() => setTab(code)} />)}
      </View>
      {value !== null && value.kind === 'kept' ? <Body muted>{t('ln.kept', { day: dayOf(language, value.savedAt) })}</Body> : null}
      {content}
    </View>
  );
}

function Todo({ view, controller, onChanged, offline }: { view: LearningView; controller: LearningController; onChanged: () => void; offline: boolean }) {
  const { t } = useLook();
  const open = view.requirements.filter((r) => r.status === 'due' || r.status === 'overdue');
  const over = offline ? [] : view.mine.enrolments.filter((e) => e.canGiveFeedback && e.rating === null);
  const active = view.mine.enrolments.filter((e) => ['nominated', 'enrolled', 'waitlisted'].includes(e.status));
  return (
    <View style={styles.gap}>
      <Card title={t('ln.required.title')}>
        {open.length === 0 ? <Body muted>{t('ln.required.none')}</Body> : open.map((r) => <RequirementLine key={r.id} row={r} />)}
      </Card>
      <Card title={t('ln.enrolments.title')}>
        {active.length === 0 ? <Body muted>{t('ln.enrolments.none')}</Body> : active.map((e) => <EnrolmentLine key={e.id} row={e} controller={controller} onChanged={onChanged} offline={offline} />)}
      </Card>
      {over.length > 0 ? <Card title={t('ln.feedback.title')}><Body muted>{t('ln.feedback.who')}</Body>{over.map((e) => <FeedbackLine key={e.id} row={e} controller={controller} onChanged={onChanged} />)}</Card> : null}
    </View>
  );
}

/** What the person thought of a session that is over (B164): one tap for the rating, a text if they like. */
function FeedbackLine({ row, controller, onChanged }: { row: MyEnrolment; controller: LearningController; onChanged: () => void }) {
  const { t, language, themeName } = useLook();
  const c = colours(themeName);
  const [rating, setRating] = useState(0);
  const [comment, setComment] = useState('');
  const { message, busy, run } = useStep();
  return (
    <View style={styles.item}>
      <Body>{pick(row.courseName, language, row.courseCode)}</Body>
      <View style={styles.row}>{[1, 2, 3, 4, 5].map((n) => <Button key={n} label={formatNumber(language, n)} secondary={rating !== n} role="tab" selected={rating === n} onPress={() => setRating(n)} />)}</View>
      {rating > 0 ? (
        <>
          <TextInput accessibilityLabel={t('ln.feedback.comment')} placeholder={t('ln.feedback.comment')} value={comment} onChangeText={setComment} multiline style={[styles.input, { borderColor: c.colorBorder, color: c.colorText }]} />
          <Button label={t('ln.feedback.send')} busy={busy} onPress={() => void run(controller.feedback(row.id, rating, comment), onChanged)} />
        </>
      ) : null}
      {message ? <Body>{message}</Body> : null}
    </View>
  );
}

function RequirementLine({ row }: { row: TrainingRequirement }) {
  const { t, language } = useLook();
  const chip = learningChip(row.status);
  return (
    <View style={styles.item} accessible accessibilityLabel={`${pick(row.courseName, language, row.courseCode)}, ${t(`ln.status.${chip.code}` as MessageKey)}`}>
      <Body>{pick(row.courseName, language, row.courseCode)}</Body>
      <View style={styles.row}>
        <Chip label={textOf(t, `ln.status.${chip.code}`, 'ln.status.other')} tone={chip.tone} />
        <Body muted>{row.status === 'overdue' ? t('ln.overdue_days', { days: formatNumber(language, row.daysOverdue) }) : t('ln.due', { day: dayOf(language, row.dueDate) })}</Body>
      </View>
    </View>
  );
}

/** One step of the person at the server: busy while it runs, and a refusal or a lost connection in words. */
function useStep() {
  const { t } = useLook();
  const [message, setMessage] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const run = async <T,>(call: Promise<Acted<T> | Loaded<T>>, done: (value: T) => void) => {
    setBusy(true);
    const out = await call;
    setBusy(false);
    if ('value' in out) done(out.value);
    else if (out.kind !== 'busy') setMessage(out.kind === 'offline' ? t('ln.needs_connection') : learningReasonText(t, out.code));
  };
  return { message, setMessage, busy, run };
}

function EnrolmentLine({ row, controller, onChanged, offline }: { row: MyEnrolment; controller: LearningController; onChanged: () => void; offline: boolean }) {
  const { t, language } = useLook();
  const { message, busy, run } = useStep();
  const chip = learningChip(row.status);
  return (
    <View style={styles.item}>
      <Body>{pick(row.courseName, language, row.courseCode)}</Body>
      <Body muted>{`${dayOf(language, row.startAt)}${row.venue ? ` · ${row.venue}` : ''}`}</Body>
      <Chip label={textOf(t, `ln.status.${chip.code}`, 'ln.status.other')} tone={chip.tone} />
      {row.status === 'waitlisted' ? <Body muted>{t('ln.waitlisted_note')}</Body> : null}
      {row.status === 'nominated' ? <Body muted>{t('ln.nominated_note')}</Body> : null}
      {row.url ? <Button label={t('ln.open_course')} secondary onPress={() => openCourseLink(row.url)} /> : null}
      {row.canWithdraw && !offline ? <Button label={t('ln.withdraw')} secondary busy={busy} onPress={() => void run(controller.withdraw(row.id), onChanged)} /> : null}
      {message ? <Body>{message}</Body> : null}
    </View>
  );
}

function Records({ view }: { view: LearningView }) {
  const { t, language } = useLook();
  return (
    <View style={styles.gap}>
      <Card title={t('ln.certs.title')}>
        {view.certifications.length === 0 ? <Body muted>{t('ln.certs.none')}</Body> : view.certifications.map((c) => <CertLine key={c.recordId} row={c} />)}
      </Card>
      <Card title={t('ln.records.title')}>
        {view.mine.records.length === 0 ? <Body muted>{t('ln.records.none')}</Body> : view.mine.records.map((r) => (
          <View key={r.id} style={styles.item} accessible>
            <Body>{r.title}</Body>
            <Body muted>{`${dayOf(language, r.completedOn)} · ${textOf(t, `ln.outcome.${r.outcome}`, 'ln.outcome.other')}${r.hours !== null ? ` · ${t('ln.hours', { hours: formatNumber(language, r.hours) })}` : ''}`}</Body>
          </View>
        ))}
      </Card>
    </View>
  );
}

function CertLine({ row }: { row: Certification }) {
  const { t, language } = useLook();
  const chip = learningChip(row.state);
  return (
    <View style={styles.item} accessible>
      <Body>{row.title}</Body>
      <View style={styles.row}>
        <Chip label={textOf(t, `ln.status.${chip.code}`, 'ln.status.other')} tone={chip.tone} />
        {row.expiresOn ? <Body muted>{t('ln.expires', { day: dayOf(language, row.expiresOn) })}</Body> : null}
      </View>
    </View>
  );
}

function Courses({ controller, onChanged, offline }: { controller: LearningController; onChanged: () => void; offline: boolean }) {
  const { t, language, themeName } = useLook();
  const c = colours(themeName);
  const [search, setSearch] = useState('');
  const [applied, setApplied] = useState('');
  const { value } = useLoaded(() => controller.catalogue(applied), [controller, applied]);
  if (offline) return <Body muted>{t('ln.courses.needs_connection')}</Body>;
  return (
    <View style={styles.gap}>
      <TextInput accessibilityLabel={t('ln.courses.search')} placeholder={t('ln.courses.search')} value={search} onChangeText={setSearch} onSubmitEditing={() => setApplied(search)} returnKeyType="search"
        style={[styles.input, { borderColor: c.colorBorder, color: c.colorText }]} />
      <Button label={t('ln.courses.find')} secondary onPress={() => setApplied(search)} />
      {value === null ? <Body muted>{t('ln.loading')}</Body>
        : value.kind === 'offline' ? <Body muted>{t('ln.courses.needs_connection')}</Body>
        : value.kind === 'error' ? <Body>{learningReasonText(t, value.code)}</Body>
        : value.value.length === 0 ? <Body muted>{t('ln.courses.none')}</Body>
        : value.value.map((course) => <CourseCard key={course.id} course={course} language={language} controller={controller} onChanged={onChanged} />)}
    </View>
  );
}

function CourseCard({ course, language, controller, onChanged }: { course: CatalogueCourse; language: Language; controller: LearningController; onChanged: () => void }) {
  const { t } = useLook();
  const [open, setOpen] = useState(false);
  const sessions = course.sessions.filter((s) => s.status === 'open' || s.status === 'planned');
  return (
    <Card title={pick(course.name, language, course.code)}>
      {pick(course.description, language) ? <Body muted>{pick(course.description, language)}</Body> : null}
      {course.durationHours !== null ? <Body muted>{t('ln.hours', { hours: formatNumber(language, course.durationHours) })}</Body> : null}
      {course.url ? <Button label={t('ln.open_course')} secondary onPress={() => openCourseLink(course.url)} /> : null}
      <Button label={open ? t('ln.sessions.hide') : t('ln.sessions.show', { count: formatNumber(language, sessions.length) })} secondary onPress={() => setOpen(!open)} />
      {open ? (sessions.length === 0 ? <Body muted>{t('ln.sessions.none')}</Body> : sessions.map((s) => <SessionLine key={s.id} session={s} controller={controller} onChanged={onChanged} />)) : null}
    </Card>
  );
}

function SessionLine({ session, controller, onChanged }: { session: LearningSessionSummary; controller: LearningController; onChanged: () => void }) {
  const { t, language } = useLook();
  const [check, setCheck] = useState<EnrolmentCheck | null>(null);
  const { message, setMessage, busy, run } = useStep();
  const enrol = () => run(controller.enrol(session.id), (seat) => { setMessage(t(seat.waitingForApproval ? 'ln.sent.approval' : seat.status === 'waitlisted' ? 'ln.sent.waitlist' : 'ln.sent.done')); onChanged(); });
  return (
    <View style={styles.item}>
      <Body>{`${dayOf(language, session.startAt)}${session.venue ? ` · ${session.venue}` : ''}`}</Body>
      {session.trainer ? <Body muted>{session.trainer}</Body> : null}
      {session.seatsLeft !== null ? <Body muted>{t('ln.seats', { count: formatNumber(language, session.seatsLeft) })}</Body> : null}
      {check === null ? <Button label={t('ln.check')} secondary busy={busy} onPress={() => void run(controller.check(session.id), setCheck)} /> : (
        <View style={styles.gap}>
          {check.reasons.map((r) => <Body key={r}>{textOf(t, `ln.reason.${learningReasonCode(r)}`, 'ln.reason.generic')}</Body>)}
          {check.allowed && check.willWaitlist ? <Body muted>{t('ln.will_waitlist')}</Body> : null}
          {check.allowed && check.overBudget ? <Body muted>{t('ln.over_budget')}</Body> : null}
          {check.allowed ? <Button label={t('ln.enrol')} busy={busy} onPress={() => void enrol()} /> : null}
        </View>
      )}
      {message ? <Body>{message}</Body> : null}
    </View>
  );
}

const styles = StyleSheet.create({
  gap: { gap: theme.scale.space3 },
  row: { flexDirection: 'row', alignItems: 'center', gap: theme.scale.space2, flexWrap: 'wrap' },
  item: { gap: theme.scale.space1, paddingVertical: theme.scale.space2 },
  input: { minHeight: theme.density.comfortable.touchTarget, borderWidth: theme.scale.borderWidth, borderRadius: theme.scale.radiusControl, paddingHorizontal: theme.scale.space3, fontSize: theme.scale.fontSizeMd },
});
