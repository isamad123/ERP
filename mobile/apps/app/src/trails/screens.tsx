// The person's own page of the work-time trail (slice S1.81e; CR-199 Part B2, R-1949, R-2266, R-2271; FR-HRM-ATT-43, -79, FR-HRM-MUX-05, -08): what holds now, the pause where the company allows
// it, the company's notice with who will see the trail and the person's answer, and one day of their own trail. A day is read when it is asked for and never kept; it is drawn as dots, without a
// line, a street map or any figure worked out from positions.
import { useEffect, useState } from 'react';
import { StyleSheet, View } from 'react-native';
import { plotTaskMap } from '@erp/mobile-api-client';
import type { TrailDay, TrailDecision } from '@erp/mobile-api-client';
import { formatDateTime, formatDay, formatTime } from '@erp/mobile-i18n';
import type { MessageKey } from '@erp/mobile-i18n';
import { theme } from '@erp/mobile-theme';
import { holdSecureWindow } from '../files/secure';
import { Body, Button, Card, Chip, colours, useLook } from '../shell/ui';
import type { Acted, Loaded } from '../work/base';
import { actedText, word } from '../work/says';
import { styles as shared } from '../work/ui';
import { useTrail } from './bar';
import type { TrailsController } from './controller';

const PLOT = theme.scale.space8 * 5;
const DOT = theme.scale.space2;
const DAY = 86_400_000;

export function TrailsScreen({ controller, timeZone }: { controller: TrailsController; timeZone: () => string }) {
  const { t, language } = useLook();
  const mood = useTrail(controller);
  const [message, setMessage] = useState<string | null>(null);
  const [busy, setBusy] = useState(true);
  const [sure, setSure] = useState(false);
  const { my, status } = controller;
  const run = async (action: () => Promise<unknown>) => {
    setBusy(true);
    try {
      const out = await action();
      setMessage(out === false ? t('tr.pause.none') : typeof out === 'object' ? actedText(t, 'tr', out as Acted<unknown>, 'tr.needs_connection') : null);
    } finally {
      setBusy(false);
      setSure(false);
    }
  };
  useEffect(() => {
    void controller.open().finally(() => setBusy(false));
  }, [controller]);
  if (!my) return <Body muted>{t(busy ? 'tr.loading' : 'tr.needs_connection')}</Body>;
  const { rules, session, notice } = my;
  const at = (v: string) => formatDateTime(language, new Date(v), timeZone());
  const answer = (decision: TrailDecision) => () => void run(() => controller.answer(decision));
  const resting = mood === 'pause' || mood === 'break';
  return (
    <View style={shared.gap}>
      <Card title={t('tr.now')}>
        {mood === 'none' || mood === 'ask' ? <Body>{my.why ? word(t, 'tr.why', my.why) : t('tr.ready')}</Body> : <Chip label={t(`tr.bar.${mood}` as MessageKey)} tone={mood === 'on' ? 'info' : 'wait'} />}
        {controller.recalled ? <Body muted>{t('tr.recalled', { at: at(controller.recalled) })}</Body> : null}
        {session?.thisPhone && status?.open ? <Body>{t('tr.running', { from: at(session.openedAt), to: at(session.mustCloseAt) })}</Body> : null}
        {session && !session.thisPhone ? <Body>{t('tr.other_phone')}</Body> : null}
        {status?.open && status.quiet && !resting && mood !== 'hidden' ? <Body>{word(t, 'tr.gap', status.quiet)}</Body> : null}
        {mood === 'hidden' || mood === 'blocked' || (status?.open && !status.precise) ? (
          <>
            <Body>{t(mood === 'hidden' ? 'tr.hidden.help' : 'tr.location.help')}</Body>
            <Button label={t('tr.allow')} secondary busy={busy} onPress={() => void run(() => controller.allowAgain())} />
          </>
        ) : null}
        {resting ? <Button label={t('tr.go_on')} busy={busy} onPress={() => void run(() => controller.pause(false))} />
          : status?.open && rules && rules.pauseMinutes > 0 && status.pauses < rules.pausesPerDay ? (
            <>
              <Button label={t('tr.pause')} secondary busy={busy} onPress={() => void run(() => controller.pause(true))} />
              <Body muted>{t('tr.pause.help', { minutes: rules.pauseMinutes, left: rules.pausesPerDay - status.pauses })}</Body>
            </>
          ) : null}
        {my.assignedUntil ? <Body muted>{t('tr.until', { day: formatDay(language, my.assignedUntil) })}</Body> : null}
        {rules ? <Body muted>{t('tr.rules', { minutes: rules.intervalMinutes, days: rules.retentionDays })}</Body> : null}
        {my.viewers.map((v, i) => <Body key={i} muted>{v[language] ?? v.en ?? ''}</Body>)}
        {message ? <Body>{message}</Body> : null}
      </Card>
      {notice ? (
        <Card title={notice.title}>
          <Body>{notice.body}</Body>
          <Body>{notice.whoSees[language] ?? notice.whoSees.en ?? ''}</Body>
          <Body muted>{t('tr.answer_seen')}</Body>
          {my.decision ? <Chip label={word(t, 'tr.decision', my.decision)} tone="info" /> : null}
          {my.decision === 'accepted' ? <Button label={t(sure ? 'tr.withdraw.sure' : 'tr.withdraw')} danger secondary={!sure} busy={busy} onPress={sure ? answer('withdrawn') : () => setSure(true)} /> : (
            <View style={shared.row}>
              <Button label={t('tr.accept')} busy={busy} onPress={answer('accepted')} />
              {my.decision ? null : <Button label={t('tr.decline')} secondary busy={busy} onPress={answer('declined')} />}
            </View>
          )}
        </Card>
      ) : null}
      <Day controller={controller} asOf={my.asOf} timeZone={timeZone} />
    </View>
  );
}

/** The day of the server's answer, or one before it, in the company's time zone as `yyyy-MM-dd`. */
const dayOf = (asOf: string, back: number, timeZone: string) => new Intl.DateTimeFormat('en-CA', { timeZone, year: 'numeric', month: '2-digit', day: '2-digit' }).format(new Date(Date.parse(asOf) - back * DAY));

function Day({ controller, asOf, timeZone }: { controller: TrailsController; asOf: string; timeZone: () => string }) {
  const { t, language, themeName } = useLook();
  const c = colours(themeName);
  const [back, setBack] = useState(0);
  const [day, setDay] = useState<Loaded<TrailDay> | null>(null);
  const [size, setSize] = useState(PLOT);
  const shown = day?.kind === 'server' ? day.value.sessions : [];
  useEffect(() => (shown.length > 0 ? holdSecureWindow() : undefined), [shown.length]);
  const show = (to: number) => {
    setBack(to);
    setDay(null);
    void controller.day(dayOf(asOf, to, timeZone())).then(setDay);
  };
  const time = (v: string) => (v ? formatTime(language, new Date(v), timeZone()) : '');
  const plot = plotTaskMap(null, shown.flatMap((s) => s.marks), size);
  return (
    <Card title={t('tr.day', { day: formatDay(language, dayOf(asOf, back, timeZone())) })}>
      <View style={shared.row}>
        <Button label={t('tr.day.before')} secondary onPress={() => show(back + 1)} />
        <Button label={t('tr.day.show')} secondary onPress={() => show(back)} />
        {back > 0 ? <Button label={t('tr.day.after')} secondary onPress={() => show(back - 1)} /> : null}
      </View>
      {day === null ? null : day.kind !== 'server' ? <Body>{t(day.kind === 'offline' ? 'tr.needs_connection' : 'tr.reason.generic')}</Body> : shown.length === 0 ? <Body muted>{t('tr.day.none')}</Body> : null}
      {plot.points.length > 0 ? (
        <View accessible accessibilityLabel={t('tr.day.plot')} onLayout={(e) => setSize(Math.min(PLOT, Math.round(e.nativeEvent.layout.width)))} style={[styles.plot, { height: size, borderColor: c.colorBorder }]}>
          {plot.points.map((p, i) => <View key={i} style={[styles.dot, { backgroundColor: c.colorPrimary, start: p.x - DOT / 2, top: p.y - DOT / 2 }]} />)}
        </View>
      ) : null}
      {shown.map((s, i) => (
        <View key={i} style={shared.item}>
          <Body>{s.closedAt ? t('tr.session', { from: time(s.openedAt), to: time(s.closedAt), reason: word(t, 'tr.close', s.closeReason ?? '') }) : t('tr.session.open', { from: time(s.openedAt) })}</Body>
          <Body muted>{t('tr.session.points', { kept: s.points, refused: s.refused })}</Body>
          {s.gaps.map((g, k) => <Body key={k}>{t('tr.session.gap', { from: time(g.from), to: time(g.to), reason: word(t, 'tr.gap', g.kind) })}</Body>)}
          {s.marks.length > 0 ? <Body muted>{t('tr.session.times', { times: s.marks.map((m) => time(m.at)).join(', ') })}</Body> : null}
        </View>
      ))}
    </Card>
  );
}

const styles = StyleSheet.create({
  // A drawing, not text: kept left to right in both languages.
  plot: { direction: 'ltr', width: '100%', maxWidth: PLOT, borderWidth: theme.scale.borderWidth, overflow: 'hidden' },
  dot: { position: 'absolute', width: DOT, height: DOT, borderRadius: DOT / 2 },
});
