// The attendance screens of the app (slice S1.68a Build items 1 to 5 and 7; FR-HRM-MOB-40 to -47, ATT-43, ATT-56, ATT-63, ATT-79, OFF-05, OFF-08, OFF-14, MUX-05, MUX-08). They show
// what the controller and the server say: punch buttons and today's punches with their state, the location notice, the month as a calendar, one day, the exceptions and the
// correction form. All text from the catalogues (English and Urdu), logical layout only, status as text plus a mark (never colour alone), large touch targets.
import { useCallback, useEffect, useState } from 'react';
import { Pressable, StyleSheet, View } from 'react-native';
import { EXCEPTION_OWNER_TYPE, REGULARIZATION_OWNER_TYPE, dayChip, reasonCode, shiftMonth } from '@erp/mobile-api-client';
import type { DayView, ExceptionRow, MonthDay, MonthView, NoFix, NoticeView, PunchDirection, PunchView, RequestRow, ReturnedReview, Tone } from '@erp/mobile-api-client';
import { formatDay, formatMonth, formatNumber, formatTime, hasMessage } from '@erp/mobile-i18n';
import type { Language, MessageKey } from '@erp/mobile-i18n';
import { theme } from '@erp/mobile-theme';
import { Body, Button, Card, Chip, Row, colours, touchTarget, useLook, Text, TextInput } from '../shell/ui';
import type { Translate } from '../shell/ui';
import type { AttendanceController, Loaded } from './controller';
import { ProofSection } from '../files/ProofSection';
import type { ProofController } from '../files/proof';

export interface AttendanceScreenProps {
  controller: AttendanceController;
  /** The company's time zone (`GET /api/kernel/me`). */
  timeZone: () => string;
  /** The company allows offline time (the policy the phone holds): only then may a text promise that something is sent later (R-2279 c). */
  sendsLater: () => boolean;
  /** Proof files on a correction and the answer to a returned review (S1.68c, R-1020); without it those blocks are not shown. */
  proof?: ProofController;
  /** The part to open first: the message about a published roster opens the coming shifts. */
  start?: 'today' | 'shifts';
  /** Whose shifts the message is about. */
  of?: string | null;
}

type View_ = { kind: 'today' } | { kind: 'shifts'; of?: string | null } | { kind: 'month'; month: string | null } | { kind: 'day'; date: string } | { kind: 'correct'; date: string | null; exception: ExceptionRow | null } | { kind: 'exceptions' };

/** A text by a key built at run time (a server code or a result word), or the fallback when the catalogue has none: the raw code is never shown. */
export function textOf(t: Translate, key: string, fallback: MessageKey, values?: Record<string, string | number>): string {
  return hasMessage(key) ? t(key, values) : t(fallback, values);
}

const time = (language: Language, iso: string | null, zone: string) => (iso ? formatTime(language, new Date(iso), zone) : '');

export function AttendanceScreen({ controller, timeZone, sendsLater, proof, start = 'today', of }: AttendanceScreenProps) {
  const { t } = useLook();
  const [view, setView] = useState<View_>({ kind: start, of });
  let content;
  if (view.kind === 'month') content = <MonthScreen controller={controller} timeZone={timeZone()} start={view.month} onDay={(date) => setView({ kind: 'day', date })} />;
  else if (view.kind === 'day') content = <DayScreen controller={controller} timeZone={timeZone()} date={view.date} onCorrect={(date, exception) => setView({ kind: 'correct', date, exception })} proof={proof} />;
  else if (view.kind === 'correct') content = <CorrectionForm controller={controller} date={view.date} exception={view.exception} later={sendsLater()} onDone={() => setView({ kind: 'today' })} />;
  else if (view.kind === 'exceptions') content = <ExceptionsScreen controller={controller} proof={proof} onExplain={(exception) => setView({ kind: 'correct', date: exception.workDate, exception })} />;
  else if (view.kind === 'shifts') content = <ShiftsScreen controller={controller} of={view.of} />;
  else content = <TodayScreen controller={controller} timeZone={timeZone()} later={sendsLater()} />;
  const tabs: [View_['kind'], MessageKey][] = [['today', 'att.tab.today'], ['shifts', 'att.tab.shifts'], ['month', 'att.tab.month'], ['exceptions', 'att.tab.exceptions'], ['correct', 'att.tab.correct']];
  return (
    <View style={styles.gap}>
      <View accessibilityRole="tablist" style={styles.row}>
        {tabs.map(([kind, label]) => (
          <Button key={kind} label={t(label)} secondary={view.kind !== kind} role="tab" selected={view.kind === kind}
            onPress={() => setView(kind === 'month' ? { kind: 'month', month: null } : kind === 'correct' ? { kind: 'correct', date: null, exception: null } : ({ kind } as View_))} />
        ))}
      </View>
      {content}
    </View>
  );
}

// ------------------------------------------------------------------ today: punch buttons, the notice, the punches on this phone
function TodayScreen({ controller, timeZone, later }: { controller: AttendanceController; timeZone: string; later: boolean }) {
  const { t, language, themeName } = useLook();
  const [notice, setNotice] = useState<NoticeView | null>(null);
  const [pendingDirection, setPendingDirection] = useState<PunchDirection | null>(null);
  const [busy, setBusy] = useState(false);
  const [last, setLast] = useState<{ view: PunchView; location: NoFix | null } | null>(null);
  const [punches, setPunches] = useState<PunchView[]>([]);
  const [message, setMessage] = useState<MessageKey | null>(null);
  const [reason, setReason] = useState('');

  const refresh = useCallback(async () => setPunches(await controller.punches()), [controller]);
  useEffect(() => {
    void refresh();
    void controller.loadNotice();
  }, [controller, refresh]);

  const punch = async (direction: PunchDirection) => {
    setBusy(true);
    setMessage(null);
    try {
      const outcome = await controller.punch(direction, reason);
      if (outcome.kind === 'notice') {
        setNotice(outcome.notice);
        setPendingDirection(direction);
      } else if (outcome.kind === 'unavailable') {
        setMessage('att.unavailable');
      } else if (outcome.kind === 'sent') {
        setLast(outcome);
        setReason('');
      }
      await refresh();
    } finally {
      setBusy(false);
    }
  };

  const accept = async () => {
    const answer = await controller.acceptNotice();
    if (answer === 'offline') {
      setMessage('att.notice.needs_connection');
      return;
    }
    if (answer === 'changed') {
      setNotice(await controller.loadNotice());
      return;
    }
    setNotice(null);
    if (pendingDirection) await punch(pendingDirection);
    setPendingDirection(null);
  };

  if (notice?.notice) {
    return (
      <Card title={notice.notice.title} label={t('att.notice.label')}>
        <Body>{notice.notice.body}</Body>
        <Body muted>{t('att.notice.why')}</Body>
        <Button label={t('att.notice.accept')} onPress={() => void accept()} />
        <Button label={t('att.notice.later')} secondary onPress={() => { setNotice(null); setPendingDirection(null); }} />
        {message ? <Body>{t(message)}</Body> : null}
      </Card>
    );
  }

  const recent = punches.slice(0, 12);
  return (
    <View style={styles.gap}>
      <Card title={t('att.punch.title')}>
        <View style={styles.big}>
          <BigButton label={t('att.punch.in')} busy={busy} onPress={() => void punch('in')} />
          <BigButton label={t('att.punch.out')} busy={busy} onPress={() => void punch('out')} />
        </View>
        <Row>
          <Button label={t('att.punch.break_out')} secondary busy={busy} onPress={() => void punch('break_out')} />
          <Button label={t('att.punch.break_in')} secondary busy={busy} onPress={() => void punch('break_in')} />
        </Row>
        <TextInput accessibilityLabel={t('att.punch.reason')} placeholder={t('att.punch.reason_hint')} value={reason} onChangeText={setReason} maxLength={500}
          style={[styles.input, { borderColor: colours(themeName).colorBorder, color: colours(themeName).colorText }]} />
        {busy ? <Body muted>{t('att.punch.locating')}</Body> : null}
        {message ? <Body>{t(message)}</Body> : null}
      </Card>
      {last ? <LastPunch view={last.view} location={last.location} timeZone={timeZone} later={later} onSettings={() => controller.openLocationSettings()} /> : null}
      <Card title={t('att.punches.title')}>
        {recent.length === 0 ? <Body muted>{t('att.punches.empty')}</Body> : recent.map((p) => (
          <PunchRow key={p.key} view={p} timeZone={timeZone} language={language} onDiscard={p.state === 'rejected' ? async () => { await controller.discard(p.key); await refresh(); } : undefined} />
        ))}
      </Card>
    </View>
  );
}

function BigButton({ label, busy, onPress }: { label: string; busy: boolean; onPress: () => void }) {
  const { themeName, primary } = useLook();
  const c = colours(themeName);
  return (
    <Pressable accessibilityRole="button" accessibilityLabel={label} accessibilityState={{ busy, disabled: busy }} disabled={busy} onPress={onPress}
      style={[styles.bigButton, { backgroundColor: primary ?? c.colorPrimary }]}>
      <Text style={[styles.bigText, { color: c.colorOnPrimary }]}>{label}</Text>
    </Pressable>
  );
}

const STATE_KEY: Record<PunchView['state'], MessageKey> = {
  captured: 'att.state.captured', uploading: 'att.state.uploading', accepted: 'att.state.accepted', flagged: 'att.state.flagged', in_review: 'att.state.in_review', rejected: 'att.state.rejected',
};

/** Why a punch was refused. One refused only for coming late is lost: the person must know that, and what to do (S1.81e, review M4). */
const punchReason = (t: Translate, reason: string | null) => {
  const code = reasonCode(reason);
  return textOf(t, `att.reason.${['online_only', 'too_old', 'offline_not_allowed'].includes(code) ? 'late_punch' : code}`, 'att.reason.generic');
};

/** What the server said about the last punch, in plain words, with the next step (MUX-08). */
function LastPunch({ view, location, timeZone, later, onSettings }: { view: PunchView; location: NoFix | null; timeZone: string; later: boolean; onSettings: () => void }) {
  const { t, language } = useLook();
  const lines: string[] = [];
  if (view.result) lines.push(textOf(t, `att.result.${view.result}`, 'att.result.other'));
  if (view.distanceM !== null && view.result !== 'inside' && view.result !== 'field_duty') lines.push(t('att.result.distance', { metres: formatNumber(language, Math.round(view.distanceM)) }));
  if (view.accuracyM !== null) lines.push(t('att.result.accuracy', { metres: formatNumber(language, Math.max(1, Math.round(view.accuracyM))) }));
  if (view.state === 'rejected') lines.push(punchReason(t, view.reason));
  if (view.exceptionKind) lines.push(textOf(t, `att.flag.${view.exceptionKind}`, 'att.flag.other'));
  if (view.review) lines.push(textOf(t, `att.review.${view.review}`, 'att.review.other'));
  if (view.state === 'captured' || view.state === 'uploading') lines.push(t(later ? 'att.punch.kept_on_phone' : 'att.punch.connect_now'));
  if (view.clockFlagged) lines.push(t('att.clock.flagged', { minutes: formatNumber(language, Math.round(Math.abs(view.skewSeconds ?? 0) / 60)) }));
  if (view.duplicate) lines.push(t('att.punch.duplicate'));
  return (
    <Card title={t('att.last.title')}>
      <Chip label={t(STATE_KEY[view.state])} tone={view.tone} />
      <Body>{t('att.last.captured', { time: time(language, view.capturedAt, timeZone) })}</Body>
      {view.receivedAt && view.sentLater ? <Body>{t('att.last.received', { time: time(language, view.receivedAt, timeZone) })}</Body> : null}
      {lines.map((line) => <Body key={line}>{line}</Body>)}
      {location ? <Body muted>{t(`att.location.${location}` as MessageKey)}</Body> : null}
      {location === 'permission_denied' || location === 'services_disabled' ? <Button label={t('att.location.open_settings')} secondary onPress={onSettings} /> : null}
    </Card>
  );
}

function PunchRow({ view, timeZone, language, onDiscard }: { view: PunchView; timeZone: string; language: Language; onDiscard?: () => Promise<void> }) {
  const { t } = useLook();
  const direction = view.direction ? t(`att.punch.${view.direction}` as MessageKey) : '';
  const both = view.receivedAt && view.sentLater ? t('att.row.both', { captured: time(language, view.capturedAt, timeZone), received: time(language, view.receivedAt, timeZone) }) : time(language, view.capturedAt, timeZone);
  return (
    <View accessible accessibilityLabel={`${direction} ${both} ${t(STATE_KEY[view.state])}`} style={styles.listRow}>
      <Row>
        <Body>{direction}</Body>
        <Body muted>{both}</Body>
        <Chip label={t(STATE_KEY[view.state])} tone={view.tone} />
      </Row>
      {view.state === 'rejected' ? <Body muted>{punchReason(t, view.reason)}</Body> : null}
      {onDiscard ? <Button label={t('att.punches.discard')} secondary onPress={() => void onDiscard()} /> : null}
    </View>
  );
}

// ------------------------------------------------------------------ the month (Build item 2)
const TONE_MARK: Record<Tone, string> = { ok: '✓', wait: '…', bad: '!', info: 'i' };
/** The marks of a day's flags in the calendar (the words are in the cell's accessible name). */
const FLAG_MARK = { locked: '🔒', other: '•' } as const;

function useLoaded<T>(load: () => Promise<Loaded<T>>, deps: readonly unknown[]): Loaded<T> | null {
  const [state, setState] = useState<Loaded<T> | null>(null);
  useEffect(() => {
    let live = true;
    setState(null);
    void load().then((v) => { if (live) setState(v); });
    return () => { live = false; };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, deps);
  return state;
}

function LoadState({ state }: { state: Loaded<unknown> | null }) {
  const { t } = useLook();
  if (state === null) return <Body muted>{t('att.loading')}</Body>;
  if (state.kind === 'offline') return <Body muted>{t('att.offline_nothing_kept')}</Body>;
  if (state.kind === 'error') return <Body>{textOf(t, state.code, 'att.error')}</Body>;
  return null;
}

function MonthScreen({ controller, timeZone, start, onDay }: { controller: AttendanceController; timeZone: string; start: string | null; onDay: (date: string) => void }) {
  const { t, language, themeName } = useLook();
  const [month, setMonth] = useState<string | null>(start);
  const state = useLoaded(() => controller.month(month ?? undefined), [controller, month]);
  if (!state || state.kind === 'offline' || state.kind === 'error') return <LoadState state={state} />;
  const view: MonthView = state.value;
  return (
    <View style={styles.gap}>
      <Row>
        <Button label={t('att.month.previous')} secondary onPress={() => setMonth(shiftMonth(view.month, -1))} />
        <Text accessibilityRole="header" style={[styles.monthTitle, { color: colours(themeName).colorText }]}>{formatMonth(language, view.month)}</Text>
        {view.today && view.month < view.today.slice(0, 7) ? <Button label={t('att.month.next')} secondary onPress={() => setMonth(shiftMonth(view.month, 1))} /> : null}
      </Row>
      {state.kind === 'cache' ? <Body muted>{t('att.month.from_phone')}</Body> : null}
      <View style={styles.grid}>
        {view.days.map((d) => <DayCell key={d.date} day={d} language={language} timeZone={timeZone} onPress={() => onDay(d.date)} />)}
      </View>
      {view.days.length === 0 ? <Body muted>{t('att.month.empty')}</Body> : null}
    </View>
  );
}

function flagsText(t: Translate, flags: readonly string[]): string {
  return flags.map((f) => textOf(t, `att.flag_day.${f}`, 'att.flag_day.other')).join(', ');
}

function DayCell({ day, language, timeZone, onPress }: { day: MonthDay; language: Language; timeZone: string; onPress: () => void }) {
  const { t, themeName } = useLook();
  const c = colours(themeName);
  const chip = dayChip(day);
  const word = textOf(t, `att.chip.${chip.code}`, 'att.chip.not_processed');
  const hours = day.firstIn ? `${time(language, day.firstIn, timeZone)}–${time(language, day.lastOut, timeZone)}` : '';
  const label = [formatDay(language, day.date, true), word, hours, flagsText(t, day.flags)].filter(Boolean).join('. ');
  const fill = { ok: c.colorSuccessSubtle, wait: c.colorWarningSubtle, bad: c.colorDangerSubtle, info: c.colorInfoSubtle }[chip.tone];
  return (
    <Pressable accessibilityRole="button" accessibilityLabel={label} onPress={onPress} style={[styles.cell, { backgroundColor: fill, borderColor: c.colorBorder }]}>
      <Text style={[styles.cellDay, { color: c.colorText }]}>{formatNumber(language, Number(day.date.slice(8, 10)))}</Text>
      <Text importantForAccessibility="no" style={[styles.cellWord, { color: c.colorText }]}>{`${TONE_MARK[chip.tone]} ${word}`}</Text>
      {day.flags.length > 0 ? <Text importantForAccessibility="no" style={[styles.cellWord, { color: c.colorText }]}>{day.flags.includes('locked') ? FLAG_MARK.locked : FLAG_MARK.other}</Text> : null}
    </Pressable>
  );
}

// ------------------------------------------------------------------ the shifts of the coming days (G25, R-3785; FR-HRM-ATT-07)
function ShiftsScreen({ controller, of }: { controller: AttendanceController; of?: string | null }) {
  const { t, language } = useLook();
  const state = useLoaded(() => controller.planned(of), [controller, of]);
  if (state?.kind !== 'server') return <LoadState state={state} />;
  const named = (names: Record<string, string>, code: string) => names[language] ?? names.en ?? code;
  return (
    <Card title={state.value.of ?? t('att.tab.shifts')}>
      {state.value.days.map((d) => (
        <View key={d.date} accessible style={styles.listRow}>
          <Body>{formatDay(language, d.date, true)}</Body>
          <Body muted>{[
            d.shift ? named(d.shift.name, d.shift.code) : textOf(t, `att.chip.${d.dayType}`, 'att.items.none'),
            d.shift?.start && d.shift.end ? `${d.shift.start.slice(0, 5)}–${d.shift.end.slice(0, 5)}` : '',
            ...d.notes.map((n) => named(n, '')),
          ].filter(Boolean).join(' · ')}</Body>
        </View>
      ))}
    </Card>
  );
}

// ------------------------------------------------------------------ one day (Build item 2, ATT-79)
function DayScreen({ controller, timeZone, date, onCorrect, proof }: { controller: AttendanceController; timeZone: string; date: string; onCorrect: (date: string, exception: ExceptionRow | null) => void; proof?: ProofController }) {
  const { t, language } = useLook();
  const state = useLoaded(() => controller.day(date), [controller, date]);
  const [positions, setPositions] = useState<string[] | null>(null);
  if (!state || state.kind === 'offline' || state.kind === 'error') return <LoadState state={state} />;
  const view: DayView = state.value;
  const chip = dayChip({ result: view.day?.result ?? null });
  const showPositions = async () => {
    const answer = await controller.positions(date);
    setPositions(answer.kind === 'server' ? answer.value.map((p) => t('att.day.position', { time: time(language, p.at, timeZone), lat: p.latitude.toFixed(5), lon: p.longitude.toFixed(5) })) : [t('att.day.needs_connection')]);
  };
  return (
    <View style={styles.gap}>
      <Card title={formatDay(language, date, true)}>
        <Chip label={textOf(t, `att.chip.${chip.code}`, 'att.chip.not_processed')} tone={chip.tone} />
        {view.day?.shift ? <Body>{t('att.day.shift', { name: view.day.shift.name[language] ?? view.day.shift.name.en ?? view.day.shift.code })}</Body> : null}
        {view.day?.firstIn ? <Body>{t('att.day.in_out', { first: time(language, view.day.firstIn, timeZone), last: time(language, view.day.lastOut, timeZone) })}</Body> : null}
        {view.day?.workedMinutes ? <Body>{t('att.day.worked', { hours: formatNumber(language, Math.floor(view.day.workedMinutes / 60)), minutes: formatNumber(language, view.day.workedMinutes % 60) })}</Body> : null}
        {view.day?.lateMinutes ? <Body>{t('att.day.late', { minutes: formatNumber(language, view.day.lateMinutes) })}</Body> : null}
        {view.day?.earlyMinutes ? <Body>{t('att.day.early', { minutes: formatNumber(language, view.day.earlyMinutes) })}</Body> : null}
        {view.day?.overtimeMinutes ? <Body>{t('att.day.overtime', { minutes: formatNumber(language, view.day.overtimeMinutes) })}</Body> : null}
        {view.locked ? <Body>{t('att.day.locked')}</Body> : null}
      </Card>
      <Card title={t('att.day.events')}>
        {(view.events ?? []).length === 0 ? <Body muted>{t('att.day.no_events')}</Body> : (view.events ?? []).map((e) => (
          <Body key={e.id}>{t('att.day.event', {
            time: time(language, e.at, timeZone), direction: textOf(t, `att.punch.${e.direction}`, 'att.punch.other'), source: textOf(t, `att.source.${e.source}`, 'att.source.other'),
            result: e.locationResult ? textOf(t, `att.result.${e.locationResult}`, 'att.result.other') : '',
          })}</Body>
        ))}
        <Button label={t('att.day.show_positions')} secondary onPress={() => void showPositions()} />
        {positions ? (positions.length === 0 ? <Body muted>{t('att.day.no_positions')}</Body> : positions.map((p) => <Body key={p}>{p}</Body>)) : null}
      </Card>
      <ItemsCard exceptions={view.exceptions} requests={view.requests} onExplain={(x) => onCorrect(date, x)} proof={proof} />
      {!view.locked ? <Button label={t('att.day.correct')} onPress={() => onCorrect(date, null)} /> : null}
    </View>
  );
}

function ItemsCard({ exceptions, requests, onExplain, proof }: { exceptions: ExceptionRow[] | null; requests: RequestRow[] | null; onExplain: (x: ExceptionRow) => void; proof?: ProofController }) {
  const { t, language } = useLook();
  const [proofFor, setProofFor] = useState<string | null>(null);
  return (
    <Card title={t('att.items.title')}>
      {(exceptions ?? []).map((x) => (
        <View key={x.id} style={styles.listRow}>
          <Row>
            <Body>{textOf(t, `att.flag.${x.kind}`, 'att.flag.other')}</Body>
            <Chip label={textOf(t, `att.exception.${x.status}`, 'att.exception.other')} tone={x.status === 'open' ? 'wait' : x.status === 'rejected' ? 'bad' : 'ok'} />
          </Row>
          <Body muted>{formatDay(language, x.workDate)}</Body>
          {x.status === 'open' && !x.location ? <Button label={t('att.items.explain')} secondary onPress={() => onExplain(x)} /> : null}
        </View>
      ))}
      {(requests ?? []).map((r) => (
        <View key={r.id} style={styles.listRow}>
          <Row>
            <Body>{t('att.items.request', { date: formatDay(language, r.workDate) })}</Body>
            <Chip label={textOf(t, `att.request.${r.status}`, 'att.request.other')} tone={r.status === 'approved' ? 'ok' : r.status === 'submitted' ? 'wait' : 'bad'} />
          </Row>
          <Body muted>{r.reason}</Body>
          {proof && r.status === 'submitted' ? <Button label={t(proofFor === r.id ? 'att.proof.hide' : 'att.proof.add')} secondary onPress={() => setProofFor(proofFor === r.id ? null : r.id)} /> : null}
          {proof && proofFor === r.id ? <ProofSection proof={proof} ownerType={REGULARIZATION_OWNER_TYPE} ownerId={r.id} canAdd /> : null}
        </View>
      ))}
      {(exceptions ?? []).length + (requests ?? []).length === 0 ? <Body muted>{t('att.items.none')}</Body> : null}
    </Card>
  );
}

// ------------------------------------------------------------------ exceptions of the month (MOB-42, ATT-56)
function ExceptionsScreen({ controller, onExplain, proof }: { controller: AttendanceController; onExplain: (x: ExceptionRow) => void; proof?: ProofController }) {
  const state = useLoaded(() => controller.month(), [controller]);
  if (!state || state.kind === 'offline' || state.kind === 'error') return <LoadState state={state} />;
  return (
    <View style={styles.gap}>
      {proof ? <ReturnedReviews controller={controller} proof={proof} /> : null}
      <ItemsCard exceptions={state.value.exceptions} requests={state.value.requests} onExplain={onExplain} proof={proof} />
    </View>
  );
}

// ------------------------------------------------------------------ a returned location review (review S1.68 L2, R-1020)
function ReturnedReviews({ controller, proof }: { controller: AttendanceController; proof: ProofController }) {
  const { t, language, themeName } = useLook();
  const border = colours(themeName).colorBorder;
  const ink = colours(themeName).colorText;
  const state = useLoaded(() => controller.returnedReviews(), [controller]);
  const [open, setOpen] = useState<ReturnedReview | null>(null);
  const [reason, setReason] = useState('');
  const [message, setMessage] = useState<string | null>(null);
  const [sent, setSent] = useState<string[]>([]);
  if (!state || state.kind !== 'server') return null;
  const rows = state.value.filter((r) => !sent.includes(r.id));
  if (rows.length === 0) return message ? <Body>{message}</Body> : null;
  const send = async (review: ReturnedReview) => {
    const out = await controller.answerReview(review, reason);
    if (out.kind === 'done') { setSent([...sent, review.id]); setOpen(null); setReason(''); setMessage(t('att.returned.sent')); }
    else if (out.kind === 'gaps') setMessage(t('att.correct.gap.reason'));
    else if (out.kind === 'offline') setMessage(t('lv.needs_connection'));
    else setMessage(textOf(t, `att.reason.${reasonCode(out.code)}`, 'att.reason.generic'));
  };
  return (
    <Card title={t('att.returned.title')}>
      <Body muted>{t('att.returned.note')}</Body>
      {rows.map((r) => (
        <View key={r.id} style={styles.listRow}>
          <Body>{`${textOf(t, `att.flag.${r.kind}`, 'att.flag.other')} (${formatDay(language, r.workDate)})`}</Body>
          {open?.id === r.id ? (
            <>
              <TextInput accessibilityLabel={t('att.correct.reason')} value={reason} onChangeText={setReason} multiline maxLength={500} style={[styles.input, { borderColor: border, color: ink }]} />
              <ProofSection proof={proof} ownerType={EXCEPTION_OWNER_TYPE} ownerId={r.id} canAdd />
              <Button label={t('att.returned.send')} onPress={() => void send(r)} />
            </>
          ) : <Button label={t('att.returned.answer')} secondary onPress={() => { setOpen(r); setReason(r.reason ?? ''); setMessage(null); }} />}
        </View>
      ))}
      {message ? <Body>{message}</Body> : null}
    </Card>
  );
}

// ------------------------------------------------------------------ the correction form (Build item 3; ATT-56, ATT-63)
function CorrectionForm({ controller, date, exception, later, onDone }: { controller: AttendanceController; date: string | null; exception: ExceptionRow | null; later: boolean; onDone: () => void }) {
  const { t, themeName } = useLook();
  const border = colours(themeName).colorBorder;
  const ink = colours(themeName).colorText;
  const [workDate, setWorkDate] = useState(date ?? '');
  const [inTime, setInTime] = useState('');
  const [outTime, setOutTime] = useState('');
  const [nextDay, setNextDay] = useState(false);
  const [reason, setReason] = useState('');
  const [result, setResult] = useState<string | null>(null);
  const [sending, setSending] = useState(false);
  const submit = async () => {
    setSending(true);
    const answer = await controller.requestCorrection({ workDate: workDate || null, exceptionId: exception?.id ?? null, inTime: inTime || null, outTime: outTime || null, outNextDay: nextDay, reason })
      .finally(() => setSending(false));
    if (answer.kind === 'busy') return;
    if (answer.kind === 'gaps') setResult(answer.gaps.map((g) => t(`att.correct.gap.${g}` as MessageKey)).join(' '));
    else if (answer.kind === 'unavailable') setResult(t('att.unavailable'));
    else {
      const item = answer.item;
      setResult(item.state === 'rejected' ? textOf(t, `att.reason.${reasonCode(item.reason)}`, 'att.reason.generic') : t(item.state === 'accepted' ? 'att.correct.sent' : later ? 'att.correct.queued' : 'att.correct.connect_now'));
    }
  };
  return (
    <Card title={exception ? t('att.correct.explain_title') : t('att.correct.title')}>
      {exception ? <Body>{textOf(t, `att.flag.${exception.kind}`, 'att.flag.other')}</Body> : null}
      <TextInput accessibilityLabel={t('att.correct.date')} placeholder={t('att.correct.date_hint')} value={workDate} onChangeText={setWorkDate} editable={!exception} style={[styles.input, { borderColor: border, color: ink }]} />
      <TextInput accessibilityLabel={t('att.correct.in')} placeholder={t('att.correct.time_hint')} value={inTime} onChangeText={setInTime} style={[styles.input, { borderColor: border, color: ink }]} />
      <TextInput accessibilityLabel={t('att.correct.out')} placeholder={t('att.correct.time_hint')} value={outTime} onChangeText={setOutTime} style={[styles.input, { borderColor: border, color: ink }]} />
      <Button label={nextDay ? t('att.correct.next_day_on') : t('att.correct.next_day_off')} secondary onPress={() => setNextDay(!nextDay)} />
      <TextInput accessibilityLabel={t('att.correct.reason')} value={reason} onChangeText={setReason} multiline maxLength={500} style={[styles.input, { borderColor: border, color: ink }]} />
      <Body muted>{later ? `${t('att.correct.note')} ${t('att.correct.later')}` : t('att.correct.note')}</Body>
      <Button label={t('att.correct.send')} busy={sending} onPress={() => void submit()} />
      {result ? <Body>{result}</Body> : null}
      <Button label={t('att.correct.back')} secondary onPress={onDone} />
    </Card>
  );
}

const styles = StyleSheet.create({
  gap: { gap: theme.scale.space3 },
  row: { flexDirection: 'row', flexWrap: 'wrap', gap: theme.scale.space2 },
  big: { flexDirection: 'row', gap: theme.scale.space3 },
  bigButton: { flex: 1, minHeight: touchTarget * 2, justifyContent: 'center', alignItems: 'center', borderRadius: theme.scale.radiusCard },
  bigText: { fontSize: theme.scale.fontSize2xl, fontWeight: 'bold' },
  input: { minHeight: touchTarget, borderWidth: theme.scale.borderWidth, borderRadius: theme.scale.radiusControl, paddingHorizontal: theme.scale.space2, textAlign: 'auto' },
  listRow: { gap: theme.scale.space1, paddingVertical: theme.scale.space1 },
  monthTitle: { fontSize: theme.scale.fontSizeLg, fontWeight: 'bold', flexGrow: 1, textAlign: 'center' },
  grid: { flexDirection: 'row', flexWrap: 'wrap', gap: theme.scale.space1 },
  cell: { minHeight: touchTarget * 1.5, minWidth: touchTarget * 1.5, flexBasis: '13%', flexGrow: 1, padding: theme.scale.space1, borderWidth: theme.scale.borderWidth, borderRadius: theme.scale.radiusControl },
  cellDay: { fontSize: theme.scale.fontSizeMd, fontWeight: 'bold' },
  cellWord: { fontSize: theme.scale.fontSizeSm },
});
