// The exit screens of the app (slice S1.71c Build items 13 to 15; FR-HRM-MOB-150, ONB-14 to -17, MUX-05, MUX-08, MSEC-10): handing in a resignation with the notice the server works out, its
// status, the exit interview, the handover tasks, what is still open and how far the settlement is (never an amount). The answers of the exit form are shown only while the person writes them:
// once sent, the screen says "sent" and nothing more. The screen holds the secure window.
import { useEffect, useState } from 'react';
import { View } from 'react-native';
import { RESIGN_NOTE_MAX, isDay } from '@erp/mobile-api-client';
import type { ExitForm, ExitInterview, ExitSummary, ReviewAnswers } from '@erp/mobile-api-client';
import { formatDay, formatNumber } from '@erp/mobile-i18n';
import type { ProofController } from '../files/proof';
import { holdSecureWindow } from '../files/secure';
import { Body, Button, Card, Chip, useLook } from '../shell/ui';
import type { Acted } from '../work/base';
import { FormField } from '../work/form';
import { Handover } from '../work/handover';
import { actedText, word } from '../work/says';
import { Choices, Field, styles } from '../work/ui';
import { useLoaded } from '../work/useLoaded';
import type { ExitController, FormSent } from './controller';

const TONES: Record<string, 'ok' | 'wait' | 'bad'> = { accepted: 'ok', completed: 'ok', rejected: 'bad', withdrawn: 'bad' };

/** One action at a time with its words: null after it went through. */
function useAct(onDone: () => void) {
  const { t } = useLook();
  const [message, setMessage] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const run = async (action: () => Promise<Acted<unknown>>) => {
    setBusy(true);
    try {
      const out = await action();
      const said = actedText(t, 'ex', out, 'ex.no_answer');
      setMessage(said);
      if (out.kind === 'done') onDone();
    } finally {
      setBusy(false);
    }
  };
  return { message, setMessage, busy, run };
}

export function ExitScreen({ controller, proof, asked = null, onLetters }: { controller: ExitController; proof: ProofController | null; asked?: string | null; onLetters: () => void }) {
  const { t } = useLook();
  useEffect(() => holdSecureWindow(), []);
  const { value, reload } = useLoaded(() => controller.summary(), [controller]);
  const [form, setForm] = useState<string | null>(null);
  if (form) return <FormScreen controller={controller} itemId={form} onBack={() => { setForm(null); reload(); }} />;
  if (value === null) return <Body muted>{t('ex.loading')}</Body>;
  if (value.kind !== 'server') return <Card title={t('nav.exit')}><Body>{t(value.kind === 'offline' ? 'ex.needs_connection' : 'ex.reason.generic')}</Body><Button label={t('ex.retry')} secondary onPress={reload} /></Card>;
  const x = value.value;
  // A notice may name another separation (HR staff are told of other people's exits): this page is only ever the person's own.
  if (asked !== null && x.separation?.id !== asked) return <Card title={t('nav.exit')}><Body>{t('ex.not_here')}</Body></Card>;
  return (
    <View style={styles.gap}>
      {x.separation ? <Status controller={controller} exit={x} onChanged={reload} /> : null}
      {x.interview.map((i) => <Interview key={i.itemId} controller={controller} item={i} onForm={() => setForm(i.itemId)} onChanged={reload} />)}
      <Tasks controller={controller} proof={proof} exit={x} onChanged={reload} />
      {x.open.length > 0 ? <Open exit={x} /> : null}
      {x.settlement ? (
        <Card title={t('ex.settlement')}>
          <Chip label={word(t, 'ex.settlement', x.settlement.status)} tone={x.settlement.status === 'in_preparation' ? 'wait' : 'ok'} />
          <Body muted>{t('ex.settlement.web')}</Body>
          <Button label={t('ex.letters')} secondary onPress={onLetters} />
        </Card>
      ) : null}
      {x.mayResign ? <Resign controller={controller} first={x} onSent={reload} /> : null}
      {!x.separation && !x.mayResign ? <Body muted>{t('ex.none')}</Body> : null}
    </View>
  );
}

function Status({ controller, exit, onChanged }: { controller: ExitController; exit: ExitSummary; onChanged: () => void }) {
  const { t, language } = useLook();
  const [sure, setSure] = useState(false);
  const { message, busy, run } = useAct(onChanged);
  const s = exit.separation;
  if (!s) return null;
  const back = s.withdrawInstanceId;
  return (
    <Card title={t(s.kind === 'resignation' ? 'ex.mine' : 'ex.leaving')}>
      <Chip label={word(t, 'ex.status', s.status)} tone={TONES[s.status] ?? 'wait'} />
      {s.submittedOn ? <Body muted>{t('ex.sent_on', { day: formatDay(language, s.submittedOn) })}</Body> : null}
      {s.lastWorkingDay ? <Body>{t('ex.last_day', { day: formatDay(language, s.lastWorkingDay) })}</Body> : null}
      {s.noticeDays !== null ? <Body>{t('ex.notice_days', { count: formatNumber(language, s.noticeDays) })}</Body> : null}
      {s.shortfallDays ? <Body>{t('ex.shortfall', { count: formatNumber(language, s.shortfallDays) })}</Body> : null}
      {s.status === 'accepted' && s.kind === 'resignation' ? <Body muted>{t('ex.accepted_note')}</Body> : null}
      {back ? <Button label={t(sure ? 'ex.withdraw.sure' : 'ex.withdraw')} secondary danger={sure} busy={busy} onPress={() => (sure ? void run(() => controller.withdraw(back)) : setSure(true))} /> : null}
      {message ? <Body>{message}</Body> : null}
    </Card>
  );
}

function Interview({ controller, item, onForm, onChanged }: { controller: ExitController; item: ExitInterview; onForm: () => void; onChanged: () => void }) {
  const { t, language } = useLook();
  const [note, setNote] = useState('');
  const { message, busy, run } = useAct(onChanged);
  const sent = item.form === 'sent';
  const closed = item.status !== 'pending';
  return (
    <Card title={item.title[language] ?? item.title.en ?? t('ex.interview')}>
      {item.day ? <Body>{t(item.kind === 'form' ? 'ex.form.by' : 'ex.meeting.day', { day: formatDay(language, item.day, true) })}</Body> : null}
      {item.kind === 'form' ? (
        <>
          {sent || closed ? <Chip label={t(sent ? 'ex.form.sent' : 'ex.item.closed')} tone="ok" /> : <Body muted>{t('ex.form.private')}</Body>}
          {!sent && !closed ? <Button label={t(item.form === 'draft' ? 'ex.form.go_on' : 'ex.form.start')} onPress={onForm} /> : null}
        </>
      ) : closed ? <Chip label={t('ex.meeting.confirmed')} tone="ok" /> : (
        <>
          <Field label={t('ex.meeting.note')} value={note} onChange={setNote} multiline maxLength={RESIGN_NOTE_MAX} />
          <Button label={t('ex.meeting.confirm')} busy={busy} onPress={() => void run(() => controller.confirmMeeting(item, note))} />
        </>
      )}
      {message ? <Body>{message}</Body> : null}
    </Card>
  );
}

function Tasks({ controller, proof, exit, onChanged }: { controller: ExitController; proof: ProofController | null; exit: ExitSummary; onChanged: () => void }) {
  const { t, language } = useLook();
  const { value } = useLoaded(() => controller.clearance(exit.interview), [controller, exit]);
  const items = value?.kind === 'server' ? value.value : [];
  const c = exit.checklist;
  if (!c && items.length === 0) return null;
  return (
    <View style={styles.gap}>
      {c ? <Card title={t('ex.checklist')}><Body>{t('ex.checklist.progress', { closed: formatNumber(language, c.closed), total: formatNumber(language, c.total) })}</Body></Card> : null}
      {items.length > 0 ? <Handover controller={controller} proof={proof} list={{ total: items.length, items }} onChanged={onChanged} /> : null}
    </View>
  );
}

function Open({ exit }: { exit: ExitSummary }) {
  const { t, language } = useLook();
  return (
    <Card title={t('ex.open')}>
      <Body muted>{t('ex.open.note')}</Body>
      {exit.open.map((o) => <Body key={o.source}>{`${word(t, 'ex.open', o.source)}: ${formatNumber(language, o.count)}`}</Body>)}
    </Card>
  );
}

function Resign({ controller, first, onSent }: { controller: ExitController; first: ExitSummary; onSent: () => void }) {
  const { t, language } = useLook();
  const [open, setOpen] = useState(false);
  const [lastDay, setLastDay] = useState('');
  const [reason, setReason] = useState<string | null>(null);
  const [note, setNote] = useState('');
  /** The server's answer for exactly the day in the field; a change of the day asks again before anything can be sent. */
  const [checked, setChecked] = useState<{ day: string; exit: ExitSummary } | null>(null);
  const reasons = useLoaded(() => (open ? controller.reasons() : Promise.resolve(null)), [controller, open]);
  const { message, setMessage, busy, run } = useAct(onSent);
  if (!open) return <Card title={t('ex.resign')}><Body muted>{t('ex.resign.intro')}</Body><Button label={t('ex.resign.open')} secondary onPress={() => setOpen(true)} /></Card>;
  const day = lastDay.trim();
  const check = async () => {
    if (day !== '' && !isDay(day)) { setMessage(t('ex.day_invalid')); return; }
    if (day === '' && first.notice?.days === null) { setMessage(t('ex.reason.no_notice_policy')); return; }
    const answer = await controller.summary(day || undefined);
    if (answer.kind !== 'server') { setMessage(t(answer.kind === 'offline' ? 'ex.needs_connection' : 'ex.reason.generic')); return; }
    if (day !== '' && answer.value.notice?.lastWorkingDay !== day) { setMessage(t('ex.reason.last_day_before_today')); return; }
    setMessage(null);
    setChecked({ day, exit: answer.value });
  };
  const notice = checked?.day === day ? checked.exit.notice : null;
  return (
    <Card title={t('ex.resign')}>
      {first.notice?.days ? <Body>{t('ex.notice_days', { count: formatNumber(language, first.notice.days) })}</Body> : null}
      <Field label={t('ex.resign.last_day')} value={lastDay} onChange={setLastDay} maxLength={10} />
      <Body muted>{t('ex.resign.last_day.help')}</Body>
      {reasons.value?.kind === 'server' ? <Choices value={reason} options={reasons.value.value.map((r) => ({ code: r.code, label: r.label[language] ?? r.label.en ?? r.code }))} onPick={setReason} /> : null}
      <Field label={t('ex.resign.note')} value={note} onChange={setNote} multiline maxLength={RESIGN_NOTE_MAX} />
      {notice ? (
        <>
          <Body>{t('ex.last_day', { day: notice.lastWorkingDay ? formatDay(language, notice.lastWorkingDay, true) : '' })}</Body>
          {notice.shortfallDays ? <Body>{t('ex.shortfall', { count: formatNumber(language, notice.shortfallDays) })}</Body> : null}
          <Body>{t('ex.resign.sure')}</Body>
          <Button label={t('ex.resign.send')} danger busy={busy} onPress={() => void run(() => controller.resign(day, reason, note))} />
        </>
      ) : <Button label={t('ex.resign.check')} onPress={() => void check()} />}
      <Button label={t('ex.cancel')} secondary onPress={() => { setOpen(false); setChecked(null); setNote(''); }} />
      {message ? <Body>{message}</Body> : null}
    </Card>
  );
}

function FormScreen({ controller, itemId, onBack }: { controller: ExitController; itemId: string; onBack: () => void }) {
  const { t } = useLook();
  const { value } = useLoaded(() => controller.form(itemId), [controller, itemId]);
  return (
    <View style={styles.gap}>
      <Button label={t('ex.back')} secondary onPress={onBack} />
      {value === null ? <Body muted>{t('ex.loading')}</Body>
        : value.kind !== 'server' ? <Body>{t(value.kind === 'offline' ? 'ex.needs_connection' : 'ex.reason.generic')}</Body>
        : value.value.canEdit ? <FormBody controller={controller} itemId={itemId} first={value.value} onSent={onBack} /> : <Body>{t('ex.form.sent')}</Body>}
    </View>
  );
}

function FormBody({ controller, itemId, first, onSent }: { controller: ExitController; itemId: string; first: ExitForm; onSent: () => void }) {
  const { t, language } = useLook();
  const [form, setForm] = useState(first);
  const [answers, setAnswers] = useState<ReviewAnswers>(first.answers);
  const [missing, setMissing] = useState<string[]>([]);
  const [message, setMessage] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const run = async (action: () => Promise<Acted<unknown> | FormSent>, done: (value: unknown) => void) => {
    setBusy(true);
    try {
      const out = await action();
      if (out.kind === 'missing') { setMissing(out.ids); setMessage(t('ex.form.missing')); }
      else {
        setMessage(actedText<unknown>(t, 'ex', out, 'ex.form.no_answer'));
        if (out.kind === 'done') done(out.value);
      }
    } finally {
      setBusy(false);
    }
  };
  return (
    <Card title={t('ex.interview')}>
      <Body muted>{t('ex.form.private')}</Body>
      {form.blocks.map((b) => <FormField key={b.id} block={b} language={language} value={answers[b.id]} readOnly={false} invalid={missing.includes(b.id)} onChange={(v) => setAnswers({ ...answers, [b.id]: v })} />)}
      {message ? <Body>{message}</Body> : null}
      <Button label={t('ex.form.send')} busy={busy} onPress={() => void run(() => controller.send(itemId, form, answers), onSent)} />
      <Button label={t('ex.form.save')} secondary busy={busy} onPress={() => void run(() => controller.save(form, answers), (v) => { setForm(v as ExitForm); setMessage(t('ex.form.saved')); })} />
    </Card>
  );
}
