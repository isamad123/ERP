// The internal-jobs screens of the app (slice S1.71b Build item 9; FR-HRM-MOB-110, -111, REC-15, MUX-05, MUX-08, OFF-01). The company's open internal postings, one posting with its
// text and screening questions, the person's consent and application, and their own applications with the status and a withdraw. All text from the catalogues (English and Urdu),
// logical layout only, status as a word plus a mark, a refusal in plain words. Applying and withdrawing need a connection; no resume file is part of an internal application.
import { useState } from 'react';
import { StyleSheet, View } from 'react-native';
import { applicationChip, jobsReasonCode, plainLines } from '@erp/mobile-api-client';
import type { ApplyGap, JobAnswerValue, JobQuestion, MyApplication, PostingDetail, PostingRow } from '@erp/mobile-api-client';
import { formatDay, hasMessage } from '@erp/mobile-i18n';
import type { Language, MessageKey } from '@erp/mobile-i18n';
import { theme } from '@erp/mobile-theme';
import { Body, Button, Card, Chip, colours, useLook, TextInput } from '../shell/ui';
import type { Translate } from '../shell/ui';
import type { JobsController } from './controller';
import { useLoaded } from '../work/useLoaded';

const pick = (name: Record<string, string>, language: Language, fallback = '') => name[language] ?? name.en ?? Object.values(name)[0] ?? fallback;
const textOf = (t: Translate, key: string, fallback: MessageKey) => (hasMessage(key) ? t(key) : t(fallback));
export const jobsReasonText = (t: Translate, code: string | null) => textOf(t, `jb.reason.${jobsReasonCode(code)}`, 'jb.reason.generic');
const dayOf = (language: Language, iso: string | null) => (iso ? formatDay(language, iso.slice(0, 10)) : '');

type View_ = { kind: 'list' } | { kind: 'posting'; id: string };

export function JobsScreen({ controller }: { controller: JobsController }) {
  const { t } = useLook();
  const [tab, setTab] = useState<'open' | 'mine'>('open');
  const [view, setView] = useState<View_>({ kind: 'list' });
  if (view.kind === 'posting') return <PostingScreen controller={controller} id={view.id} onBack={() => setView({ kind: 'list' })} />;
  return (
    <View style={styles.gap}>
      <View accessibilityRole="tablist" style={styles.row}>
        <Button label={t('jb.tab.open')} secondary={tab !== 'open'} role="tab" selected={tab === 'open'} onPress={() => setTab('open')} />
        <Button label={t('jb.tab.mine')} secondary={tab !== 'mine'} role="tab" selected={tab === 'mine'} onPress={() => setTab('mine')} />
      </View>
      {tab === 'open' ? <Postings controller={controller} onOpen={(id) => setView({ kind: 'posting', id })} /> : <Applications controller={controller} />}
    </View>
  );
}

function Postings({ controller, onOpen }: { controller: JobsController; onOpen: (id: string) => void }) {
  const { t, language } = useLook();
  const { value, reload } = useLoaded(() => controller.postings(), [controller]);
  if (value === null) return <Body muted>{t('jb.loading')}</Body>;
  if (value.kind === 'offline') return <Card title={t('jb.title')}><Body muted>{t('jb.needs_connection')}</Body><Button label={t('jb.retry')} secondary onPress={reload} /></Card>;
  if (value.kind === 'error') return <Body>{jobsReasonText(t, value.code)}</Body>;
  if (value.value.items.length === 0) return <Card title={t('jb.title')}><Body muted>{t('jb.none')}</Body></Card>;
  return (
    <Card title={t('jb.title')}>
      {value.value.items.map((p) => <PostingLine key={p.id} row={p} language={language} onOpen={onOpen} />)}
    </Card>
  );
}

function PostingLine({ row, language, onOpen }: { row: PostingRow; language: Language; onOpen: (id: string) => void }) {
  const { t } = useLook();
  const where = [row.department, row.location].filter((x): x is string => x !== null).join(' · ');
  return (
    <View style={styles.item}>
      <Body>{row.title}</Body>
      {where ? <Body muted>{where}</Body> : null}
      {row.closesAt ? <Body muted>{t('jb.closes', { day: dayOf(language, row.closesAt) })}</Body> : null}
      {row.applied ? <Chip label={t('jb.applied')} tone="ok" /> : null}
      <Button label={t('jb.open')} secondary onPress={() => onOpen(row.id)} />
    </View>
  );
}

function PostingScreen({ controller, id, onBack }: { controller: JobsController; id: string; onBack: () => void }) {
  const { t } = useLook();
  const { value, reload } = useLoaded(() => controller.posting(id), [controller, id]);
  return (
    <View style={styles.gap}>
      <Button label={t('jb.back')} secondary onPress={onBack} />
      {value === null ? <Body muted>{t('jb.loading')}</Body>
        : value.kind === 'offline' ? <Body muted>{t('jb.needs_connection')}</Body>
        : value.kind === 'error' ? <Body>{jobsReasonText(t, value.code)}</Body>
        : <PostingBody controller={controller} posting={value.value} onApplied={reload} />}
    </View>
  );
}

function PostingBody({ controller, posting, onApplied }: { controller: JobsController; posting: PostingDetail; onApplied: () => void }) {
  const { t, language } = useLook();
  const [applying, setApplying] = useState(false);
  const lines = plainLines(posting.description);
  return (
    <Card title={posting.title}>
      {[posting.department, posting.location, posting.employmentType].filter((x): x is string => x !== null).map((x) => <Body key={x} muted>{x}</Body>)}
      {posting.closesAt ? <Body muted>{t('jb.closes', { day: dayOf(language, posting.closesAt) })}</Body> : null}
      {lines.map((l, i) => <Body key={`${i}-${l.slice(0, 12)}`}>{l}</Body>)}
      {posting.applied ? <Chip label={t('jb.applied')} tone="ok" />
        : applying ? <ApplyForm controller={controller} posting={posting} onDone={() => { setApplying(false); onApplied(); }} />
        : <Button label={t('jb.apply')} onPress={() => setApplying(true)} />}
    </Card>
  );
}

function ApplyForm({ controller, posting, onDone }: { controller: JobsController; posting: PostingDetail; onDone: () => void }) {
  const { t, language, themeName } = useLook();
  const c = colours(themeName);
  const [answers, setAnswers] = useState<Record<string, JobAnswerValue>>({});
  const [consent, setConsent] = useState(false);
  const [gaps, setGaps] = useState<ApplyGap[]>([]);
  const [message, setMessage] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const set = (qid: string, v: JobAnswerValue) => setAnswers({ ...answers, [qid]: v });
  const send = async () => {
    setBusy(true);
    try {
      const out = await controller.apply(posting, { consent, noticeVersion: posting.noticeVersion, answers });
      setGaps(out.kind === 'gaps' ? out.gaps : []);
      if (out.kind === 'gaps') setMessage(t('jb.form.gaps'));
      else if (out.kind === 'done') onDone();
      else if (out.kind === 'offline') setMessage(t('jb.needs_connection'));
      else if (out.kind === 'refused') setMessage(jobsReasonText(t, out.code));
    } finally {
      setBusy(false);
    }
  };
  const bad = (field: string) => gaps.some((g) => g.field === field);
  return (
    <View style={styles.gap}>
      <Body muted>{t('jb.form.profile_note')}</Body>
      {posting.questions.map((q) => <Question key={q.id} q={q} language={language} value={answers[q.id]} invalid={bad(q.id)} onChange={(v) => set(q.id, v)} border={bad(q.id) ? c.colorDanger : c.colorBorder} text={c.colorText} />)}
      {posting.noticeVersion !== null ? (
        <View style={styles.item}>
          <Body>{t('jb.form.consent', { version: posting.noticeVersion })}</Body>
          <Button label={consent ? t('jb.form.consent_given') : t('jb.form.consent_give')} secondary={!consent} role="tab" selected={consent} onPress={() => setConsent(!consent)} />
          {bad('consent') ? <Body>{t('jb.form.consent_needed')}</Body> : null}
        </View>
      ) : null}
      <Button label={t('jb.form.send')} busy={busy} onPress={() => void send()} />
      {message ? <Body>{message}</Body> : null}
    </View>
  );
}

function Question({ q, language, value, invalid, onChange, border, text }: { q: JobQuestion; language: Language; value: JobAnswerValue | undefined; invalid: boolean; onChange: (v: JobAnswerValue) => void; border: string; text: string }) {
  const { t } = useLook();
  const label = `${pick(q.text, language)}${q.required ? ' *' : ''}`;
  let control;
  if (q.kind === 'yes_no') {
    control = <View style={styles.row}>{(['yes', 'no'] as const).map((k) => <Button key={k} label={t(k === 'yes' ? 'jb.yes' : 'jb.no')} secondary={value !== (k === 'yes')} role="tab" selected={value === (k === 'yes')} onPress={() => onChange(k === 'yes')} />)}</View>;
  } else if (q.kind === 'choice' || q.kind === 'multi_choice') {
    const picked = Array.isArray(value) ? value : typeof value === 'string' ? [value] : [];
    control = (
      <View style={styles.row}>
        {q.options.map((o) => {
          const on = picked.includes(o.code);
          return <Button key={o.code} label={pick(o.label, language, o.code)} secondary={!on} role="tab" selected={on}
            onPress={() => onChange(q.kind === 'choice' ? o.code : on ? picked.filter((x) => x !== o.code) : [...picked, o.code])} />;
        })}
      </View>
    );
  } else {
    const long = q.kind === 'long_text';
    control = <TextInput accessibilityLabel={label} value={value === undefined ? '' : String(value)} multiline={long} keyboardType={q.kind === 'number' ? 'decimal-pad' : 'default'}
      onChangeText={onChange} style={[styles.input, long ? styles.multi : null, { borderColor: border, color: text }]} />;
  }
  return (
    <View style={styles.item}>
      <Body>{label}</Body>
      {control}
      {invalid ? <Body>{t(q.kind === 'number' && value !== undefined && String(value).trim() !== '' ? 'jb.form.number' : 'jb.form.required')}</Body> : null}
    </View>
  );
}

function Applications({ controller }: { controller: JobsController }) {
  const { t, language } = useLook();
  const { value, reload } = useLoaded(() => controller.applications(), [controller]);
  if (value === null) return <Body muted>{t('jb.loading')}</Body>;
  if (value.kind === 'offline') return <Card title={t('jb.mine.title')}><Body muted>{t('jb.needs_connection')}</Body><Button label={t('jb.retry')} secondary onPress={reload} /></Card>;
  if (value.kind === 'error') return <Body>{jobsReasonText(t, value.code)}</Body>;
  if (value.value.length === 0) return <Card title={t('jb.mine.title')}><Body muted>{t('jb.mine.none')}</Body></Card>;
  return <Card title={t('jb.mine.title')}>{value.value.map((a) => <ApplicationLine key={a.id} row={a} language={language} controller={controller} onChanged={reload} />)}</Card>;
}

function ApplicationLine({ row, language, controller, onChanged }: { row: MyApplication; language: Language; controller: JobsController; onChanged: () => void }) {
  const { t } = useLook();
  const [message, setMessage] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const chip = applicationChip(row.status);
  const withdraw = async () => {
    setBusy(true);
    try {
      const out = await controller.withdraw(row.id);
      if (out.kind === 'done') onChanged();
      else if (out.kind === 'offline') setMessage(t('jb.needs_connection'));
      else if (out.kind === 'refused') setMessage(jobsReasonText(t, out.code));
    } finally {
      setBusy(false);
    }
  };
  return (
    <View style={styles.item}>
      <Body>{row.postingTitle}</Body>
      <View style={styles.row}>
        <Chip label={textOf(t, `jb.status.${chip.code}`, 'jb.status.other')} tone={chip.tone} />
        {row.submittedAt ? <Body muted>{t('jb.sent_on', { day: dayOf(language, row.submittedAt) })}</Body> : null}
      </View>
      {row.status === 'active' ? <Button label={t('jb.withdraw')} secondary busy={busy} onPress={() => void withdraw()} /> : null}
      {message ? <Body>{message}</Body> : null}
    </View>
  );
}


const styles = StyleSheet.create({
  gap: { gap: theme.scale.space3 },
  row: { flexDirection: 'row', alignItems: 'center', gap: theme.scale.space2, flexWrap: 'wrap' },
  item: { gap: theme.scale.space1, paddingVertical: theme.scale.space2 },
  input: { minHeight: theme.density.comfortable.touchTarget, borderWidth: theme.scale.borderWidth, borderRadius: theme.scale.radiusControl, paddingHorizontal: theme.scale.space3, fontSize: theme.scale.fontSizeMd },
  multi: { minHeight: theme.density.comfortable.touchTarget * 2, textAlignVertical: 'top' },
});
