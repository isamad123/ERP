// The performance screens of the app (slice S1.71b Build item 8; FR-HRM-MOB-130, -131, PRF-11, MUX-05, MUX-08, OFF-01, FR-XM-32). Goals with progress updates, the reviews the person is
// asked to give (their own self-assessment, or a person in their team that the server assigned to them), the form of a review rendered natively, and the person's own released result.
// All text from the catalogues (English and Urdu), logical layout only, status as a word plus a mark, a refusal in plain words. Typed answers stay on the phone as a draft; sending needs
// a connection. The form has only the fields the company's form has: nothing from tasks or locations is on it.
import { useEffect, useRef, useState } from 'react';
import { StyleSheet, TextInput, View } from 'react-native';
import { goalChip, performanceReasonCode, reviewChip } from '@erp/mobile-api-client';
import type { MyCycle, MyReviewResult, PerformanceGoal, ReviewAnswers, ReviewAnswerValue, ReviewBlock, ReviewForm, ReviewTask } from '@erp/mobile-api-client';
import { formatDay, formatNumber, hasMessage } from '@erp/mobile-i18n';
import type { Language, MessageKey } from '@erp/mobile-i18n';
import { theme } from '@erp/mobile-theme';
import { Body, Button, Card, Chip, colours, useLook } from '../shell/ui';
import type { Translate } from '../shell/ui';
import type { PerformanceController } from './controller';
import { useLoaded } from '../work/useLoaded';

const pick = (name: Record<string, string>, language: Language, fallback = '') => name[language] ?? name.en ?? Object.values(name)[0] ?? fallback;
const textOf = (t: Translate, key: string, fallback: MessageKey) => (hasMessage(key) ? t(key) : t(fallback));
export const performanceReasonText = (t: Translate, code: string | null) => textOf(t, `prf.reason.${performanceReasonCode(code)}`, 'prf.reason.generic');
const percent = (language: Language, fraction: number) => formatNumber(language, Math.round(fraction * 1000) / 10);

type View_ = { kind: 'home' } | { kind: 'form'; assignmentId: string } | { kind: 'result'; cycle: MyCycle };

export function PerformanceScreen({ controller }: { controller: PerformanceController }) {
  const { t } = useLook();
  const [view, setView] = useState<View_>({ kind: 'home' });
  const [tab, setTab] = useState<'goals' | 'reviews'>('reviews');
  if (view.kind === 'form') return <ReviewFormScreen controller={controller} assignmentId={view.assignmentId} onBack={() => setView({ kind: 'home' })} />;
  if (view.kind === 'result') return <ResultScreen controller={controller} cycle={view.cycle} onBack={() => setView({ kind: 'home' })} />;
  return (
    <View style={styles.gap}>
      <View accessibilityRole="tablist" style={styles.row}>
        <Button label={t('prf.tab.reviews')} secondary={tab !== 'reviews'} role="tab" selected={tab === 'reviews'} onPress={() => setTab('reviews')} />
        <Button label={t('prf.tab.goals')} secondary={tab !== 'goals'} role="tab" selected={tab === 'goals'} onPress={() => setTab('goals')} />
      </View>
      {tab === 'reviews' ? <Reviews controller={controller} onOpen={(id) => setView({ kind: 'form', assignmentId: id })} /> : <Goals controller={controller} onResult={(cycle) => setView({ kind: 'result', cycle })} />}
    </View>
  );
}

// ------------------------------------------------------------------ reviews to give
function Reviews({ controller, onOpen }: { controller: PerformanceController; onOpen: (id: string) => void }) {
  const { t, language } = useLook();
  const { value, reload } = useLoaded(() => controller.reviews(), [controller]);
  if (value === null) return <Body muted>{t('prf.loading')}</Body>;
  if (value.kind === 'offline') return <Card title={t('prf.title')}><Body muted>{t('prf.needs_connection')}</Body><Button label={t('prf.retry')} secondary onPress={reload} /></Card>;
  if (value.kind === 'error') return <Body>{performanceReasonText(t, value.code)}</Body>;
  const open = value.value.filter((r) => r.status !== 'cancelled');
  if (open.length === 0) return <Card title={t('prf.reviews.title')}><Body muted>{t('prf.reviews.none')}</Body></Card>;
  return (
    <Card title={t('prf.reviews.title')}>
      {open.map((r) => <ReviewLine key={r.assignmentId} row={r} language={language} onOpen={onOpen} />)}
    </Card>
  );
}

function ReviewLine({ row, language, onOpen }: { row: ReviewTask; language: Language; onOpen: (id: string) => void }) {
  const { t } = useLook();
  const chip = reviewChip(row.status);
  const who = row.reviewType === 'self' ? t('prf.type.self') : row.subjectName ?? row.subjectNo ?? textOf(t, `prf.type.${row.reviewType}`, 'prf.type.other');
  return (
    <View style={styles.item}>
      <Body>{who}</Body>
      <Body muted>{`${row.cycleName}${row.reviewType === 'self' ? '' : ` · ${textOf(t, `prf.type.${row.reviewType}`, 'prf.type.other')}`}${row.dueDate ? ` · ${t('prf.due', { day: formatDay(language, row.dueDate.slice(0, 10)) })}` : ''}`}</Body>
      <Chip label={textOf(t, `prf.status.${chip.code}`, 'prf.status.other')} tone={chip.tone} />
      <Button label={row.answerable && row.status !== 'submitted' ? t('prf.open_review') : t('prf.view_review')} secondary={!row.answerable} onPress={() => onOpen(row.assignmentId)} />
    </View>
  );
}

// ------------------------------------------------------------------ goals
function Goals({ controller, onResult }: { controller: PerformanceController; onResult: (cycle: MyCycle) => void }) {
  const { t, language } = useLook();
  const { value, reload } = useLoaded(() => controller.cycles(), [controller]);
  const [cycleId, setCycleId] = useState<string | null>(null);
  if (value === null) return <Body muted>{t('prf.loading')}</Body>;
  if (value.kind === 'offline') return <Card title={t('prf.title')}><Body muted>{t('prf.needs_connection')}</Body><Button label={t('prf.retry')} secondary onPress={reload} /></Card>;
  if (value.kind === 'error') return <Body>{performanceReasonText(t, value.code)}</Body>;
  const cycles = value.value.filter((c) => c.status !== 'draft');
  if (cycles.length === 0) return <Card title={t('prf.goals.title')}><Body muted>{t('prf.cycles.none')}</Body></Card>;
  const current = cycles.find((c) => c.cycleId === cycleId) ?? cycles[0] as MyCycle;
  return (
    <View style={styles.gap}>
      <View style={styles.row}>
        {cycles.map((c) => <Button key={c.cycleId} label={c.name} secondary={c.cycleId !== current.cycleId} onPress={() => setCycleId(c.cycleId)} />)}
      </View>
      <Body muted>{`${formatDay(language, current.periodStart.slice(0, 10))} – ${formatDay(language, current.periodEnd.slice(0, 10))}`}</Body>
      {current.participantId ? <Button label={t('prf.my_result')} secondary onPress={() => onResult(current)} /> : <Body muted>{t('prf.not_in_cycle')}</Body>}
      <GoalList controller={controller} cycle={current} key={current.cycleId} />
    </View>
  );
}

function GoalList({ controller, cycle }: { controller: PerformanceController; cycle: MyCycle }) {
  const { t } = useLook();
  const { value, reload } = useLoaded(() => controller.goals(cycle.cycleId), [controller, cycle.cycleId]);
  if (value === null) return <Body muted>{t('prf.loading')}</Body>;
  if (value.kind === 'offline') return <Body muted>{t('prf.needs_connection')}</Body>;
  if (value.kind === 'error') return <Body>{performanceReasonText(t, value.code)}</Body>;
  if (value.value.length === 0) return <Card title={t('prf.goals.title')}><Body muted>{t('prf.goals.none')}</Body></Card>;
  return <Card title={t('prf.goals.title')}>{value.value.map((g) => <GoalLine key={g.id} goal={g} controller={controller} closed={cycle.status === 'closed'} onChanged={reload} />)}</Card>;
}

function GoalLine({ goal, controller, closed, onChanged }: { goal: PerformanceGoal; controller: PerformanceController; closed: boolean; onChanged: () => void }) {
  const { t, language, themeName } = useLook();
  const c = colours(themeName);
  const [open, setOpen] = useState(false);
  const [value, setValue] = useState('');
  const [comment, setComment] = useState('');
  const [message, setMessage] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const chip = goalChip(goal.status);
  const canUpdate = !closed && ['agreed', 'in_progress'].includes(goal.status) && !goal.waiting;
  const send = async () => {
    const gaps = controller.progressGaps(value, comment);
    if (gaps.length > 0) { setMessage(t(gaps[0]?.code === 'range' ? 'prf.progress.range' : 'prf.progress.required')); return; }
    setBusy(true);
    try {
      const out = await controller.recordProgress(goal.id, value, comment);
      if (out.kind === 'done') { setOpen(false); setValue(''); setComment(''); setMessage(null); onChanged(); }
      else if (out.kind === 'offline') setMessage(t('prf.needs_connection'));
      else if (out.kind === 'refused') setMessage(performanceReasonText(t, out.code));
    } finally {
      setBusy(false);
    }
  };
  return (
    <View style={styles.item}>
      <Body>{goal.title}</Body>
      <View style={styles.row}>
        <Chip label={textOf(t, `prf.goal.${chip.code}`, 'prf.goal.other')} tone={chip.tone} />
        <Body muted>{t('prf.weight', { value: percent(language, goal.weight) })}</Body>
        <Body muted>{goal.progress === null ? t('prf.progress.none') : t('prf.progress.value', { value: percent(language, goal.progress) })}</Body>
      </View>
      {goal.waiting ? <Body muted>{t('prf.goal.waiting')}</Body> : null}
      {canUpdate && !open ? <Button label={t('prf.progress.update')} secondary onPress={() => setOpen(true)} /> : null}
      {open ? (
        <View style={styles.gap}>
          <TextInput accessibilityLabel={t('prf.progress.percent')} placeholder={t('prf.progress.percent')} value={value} onChangeText={setValue} keyboardType="decimal-pad" style={[styles.input, { borderColor: c.colorBorder, color: c.colorText }]} />
          <TextInput accessibilityLabel={t('prf.progress.comment')} placeholder={t('prf.progress.comment')} value={comment} onChangeText={setComment} multiline style={[styles.input, styles.multi, { borderColor: c.colorBorder, color: c.colorText }]} />
          <View style={styles.row}>
            <Button label={t('prf.progress.send')} busy={busy} onPress={() => void send()} />
            <Button label={t('prf.cancel')} secondary onPress={() => setOpen(false)} />
          </View>
        </View>
      ) : null}
      {message ? <Body>{message}</Body> : null}
    </View>
  );
}

// ------------------------------------------------------------------ the person's own result
function ResultScreen({ controller, cycle, onBack }: { controller: PerformanceController; cycle: MyCycle; onBack: () => void }) {
  const { t, language, themeName } = useLook();
  const c = colours(themeName);
  const { value, reload } = useLoaded(() => (cycle.participantId ? controller.result(cycle.participantId) : Promise.resolve({ kind: 'offline' as const })), [controller, cycle.participantId]);
  const [comment, setComment] = useState('');
  const [message, setMessage] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const acknowledge = async () => {
    if (!cycle.participantId) return;
    setBusy(true);
    try {
      const out = await controller.acknowledge(cycle.participantId, comment);
      if (out.kind === 'done') reload();
      else if (out.kind === 'offline') setMessage(t('prf.needs_connection'));
      else if (out.kind === 'refused') setMessage(performanceReasonText(t, out.code));
    } finally {
      setBusy(false);
    }
  };
  const body = (r: MyReviewResult) => !r.released ? <Body muted>{t('prf.result.not_released')}</Body> : (
    <View style={styles.gap}>
      {r.finalRating ? <Body>{t('prf.result.rating', { rating: r.finalRating })}</Body> : null}
      {r.finalScore !== null ? <Body>{t('prf.result.score', { score: formatNumber(language, r.finalScore) })}</Body> : null}
      {r.signedOffAt ? <Body muted>{t('prf.result.signed', { day: formatDay(language, r.signedOffAt.slice(0, 10)) })}</Body> : null}
      {r.acknowledgedAt ? <Body muted>{t('prf.result.acknowledged', { day: formatDay(language, r.acknowledgedAt.slice(0, 10)) })}</Body> : null}
      {r.canAcknowledge ? (
        <View style={styles.gap}>
          <TextInput accessibilityLabel={t('prf.result.comment')} placeholder={t('prf.result.comment')} value={comment} onChangeText={setComment} multiline style={[styles.input, styles.multi, { borderColor: c.colorBorder, color: c.colorText }]} />
          <Button label={t('prf.result.acknowledge')} busy={busy} onPress={() => void acknowledge()} />
        </View>
      ) : null}
    </View>
  );
  return (
    <View style={styles.gap}>
      <Button label={t('prf.back')} secondary onPress={onBack} />
      <Card title={t('prf.result.title', { cycle: cycle.name })}>
        {value === null ? <Body muted>{t('prf.loading')}</Body> : value.kind === 'offline' ? <Body muted>{t('prf.needs_connection')}</Body> : value.kind === 'error' ? <Body>{performanceReasonText(t, value.code)}</Body> : body(value.value)}
        {message ? <Body>{message}</Body> : null}
      </Card>
    </View>
  );
}

// ------------------------------------------------------------------ one review: the form rendered natively
function ReviewFormScreen({ controller, assignmentId, onBack }: { controller: PerformanceController; assignmentId: string; onBack: () => void }) {
  const { t } = useLook();
  const { value } = useLoaded(() => controller.form(assignmentId), [controller, assignmentId]);
  return (
    <View style={styles.gap}>
      <Button label={t('prf.back')} secondary onPress={onBack} />
      {value === null ? <Body muted>{t('prf.loading')}</Body>
        : value.kind === 'offline' ? <Body muted>{t('prf.needs_connection')}</Body>
        : value.kind === 'error' ? <Body>{performanceReasonText(t, value.code)}</Body>
        : <FormBody controller={controller} form={value.value.form} fromPhone={value.value.fromPhone} onDone={onBack} />}
    </View>
  );
}

function FormBody({ controller, form, fromPhone, onDone }: { controller: PerformanceController; form: ReviewForm; fromPhone: boolean; onDone: () => void }) {
  const { t, language } = useLook();
  const [answers, setAnswers] = useState<ReviewAnswers>(form.answers);
  const [missing, setMissing] = useState<string[]>([]);
  const [message, setMessage] = useState<string | null>(fromPhone ? t('prf.form.draft_restored') : null);
  const [busy, setBusy] = useState(false);
  const [declining, setDeclining] = useState(false);
  const [reason, setReason] = useState('');
  const version = useRef(form);
  useEffect(() => {
    version.current = form;
  }, [form]);
  const set = (id: string, v: ReviewAnswerValue) => {
    const next = { ...answers, [id]: v };
    setAnswers(next);
    void controller.keep(version.current, next);
  };
  const run = async (action: () => Promise<{ kind: string; code?: string; ids?: string[] }>, doneText: MessageKey | null, leave: boolean) => {
    setBusy(true);
    try {
      const out = await action();
      if (out.kind === 'done' || out.kind === 'sent') { if (doneText) setMessage(t(doneText)); if (leave) onDone(); }
      else if (out.kind === 'missing') { setMissing(out.ids ?? []); setMessage(t('prf.form.missing')); }
      else if (out.kind === 'offline') setMessage(t('prf.form.kept_offline'));
      else if (out.kind === 'refused') setMessage(performanceReasonText(t, out.code ?? null));
    } finally {
      setBusy(false);
    }
  };
  const subject = form.reviewType === 'self' ? t('prf.type.self') : form.subjectName ?? t('prf.type.other');
  return (
    <Card title={`${subject} · ${form.cycleName}`}>
      {form.blocks.map((b) => <Field key={b.id} block={b} language={language} value={answers[b.id]} readOnly={!form.canEdit} invalid={missing.includes(b.id)} onChange={(v) => set(b.id, v)} />)}
      {message ? <Body>{message}</Body> : null}
      {form.canEdit ? (
        <View style={styles.gap}>
          <Button label={t('prf.form.send')} busy={busy} onPress={() => void run(() => controller.send(form, answers), 'prf.form.sent', true)} />
          <Button label={t('prf.form.save')} secondary busy={busy} onPress={() => void run(() => controller.save(form, answers), 'prf.form.saved', false)} />
          {form.reviewType !== 'self' ? <Button label={t('prf.form.decline')} secondary onPress={() => setDeclining(!declining)} /> : null}
          {declining ? (
            <View style={styles.gap}>
              <TextInput accessibilityLabel={t('prf.form.decline_reason')} placeholder={t('prf.form.decline_reason')} value={reason} onChangeText={setReason} multiline style={[styles.input, styles.multi]} />
              <Button label={t('prf.form.decline_send')} danger busy={busy} onPress={() => void run(() => controller.decline(form.assignmentId, reason), 'prf.form.declined', true)} />
            </View>
          ) : null}
        </View>
      ) : <Body muted>{t('prf.form.read_only')}</Body>}
    </Card>
  );
}

function Field({ block, language, value, readOnly, invalid, onChange }: { block: ReviewBlock; language: Language; value: ReviewAnswerValue | undefined; readOnly: boolean; invalid: boolean; onChange: (v: ReviewAnswerValue) => void }) {
  const { t, themeName } = useLook();
  const c = colours(themeName);
  const label = `${pick(block.label, language)}${block.mandatory ? ' *' : ''}`;
  if (block.kind === 'section') return <Body>{pick(block.label, language)}</Body>;
  const input = (multiline: boolean, numeric: boolean) => (
    <TextInput accessibilityLabel={label} value={typeof value === 'string' ? value : value === null || value === undefined ? '' : String(value)} editable={!readOnly} multiline={multiline}
      keyboardType={numeric ? 'decimal-pad' : 'default'} onChangeText={(v) => onChange(numeric ? (v.trim() === '' ? null : Number.isNaN(Number(v)) ? v : Number(v)) : v)}
      style={[styles.input, multiline ? styles.multi : null, { borderColor: invalid ? c.colorDanger : c.colorBorder, color: c.colorText }]} />
  );
  const choices = (items: { id: string; label: string }[], isOn: (id: string) => boolean, press: (id: string) => void) => (
    <View style={styles.row}>{items.map((o) => <Button key={o.id} label={o.label} secondary={!isOn(o.id)} role="tab" selected={isOn(o.id)} onPress={() => { if (!readOnly) press(o.id); }} />)}</View>
  );
  const scale = block.scale ? Array.from({ length: block.scale.max - block.scale.min + 1 }, (_, i) => ({ id: String(block.scale!.min + i), label: formatNumber(language, block.scale!.min + i) })) : [];
  let control;
  if (block.kind === 'text') control = input(false, false);
  else if (block.kind === 'long_text') control = input(true, false);
  else if (block.kind === 'number') control = input(false, true);
  else if (block.kind === 'yes_no') control = choices([{ id: 'yes', label: t('prf.yes') }, { id: 'no', label: t('prf.no') }], (id) => (id === 'yes') === value && typeof value === 'boolean', (id) => onChange(id === 'yes'));
  else if (block.kind === 'choice') control = choices(block.options.map((o) => ({ id: o.code, label: pick(o.label, language, o.code) })), (id) => value === id, (id) => onChange(id));
  else if (block.kind === 'multi_choice') {
    const picked = Array.isArray(value) ? value : [];
    control = choices(block.options.map((o) => ({ id: o.code, label: pick(o.label, language, o.code) })), (id) => picked.includes(id), (id) => onChange(picked.includes(id) ? picked.filter((x) => x !== id) : [...picked, id]));
  } else if (block.kind === 'rating') control = choices(scale, (id) => value === Number(id), (id) => onChange(Number(id)));
  else {
    const cv = typeof value === 'object' && value !== null && !Array.isArray(value) ? value : { rating: null, comment: '' };
    control = (
      <View style={styles.gap}>
        {choices(scale, (id) => cv.rating === Number(id), (id) => onChange({ rating: Number(id), comment: cv.comment ?? '' }))}
        <TextInput accessibilityLabel={t('prf.form.comment', { name: pick(block.label, language) })} placeholder={t('prf.form.comment', { name: pick(block.label, language) })} value={cv.comment ?? ''} editable={!readOnly} multiline
          onChangeText={(v) => onChange({ rating: cv.rating ?? null, comment: v })} style={[styles.input, styles.multi, { borderColor: c.colorBorder, color: c.colorText }]} />
      </View>
    );
  }
  return (
    <View style={styles.item}>
      <Body>{label}</Body>
      {pick(block.help, language) ? <Body muted>{pick(block.help, language)}</Body> : null}
      {control}
      {invalid ? <Body>{t('prf.form.required')}</Body> : null}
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
