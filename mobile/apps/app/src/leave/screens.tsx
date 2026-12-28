// The leave screens of the app (slice S1.68b Build items 8 to 11; FR-HRM-MOB-50 to -53, LVE-04 to -06, LVE-17, OFF-01, MUX-05, MUX-08, FR-XM-32). They show what the controller and the
// server say: balances with their unit, what waits, what expires and the year's holidays; the person's requests with a status chip and the actions still open; the form with the
// effect on the balance before sending; one request; and the approver's decision. All text from the catalogues (English and Urdu), logical layout only, status as text plus a mark
// (never colour alone), large touch targets. A refusal is shown in plain words, never as a code.
import { useCallback, useEffect, useState } from 'react';
import { Pressable, StyleSheet, View } from 'react-native';
import { LEAVE_OWNER_TYPE, leaveChip, leaveDayReason, leaveReasonCode } from '@erp/mobile-api-client';
import type { Decision, DecisionNote, LeaveBalance, LeaveDetail, LeaveInput, LeavePart, LeavePreview, LeaveRow, LeaveSummary } from '@erp/mobile-api-client';
import { formatDay, formatNumber, hasMessage } from '@erp/mobile-i18n';
import type { Language, MessageKey } from '@erp/mobile-i18n';
import { theme } from '@erp/mobile-theme';
import { Apart, Body, Button, Card, Chip, Row, colours, touchTarget, useLook, Text, TextInput } from '../shell/ui';
import type { Translate } from '../shell/ui';
import { QuestionTrail, askRequester } from '../shell/questions';
import type { LeaveController, Loaded } from './controller';
import { ProofSection } from '../files/ProofSection';
import type { ProofController } from '../files/proof';

export interface LeaveScreenProps {
  controller: LeaveController;
  /** A request opened from a link (`/time/leave/requests/<id>`): its page is shown first. */
  requestId?: string | null;
  /** Supporting documents on a request (S1.68c, R-1072): the camera and file picker; without it the request page shows no file block. */
  proof?: ProofController;
}

type View_ =
  | { kind: 'balances' }
  | { kind: 'history' }
  | { kind: 'apply'; mode: ApplyMode }
  | { kind: 'request'; id: string };

type ApplyMode = { kind: 'new' } | { kind: 'draft'; row: LeaveRow } | { kind: 'change'; row: LeaveRow } | { kind: 'phone'; id: string; input: LeaveInput };

/** A text by a key built at run time (a server code or a status word), or the fallback when the catalogue has none: the raw code is never shown. */
export function textOf(t: Translate, key: string, fallback: MessageKey, values?: Record<string, string | number>): string {
  return hasMessage(key) ? t(key, values) : t(fallback, values);
}

const nameOf = (name: Record<string, string>, language: Language, fallback: string) => name[language] ?? name.en ?? Object.values(name)[0] ?? fallback;

/** An amount in the type's unit as the company counts it (days, half-days shown as days, hours). */
export function amountText(t: Translate, language: Language, unit: string, value: number): string {
  return textOf(t, `lv.unit.${unit}`, 'lv.unit.day', { value: formatNumber(language, value) });
}

const reasonText = (t: Translate, code: string | null) => textOf(t, `lv.reason.${leaveReasonCode(code)}`, 'lv.reason.generic');

export function LeaveScreen({ controller, requestId = null, proof }: LeaveScreenProps) {
  const { t } = useLook();
  const [view, setView] = useState<View_>(requestId ? { kind: 'request', id: requestId } : { kind: 'balances' });
  // What the last action said (a request sent, a draft saved) stays above the next screen, so the person sees the result after the form closes.
  const [notice, setNotice] = useState<string | null>(null);
  let content;
  if (view.kind === 'history') content = <HistoryScreen controller={controller} onOpen={(id) => setView({ kind: 'request', id })} onEdit={(row) => setView({ kind: 'apply', mode: { kind: 'draft', row } })} onChange={(row) => setView({ kind: 'apply', mode: { kind: 'change', row } })} />;
  else if (view.kind === 'apply') content = <ApplyScreen controller={controller} mode={view.mode} onDone={(text) => { setNotice(text); setView({ kind: 'history' }); }} />;
  else if (view.kind === 'request') content = <RequestScreen controller={controller} proof={proof} id={view.id} onBack={() => setView({ kind: 'history' })} onEdit={(row) => setView({ kind: 'apply', mode: { kind: 'draft', row } })} onChange={(row) => setView({ kind: 'apply', mode: { kind: 'change', row } })} />;
  else content = <BalancesScreen controller={controller} />;
  const tabs: [View_['kind'], MessageKey][] = [['balances', 'lv.tab.balances'], ['history', 'lv.tab.history'], ['apply', 'lv.tab.apply']];
  return (
    <View style={styles.gap}>
      <View accessibilityRole="tablist" style={styles.row}>
        {tabs.map(([kind, label]) => (
          <Button key={kind} label={t(label)} secondary={view.kind !== kind} role="tab" selected={view.kind === kind}
            onPress={() => { setNotice(null); setView(kind === 'apply' ? { kind: 'apply', mode: { kind: 'new' } } : ({ kind } as View_)); }} />
        ))}
      </View>
      {notice ? <Body>{notice}</Body> : null}
      {content}
    </View>
  );
}

function useLoaded<T>(load: () => Promise<Loaded<T>>, deps: readonly unknown[]): { state: Loaded<T> | null; reload: () => void } {
  const [state, setState] = useState<Loaded<T> | null>(null);
  const [tick, setTick] = useState(0);
  useEffect(() => {
    let live = true;
    setState(null);
    void load().then((v) => { if (live) setState(v); });
    return () => { live = false; };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [...deps, tick]);
  return { state, reload: () => setTick((n) => n + 1) };
}

function LoadState({ state, onRetry }: { state: Loaded<unknown> | null; onRetry: () => void }) {
  const { t } = useLook();
  if (state === null) return <Body muted>{t('lv.loading')}</Body>;
  if (state.kind === 'offline') {
    return (
      <Card title={t('lv.tab.balances')}>
        <Body muted>{t('lv.needs_connection')}</Body>
        <Button label={t('lv.retry')} secondary onPress={onRetry} />
      </Card>
    );
  }
  if (state.kind === 'error') return <Body>{reasonText(t, state.code)}</Body>;
  return null;
}

// ------------------------------------------------------------------ balances (item 8)
function BalancesScreen({ controller }: { controller: LeaveController }) {
  const { t, language } = useLook();
  const { state, reload } = useLoaded(() => controller.summary(), [controller]);
  if (!state || state.kind !== 'server') return <LoadState state={state} onRetry={reload} />;
  const summary: LeaveSummary = state.value;
  return (
    <View style={styles.gap}>
      {summary.balances.length === 0 ? <Body muted>{t('lv.balance.empty')}</Body> : summary.balances.map((b) => <BalanceCard key={b.leaveTypeId} balance={b} language={language} />)}
      <Card title={t('lv.holidays.title')}>
        {summary.holidays === null ? <Body muted>{t('lv.holidays.not_allowed')}</Body> : summary.holidays.length === 0 ? <Body muted>{t('lv.holidays.empty')}</Body>
          : summary.holidays.map((h) => (
            <View key={h.date} accessible accessibilityLabel={`${formatDay(language, h.date, true)}. ${nameOf(h.name, language, h.date)}`} style={styles.listRow}>
              <Body>{nameOf(h.name, language, h.date)}</Body>
              <Body muted>{formatDay(language, h.date, true)}</Body>
            </View>
          ))}
      </Card>
    </View>
  );
}

function BalanceCard({ balance: b, language }: { balance: LeaveBalance; language: Language }) {
  const { t } = useLook();
  const title = nameOf(b.name, language, b.code);
  return (
    <Card title={title}>
      <Text accessibilityRole="header" style={styles.big}>{amountText(t, language, b.unit, b.balance)}</Text>
      {b.yearStart && b.yearEnd ? <Body muted>{t('lv.balance.year', { from: formatDay(language, b.yearStart), to: formatDay(language, b.yearEnd) })}</Body> : null}
      {b.ahead !== 0 ? <Body>{t('lv.balance.ahead', { value: amountText(t, language, b.unit, b.ahead), after: amountText(t, language, b.unit, b.afterAhead) })}</Body> : null}
      {b.pending !== null && b.pending > 0 ? <Body>{t('lv.balance.pending', { value: amountText(t, language, b.unit, b.pending) })}</Body> : null}
      {b.expiring.map((lot) => <Body key={lot.expiresOn}>{t('lv.balance.expiring', { value: amountText(t, language, b.unit, lot.quantity), date: formatDay(language, lot.expiresOn) })}</Body>)}
      {b.policy ? <Body muted>{t('lv.balance.policy', { code: b.policy.code })}</Body> : <Body>{t('lv.balance.no_policy')}</Body>}
      {b.requiresDocument ? <Body muted>{t('lv.balance.document')}</Body> : null}
    </Card>
  );
}

// ------------------------------------------------------------------ history (items 8 and 10)
const FILTERS: [string | null, MessageKey][] = [[null, 'lv.filter.all'], ['draft', 'lv.chip.draft'], ['submitted', 'lv.chip.pending'], ['approved', 'lv.chip.approved'], ['rejected', 'lv.chip.rejected'], ['cancelled', 'lv.chip.cancelled']];
const PAGE = 20;

function HistoryScreen({ controller, onOpen, onEdit, onChange }: { controller: LeaveController; onOpen: (id: string) => void; onEdit: (row: LeaveRow) => void; onChange: (row: LeaveRow) => void }) {
  const { t, language } = useLook();
  const [status, setStatus] = useState<string | null>(null);
  const [limit, setLimit] = useState(PAGE);
  const [message, setMessage] = useState<string | null>(null);
  const { state, reload } = useLoaded(() => controller.history({ status, limit }), [controller, status, limit]);
  return (
    <View style={styles.gap}>
      {message ? <Body>{message}</Body> : null}
      <View accessibilityRole="tablist" accessibilityLabel={t('lv.filter.label')} style={styles.row}>
        {FILTERS.map(([code, label]) => <Button key={label} label={t(label)} secondary={status !== code} role="tab" selected={status === code} onPress={() => { setStatus(code); setLimit(PAGE); }} />)}
      </View>
      {!state || state.kind !== 'server' ? <LoadState state={state} onRetry={reload} /> : (
        <>
          {state.value.items.length === 0 ? <Body muted>{t('lv.history.empty')}</Body> : state.value.items.map((row) => (
            <RequestRow key={row.id} row={row} language={language} onOpen={() => onOpen(row.id)} onEdit={() => onEdit(row)} onChange={() => onChange(row)} onChanged={reload} onMessage={setMessage} controller={controller} />
          ))}
          {state.value.total > state.value.items.length ? <Button label={t('lv.history.more')} secondary onPress={() => setLimit(limit + PAGE)} /> : null}
          <Body muted>{t('lv.history.total', { count: formatNumber(language, state.value.total) })}</Body>
        </>
      )}
    </View>
  );
}

function datesText(t: Translate, language: Language, row: { startDate: string; endDate: string }): string {
  return row.startDate === row.endDate ? t('lv.row.same_day', { from: formatDay(language, row.startDate) }) : t('lv.row.dates', { from: formatDay(language, row.startDate), to: formatDay(language, row.endDate) });
}

const TONE_MARK = { ok: '✓', wait: '…', bad: '!', info: 'i' } as const;

function StatusChip({ status }: { status: string }) {
  const { t } = useLook();
  const chip = leaveChip(status);
  return <Chip label={`${TONE_MARK[chip.tone]} ${textOf(t, `lv.chip.${chip.code}`, 'lv.chip.other')}`} tone={chip.tone} />;
}

function RequestRow({ row, language, onOpen, onEdit, onChange, onChanged, onMessage, controller }: {
  row: LeaveRow; language: Language; onOpen: () => void; onEdit: () => void; onChange: () => void; onChanged: () => void; onMessage: (text: string) => void; controller: LeaveController;
}) {
  const { t } = useLook();
  const inputStyle = useInput();
  const [confirming, setConfirming] = useState<'cancel' | 'withdraw' | null>(null);
  const [reason, setReason] = useState('');
  const act = async (action: 'submit' | 'cancel' | 'withdraw') => {
    if (action === 'cancel' && !reason.trim()) {
      onMessage(t('lv.action.why_needed'));
      return;
    }
    const outcome = await controller.act(row, action, reason);
    if (outcome.kind === 'done') {
      onMessage(t(`lv.action.done.${outcome.action}` as MessageKey));
      setConfirming(null);
      onChanged();
    } else if (outcome.kind === 'offline') onMessage(t('lv.reason.offline'));
    else if (outcome.kind === 'refused') onMessage(reasonText(t, outcome.code));
  };
  const reasonLabel = confirming === 'cancel' ? 'lv.action.why' : 'lv.action.reason'; // the server asks a reason of a cancellation (CR-230, D17)
  const name = nameOf(row.leaveTypeName, language, '');
  const label = `${name}. ${datesText(t, language, row)}. ${textOf(t, `lv.chip.${leaveChip(row.status).code}`, 'lv.chip.other')}`;
  return (
    <Card title={name}>
      <Pressable accessibilityRole="button" accessibilityLabel={label} onPress={onOpen} style={styles.open}>
        <Body>{datesText(t, language, row)}</Body>
        <Body muted>{amountText(t, language, row.unit, row.hours !== null ? row.hours : row.days)}</Body>
        <StatusChip status={row.status} />
      </Pressable>
      <Row>
        {row.actions.includes('submit') ? <Button label={t('lv.action.submit')} onPress={() => void act('submit')} /> : null}
        {row.actions.includes('edit') ? <Button label={t('lv.action.edit')} secondary onPress={onEdit} /> : null}
        {row.actions.includes('change') ? <Button label={t('lv.action.change')} secondary onPress={onChange} /> : null}
        {row.actions.includes('cancel') ? <Button label={t('lv.action.cancel')} secondary danger onPress={() => setConfirming('cancel')} /> : null}
        {row.actions.includes('withdraw') ? <Button label={t('lv.action.withdraw')} secondary onPress={() => setConfirming('withdraw')} /> : null}
      </Row>
      {confirming ? (
        <View style={styles.gap}>
          <TextInput accessibilityLabel={t(reasonLabel)} placeholder={t(reasonLabel)} value={reason} onChangeText={setReason} maxLength={500} style={inputStyle} />
          <Row>
            <Button label={t(confirming === 'cancel' ? 'lv.action.confirm_cancel' : 'lv.action.withdraw')} danger onPress={() => void act(confirming)} />
            <Button label={t('lv.action.keep')} secondary onPress={() => setConfirming(null)} />
          </Row>
        </View>
      ) : null}
    </Card>
  );
}

/** The style of a text field: the design tokens' border and text colours of the theme in use. */
function useInput() {
  const { themeName } = useLook();
  const c = colours(themeName);
  return [styles.input, { borderColor: c.colorBorder, color: c.colorText }];
}

// ------------------------------------------------------------------ one request (item 10)
function RequestScreen({ controller, proof, id, onBack, onEdit, onChange }: { controller: LeaveController; proof?: ProofController; id: string; onBack: () => void; onEdit: (row: LeaveRow) => void; onChange: (row: LeaveRow) => void }) {
  const { t, language } = useLook();
  const [message, setMessage] = useState<string | null>(null);
  const { state, reload } = useLoaded(async () => {
    const detail = await controller.detail(id);
    const list = await controller.history({ limit: 100 });
    const notes = detail.kind === 'server' ? await controller.notes(detail.value.workflowInstanceId) : [];
    return detail.kind === 'server' ? { kind: 'server' as const, value: { detail: detail.value, notes, row: list.kind === 'server' ? list.value.items.find((r) => r.id === id) ?? null : null } } : detail;
  }, [controller, id]);
  if (!state || state.kind !== 'server') return <LoadState state={state} onRetry={reload} />;
  const { detail, row, notes } = state.value;
  return (
    <View style={styles.gap}>
      <Card title={t('lv.track.title', { number: detail.requestNo })}>
        <StatusChip status={detail.status} />
        <Body>{datesText(t, language, detail)}</Body>
        <Body muted>{amountText(t, language, detail.unit, detail.hours !== null ? detail.hours : detail.days)}</Body>
        {detail.reason ? <Body>{detail.reason}</Body> : null}
        {detail.status === 'submitted' ? <Body muted>{t('lv.track.decided_note')}</Body> : null}
        {detail.impact ? <GivenBack of={detail.impact} /> : null}
        {detail.impact && detail.impact.after !== null ? <Body>{t('lv.decide.balance', { balance: formatNumber(language, detail.impact.balance ?? 0), after: formatNumber(language, detail.impact.after) })}</Body> : null}
      </Card>
      <NoteList notes={notes} language={language} />
      <DayList detail={detail} language={language} />
      {proof ? <ProofSection proof={proof} ownerType={LEAVE_OWNER_TYPE} ownerId={detail.id} canAdd={detail.status === 'draft'} sensitive /> : null}
      {message ? <Body>{message}</Body> : null}
      {row ? <RequestActions controller={controller} row={row} onEdit={() => onEdit(row)} onChange={() => onChange(row)} onChanged={reload} onMessage={setMessage} /> : null}
      <Button label={t('lv.track.back')} secondary onPress={onBack} />
    </View>
  );
}

function NoteList({ notes, language }: { notes: DecisionNote[]; language: Language }) {
  const { t } = useLook();
  if (notes.length === 0) return null;
  return (
    <Card title={t('lv.track.decisions')}>
      {notes.map((n) => (
        <View key={`${n.actedAt}-${n.status}`} style={styles.listRow}>
          <Body>{`${textOf(t, `lv.note.${n.status}`, 'lv.note.other')}${n.step[language] ?? n.step.en ? ` (${n.step[language] ?? n.step.en})` : ''}`}</Body>
          {n.comment ? <Body>{n.comment}</Body> : <Body muted>{t('lv.note.no_comment')}</Body>}
        </View>
      ))}
    </Card>
  );
}

function DayList({ detail, language }: { detail: LeaveDetail; language: Language }) {
  const { t } = useLook();
  if (detail.dayList.length === 0) return null;
  return (
    <Card title={t('lv.track.days')}>
      {detail.dayList.map((d) => <Body key={d.date}>{`${formatDay(language, d.date, true)}: ${formatNumber(language, d.quantity)}`}</Body>)}
    </Card>
  );
}

function RequestActions({ controller, row, onEdit, onChange, onChanged, onMessage }: { controller: LeaveController; row: LeaveRow; onEdit: () => void; onChange: () => void; onChanged: () => void; onMessage: (text: string) => void }) {
  const { language } = useLook();
  return <RequestRow row={row} language={language} onOpen={() => undefined} onEdit={onEdit} onChange={onChange} onChanged={onChanged} onMessage={onMessage} controller={controller} />;
}

// ------------------------------------------------------------------ apply (item 9)
const PARTS: LeavePart[] = ['full', 'first_half', 'second_half'];

function ApplyScreen({ controller, mode, onDone }: { controller: LeaveController; mode: ApplyMode; onDone: (text: string) => void }) {
  const { t, language } = useLook();
  const inputStyle = useInput();
  const initial: Partial<LeaveInput> = mode.kind === 'phone' ? mode.input : mode.kind === 'new' ? {} : {
    leaveTypeId: mode.row.leaveTypeId, startDate: mode.row.startDate, endDate: mode.row.endDate, startPart: mode.row.startPart as LeavePart, endPart: mode.row.endPart as LeavePart, hours: mode.row.hours, reason: mode.row.reason,
  };
  const [typeId, setTypeId] = useState(initial.leaveTypeId ?? '');
  const [start, setStart] = useState(initial.startDate ?? '');
  const [end, setEnd] = useState(initial.endDate ?? '');
  const [startPart, setStartPart] = useState<LeavePart>(initial.startPart ?? 'full');
  const [endPart, setEndPart] = useState<LeavePart>(initial.endPart ?? 'full');
  const [hours, setHours] = useState(initial.hours !== null && initial.hours !== undefined ? String(initial.hours) : '');
  const [reason, setReason] = useState(initial.reason ?? '');
  const [message, setMessage] = useState<string | null>(null);
  const [preview, setPreview] = useState<LeavePreview | null>(null);
  const [busy, setBusy] = useState(false);
  const types = useLoaded(() => controller.summary(), [controller]);
  const [drafts, setDrafts] = useState<{ id: string; input: LeaveInput }[]>([]);
  const refreshDrafts = useCallback(async () => setDrafts((await controller.phoneDrafts()).map((d) => ({ id: d.id, input: d }))), [controller]);
  useEffect(() => { void refreshDrafts(); }, [refreshDrafts]);

  const options = types.state?.kind === 'server' ? types.state.value.balances : [];
  const chosen = options.find((o) => o.leaveTypeId === typeId) ?? null;
  const showParts = end.trim() !== '' && end.trim() !== start.trim();
  const input = (): LeaveInput => ({
    leaveTypeId: typeId, startDate: start.trim(), endDate: end.trim() || null, startPart, endPart: showParts ? endPart : null,
    hours: chosen?.unit === 'hour' && hours.trim() ? Number(hours) : null, reason,
  });

  const run = async (send: boolean) => {
    setBusy(true);
    setMessage(null);
    try {
      const out = mode.kind === 'change' ? await controller.change(mode.row, input()) : await controller.apply(input(), send, { phoneDraftId: mode.kind === 'phone' ? mode.id : null, serverDraft: mode.kind === 'draft' ? mode.row : null });
      if (out.kind === 'done') {
        onDone(t('lv.action.done.change'));
      } else if (out.kind === 'gaps') setMessage(t(`lv.apply.gap.${out.gaps[0]}` as MessageKey));
      else if (out.kind === 'saved') {
        onDone(out.sent ? t('lv.apply.sent', { number: out.saved.requestNo }) : t('lv.apply.saved_draft'));
      } else if (out.kind === 'kept_on_phone') {
        setMessage(out.wantedToSend ? t('lv.apply.send_needs_connection') : t('lv.apply.saved_on_phone'));
        await refreshDrafts();
      } else if (out.kind === 'refused') setMessage(reasonText(t, out.code));
      else if (out.kind === 'offline') setMessage(t('lv.reason.offline'));
      else if (out.kind === 'unavailable') setMessage(t('lv.reason.generic'));
    } finally {
      setBusy(false);
    }
  };

  const seePreview = async () => {
    setBusy(true);
    setMessage(null);
    try {
      const out = await controller.preview(input(), mode.kind === 'change' ? { modifiesRequestId: mode.row.id } : mode.kind === 'draft' ? { requestId: mode.row.id } : undefined);
      if (out.kind === 'gaps') setMessage(t(`lv.apply.gap.${out.gaps[0]}` as MessageKey));
      else if (out.kind === 'offline') setMessage(t('lv.needs_connection'));
      else if (out.kind === 'error') setMessage(reasonText(t, out.code));
      else setPreview(out.value);
    } finally {
      setBusy(false);
    }
  };

  return (
    <View style={styles.gap}>
      <Card title={t(mode.kind === 'draft' ? 'lv.apply.edit_title' : 'lv.apply.title')}>
        <Body>{t('lv.apply.type')}</Body>
        {options.length === 0 ? <Body muted>{t('lv.apply.no_types')}</Body> : (
          <View style={styles.row}>
            {options.map((o) => <Button key={o.leaveTypeId} label={nameOf(o.name, language, o.code)} secondary={o.leaveTypeId !== typeId} role="tab" selected={o.leaveTypeId === typeId} onPress={() => { setTypeId(o.leaveTypeId); setPreview(null); }} />)}
          </View>
        )}
        <TextInput accessibilityLabel={t('lv.apply.start')} placeholder={t('lv.apply.start')} value={start} onChangeText={(v) => { setStart(v); setPreview(null); }} autoCapitalize="none" keyboardType="numbers-and-punctuation" style={inputStyle} />
        <TextInput accessibilityLabel={t('lv.apply.end')} placeholder={t('lv.apply.end')} value={end} onChangeText={(v) => { setEnd(v); setPreview(null); }} autoCapitalize="none" keyboardType="numbers-and-punctuation" style={inputStyle} />
        <PartPicker label={t('lv.apply.start_part')} value={startPart} onChange={setStartPart} />
        {showParts ? <PartPicker label={t('lv.apply.end_part')} value={endPart} onChange={setEndPart} /> : null}
        {chosen?.unit === 'hour' ? <TextInput accessibilityLabel={t('lv.apply.hours')} placeholder={t('lv.apply.hours')} value={hours} onChangeText={setHours} keyboardType="decimal-pad" style={inputStyle} /> : null}
        <TextInput accessibilityLabel={t('lv.apply.reason')} placeholder={t('lv.apply.reason')} value={reason} onChangeText={setReason} maxLength={500} multiline style={inputStyle} />
        {chosen?.requiresDocument ? <Body muted>{t('lv.apply.document_note')}</Body> : null}
        <Button label={t('lv.apply.preview')} secondary busy={busy} onPress={() => void seePreview()} />
        {mode.kind === 'change' ? null : <Button label={t('lv.apply.save_draft')} secondary busy={busy} onPress={() => void run(false)} />}
        <Button label={t('lv.apply.send')} busy={busy} onPress={() => void run(true)} />
        {message ? <Body>{message}</Body> : null}
      </Card>
      {preview ? <PreviewCard preview={preview} language={language} /> : null}
      {mode.kind === 'new' && drafts.length > 0 ? (
        <Card title={t('lv.drafts.title')}>
          {drafts.map((d) => (
            <View key={d.id} style={styles.listRow}>
              <Body>{datesText(t, language, { startDate: d.input.startDate, endDate: d.input.endDate ?? d.input.startDate })}</Body>
              <Row>
                <Button label={t('lv.drafts.use')} secondary onPress={() => { setTypeId(d.input.leaveTypeId); setStart(d.input.startDate); setEnd(d.input.endDate ?? ''); setReason(d.input.reason ?? ''); setStartPart(d.input.startPart ?? 'full'); setEndPart(d.input.endPart ?? 'full'); }} />
                <Button label={t('lv.drafts.delete')} secondary danger onPress={() => void controller.deletePhoneDraft(d.id).then(refreshDrafts)} />
              </Row>
            </View>
          ))}
        </Card>
      ) : null}
    </View>
  );
}

function PartPicker({ label, value, onChange }: { label: string; value: LeavePart; onChange: (p: LeavePart) => void }) {
  const { t } = useLook();
  return (
    <View accessibilityRole="tablist" accessibilityLabel={label} style={styles.row}>
      <Body>{label}</Body>
      {PARTS.map((p) => <Button key={p} label={t(`lv.part.${p}` as MessageKey)} secondary={value !== p} role="tab" selected={value === p} onPress={() => onChange(p)} />)}
    </View>
  );
}

/** What a change gives back of the leave it replaces, else the balance after it does not add up for the reader (R-3438). */
function GivenBack({ of }: { of: { returned: number | null } }) {
  const { t, language } = useLook();
  return of.returned ? <Body>{`${t('lv.preview.returned')}: ${formatNumber(language, of.returned)}`}</Body> : null;
}

function PreviewCard({ preview, language }: { preview: LeavePreview; language: Language }) {
  const { t } = useLook();
  return (
    <Card title={t('lv.preview.title')}>
      <Chip label={`${preview.allowed ? '✓' : '!'} ${t(preview.allowed ? 'lv.preview.ok' : 'lv.preview.refused')}`} tone={preview.allowed ? 'ok' : 'bad'} />
      {!preview.allowed && preview.error ? <Body>{reasonText(t, preview.error)}</Body> : null}
      {!preview.allowed && preview.noticeDays !== null ? <Body>{t('lv.preview.notice', { value: formatNumber(language, preview.noticeDays) })}</Body> : null}
      {!preview.allowed && preview.because ? <Body>{t('lv.preview.because', { reason: preview.because })}</Body> : null}
      {!preview.allowed && preview.errors ? Object.values(preview.errors).flat().map((code) => <Body key={code}>{reasonText(t, code)}</Body>) : null}
      <Body>{`${t('lv.preview.total')}: ${amountText(t, language, preview.unit, preview.total)}`}</Body>
      {preview.balance !== null ? <Body>{`${t('lv.preview.balance')}: ${formatNumber(language, preview.balance)}`}</Body> : null}
      {preview.pending !== null && preview.pending > 0 ? <Body>{`${t('lv.preview.pending')}: ${formatNumber(language, preview.pending)}`}</Body> : null}
      <GivenBack of={preview} />
      {preview.after !== null ? <Body>{`${t('lv.preview.after')}: ${formatNumber(language, preview.after)}`}</Body> : null}
      {preview.days.length > 0 ? <Body muted>{t('lv.preview.days')}</Body> : null}
      {preview.days.map((d) => (
        <View key={d.date} accessible accessibilityLabel={`${formatDay(language, d.date, true)}. ${formatNumber(language, d.quantity)}. ${textOf(t, `lv.day.${leaveDayReason(d.reason)}`, 'lv.day.other')}`} style={styles.listRow}>
          <Body>{`${formatDay(language, d.date, true)}: ${formatNumber(language, d.quantity)}`}</Body>
          <Body muted>{textOf(t, `lv.day.${leaveDayReason(d.reason)}`, 'lv.day.other')}</Body>
        </View>
      ))}
    </Card>
  );
}

// ------------------------------------------------------------------ the approver's decision (item 11)
export function LeaveDecisionScreen({ controller, taskId }: { controller: LeaveController; taskId: string }) {
  const { t, language } = useLook();
  const inputStyle = useInput();
  const { state, reload } = useLoaded(() => controller.decision(taskId), [controller, taskId]);
  const [comment, setComment] = useState('');
  const [message, setMessage] = useState<string | null>(null);
  const [done, setDone] = useState(false);
  if (!state || state.kind !== 'server') return <LoadState state={state} onRetry={reload} />;
  const { task, detail, coverage } = state.value;
  const decide = async (decision: Decision) => {
    if (task.reasonRequired.includes(decision) && !comment.trim()) {
      setMessage(t('lv.decide.comment_required'));
      return;
    }
    const out = await controller.decide(taskId, decision, comment);
    if (out.kind === 'done') {
      setMessage(t(`lv.decide.done.${decision}` as MessageKey));
      setDone(true);
    } else if (out.kind === 'offline') setMessage(t('lv.decide.online_only'));
    else if (out.kind === 'refused') setMessage(reasonText(t, out.code));
  };
  const ask = async () => {
    const out = await askRequester(t, comment, (q) => controller.ask(taskId, q), (code) => reasonText(t, code));
    setMessage(out.said);
    if (out.asked) setComment('');
    if (out.again) reload();
  };
  return (
    <View style={styles.gap}>
      <Card title={t('lv.decide.title')}>
        <Body>{t('lv.decide.requester', { name: task.requesterName ?? detail.employeeName ?? detail.employeeNo ?? '' })}</Body>
        <Body>{datesText(t, language, detail)}</Body>
        <Body muted>{amountText(t, language, detail.unit, detail.hours !== null ? detail.hours : detail.days)}</Body>
        {detail.reason ? <Body>{detail.reason}</Body> : null}
        {detail.impact ? <GivenBack of={detail.impact} /> : null}
        {detail.impact && detail.impact.after !== null ? <Body>{t('lv.decide.balance', { balance: formatNumber(language, detail.impact.balance ?? 0), after: formatNumber(language, detail.impact.after) })}</Body> : null}
        <StatusChip status={detail.status} />
        <QuestionTrail items={task.questions} />
      </Card>
      <Card title={t('lv.decide.coverage')}>
        {!coverage || !coverage.teamKnown ? <Body muted>{t('lv.decide.coverage_unknown')}</Body> : (
          <>
            {coverage.warn ? <Chip label={`! ${t('lv.decide.coverage_warn')}`} tone="wait" /> : null}
            {coverage.days.map((d) => (
              <View key={d.date} style={styles.listRow}>
                <Body>{t('lv.decide.coverage_day', { date: formatDay(language, d.date, true), away: formatNumber(language, d.away), size: formatNumber(language, d.teamSize) })}</Body>
                {d.people.map((p) => <Body key={p.employeeNo ?? p.name} muted>{p.name || (p.employeeNo ?? '')}</Body>)}
              </View>
            ))}
          </>
        )}
      </Card>
      {done ? <Body>{message}</Body> : task.actions.length === 0 ? <Body>{t('lv.decide.none_offered')}</Body> : (
        <Card title={t('lv.decide.your_decision')}>
          <TextInput accessibilityLabel={t('lv.decide.comment')} placeholder={t('lv.decide.comment')} value={comment} onChangeText={setComment} maxLength={500} multiline style={inputStyle} />
          <Row>
            {task.actions.includes('approve') ? <Button label={t('lv.decide.approve')} onPress={() => void decide('approve')} /> : null}
            {task.actions.includes('return') ? <Button label={t('lv.decide.return')} secondary onPress={() => void decide('return')} /> : null}
            {task.actions.includes('reject') ? <Apart><Button label={t('lv.decide.reject')} secondary danger onPress={() => void decide('reject')} /></Apart> : null}
          </Row>
          {task.canAsk ? <Button label={t('ws.q.ask')} secondary onPress={() => void ask()} /> : null}
          {message ? <Body>{message}</Body> : null}
        </Card>
      )}
    </View>
  );
}

const styles = StyleSheet.create({
  gap: { gap: theme.scale.space3 },
  row: { flexDirection: 'row', flexWrap: 'wrap', gap: theme.scale.space2, alignItems: 'center' },
  listRow: { gap: theme.scale.space1, paddingVertical: theme.scale.space2 },
  open: { gap: theme.scale.space1, minHeight: touchTarget },
  big: { fontSize: theme.scale.fontSize2xl, fontWeight: 'bold' },
  input: { minHeight: touchTarget, borderWidth: theme.scale.borderWidth, borderRadius: theme.scale.radiusControl, paddingHorizontal: theme.scale.space2 },
});
