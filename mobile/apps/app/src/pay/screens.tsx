// The pay screens of the app (slice S1.68d Build items 18 to 20, 23; FR-HRM-MOB-80, -81, PAY-40, MSEC-09, MSEC-10, MUX-05, MUX-08, MD-27; R-1210 to R-1219). They show what the controller and
// the server say: the person's payslips with the breakdown and year to date of one, the salary history where the role may read it, loans and advances, expense claims and tax certificates.
// While any pay screen is open the secure-window flag is held (no screenshot, a blank card in the list of recent apps), amounts hide whenever the app leaves the foreground and after the
// company's idle seconds, and a tap shows them again. All text from the catalogues (English and Urdu), logical layout only, money as exact decimals through `formatMoney`.
import { createContext, useCallback, useContext, useEffect, useRef, useState } from 'react';
import type { ReactNode } from 'react';
import { AppState, StyleSheet, TextInput, View } from 'react-native';
import { payReason } from '@erp/mobile-api-client';
import type { Breakdown, Clock, PayLine, PaySummary, PayslipRow } from '@erp/mobile-api-client';
import { formatDay, formatMoney, formatNumber, formatTime } from '@erp/mobile-i18n';
import type { Language, MessageKey } from '@erp/mobile-i18n';
import { theme } from '@erp/mobile-theme';
import { Body, Button, Card, Chip, Row, colours, useLook } from '../shell/ui';
import type { Translate } from '../shell/ui';
import { FileViewer } from '../files/viewer';
import { holdSecureWindow } from '../files/secure';
import { textOf } from '../leave/screens';
import type { FileOutcome, PayController, PayLoad } from './controller';
import { AmountMask } from './mask';

type Tab = 'payslips' | 'year' | 'loans' | 'claims' | 'certificates';

const nameOf = (name: Record<string, string>, language: Language, fallback: string) => name[language] ?? name.en ?? Object.values(name)[0] ?? fallback;
const reasonText = (t: Translate, code: string) => t(`py.reason.${payReason(code)}` as MessageKey);

/** Whether amounts are hidden right now (the mask); every amount on a pay screen reads it. */
const MaskContext = createContext(false);

/** One amount: hidden while masked, "not shown" when the server left it out (field security), never a zero in its place. */
export function Amount({ value, currency }: { value: string | null; currency: string | null }) {
  const { t, language } = useLook();
  const masked = useContext(MaskContext);
  if (value === null) return <Body muted>{t('py.amount.not_shown')}</Body>;
  if (masked) return <Body muted>{t('py.amount.masked')}</Body>;
  return <Body>{formatMoney(language, value, currency)}</Body>;
}

export function PayScreen({ controller, clock, initial }: { controller: PayController; clock: Clock; initial: string | null }) {
  const { t } = useLook();
  // MSEC-10: while a pay screen is open, no screenshot and nothing in the recent-apps thumbnail.
  useEffect(() => holdSecureWindow(), []);
  const mask = useRef(new AmountMask(0, clock.now().getTime()));
  const [masked, setMasked] = useState(false);
  useEffect(() => {
    const sub = AppState.addEventListener('change', (state) => {
      if (state !== 'active') {
        mask.current.background();
        setMasked(true);
      }
    });
    const timer = setInterval(() => { if (mask.current.tick(clock.now().getTime())) setMasked(true); }, 1000);
    return () => { clearInterval(timer); sub?.remove(); }; // the test renderer's AppState may give no subscription
  }, [clock]);
  const [state, setState] = useState<PayLoad | null>(null);
  const [tick, setTick] = useState(0);
  const reload = useCallback(() => setTick((n) => n + 1), []);
  useEffect(() => {
    let live = true;
    setState(null);
    void controller.load().then((v) => {
      if (!live) return;
      if (v.kind === 'server' || v.kind === 'cached') mask.current.setIdleSeconds(v.value.mobile.idleMaskSeconds);
      setState(v);
    });
    return () => { live = false; };
  }, [controller, tick]);
  const [open, setOpen] = useState<string | null>(initial);

  let content: ReactNode;
  if (state === null) content = <Body muted>{t('py.loading')}</Body>;
  else if (state.kind === 'needs_proof') content = <ProofForm controller={controller} onProved={reload} />;
  else if (state.kind === 'offline') content = <Card title={t('py.title')}><Body muted>{t('py.needs_connection')}</Body><Button label={t('py.retry')} secondary onPress={reload} /></Card>;
  else if (state.kind === 'error') content = <Body>{reasonText(t, state.code)}</Body>;
  else if (open) content = <PayslipDetail controller={controller} summary={state.value} payslipId={open} onBack={() => setOpen(null)} onProofNeeded={reload} />;
  else content = <Summary summary={state.value} cachedAt={state.kind === 'cached' ? state.savedAt : null} controller={controller} onOpen={setOpen} />;

  return (
    <MaskContext.Provider value={masked}>
      <View style={styles.gap} onTouchStart={() => mask.current.touch(clock.now().getTime())}>
        {/* Review S1.68d M2 and L4: while masked nothing of pay is on screen, the PDF viewer included; "Show amounts" reads the pay again, so the server asks for a new proof when the old one has run out. */}
        {masked ? (
          <Card title={t('py.masked.title')}>
            <Body muted>{t('py.masked.note')}</Body>
            <Button label={t('py.masked.show')} onPress={() => { mask.current.show(clock.now().getTime()); setMasked(false); reload(); }} />
          </Card>
        ) : content}
      </View>
    </MaskContext.Provider>
  );
}

// ------------------------------------------------------------------ the fresh proof (MOB-81, step-up)
function ProofForm({ controller, onProved }: { controller: PayController; onProved: () => void }) {
  const { t, themeName } = useLook();
  const c = colours(themeName);
  const [password, setPassword] = useState('');
  const [message, setMessage] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const send = async () => {
    setBusy(true);
    try {
      const out = await controller.prove({ password });
      setPassword('');
      if (out.kind === 'ok') onProved();
      else if (out.kind === 'failed') setMessage(t('py.proof.failed'));
      else if (out.kind === 'offline') setMessage(t('py.needs_connection'));
      else if (out.kind === 'refused') setMessage(reasonText(t, out.code));
    } finally {
      setBusy(false);
    }
  };
  return (
    <Card title={t('py.proof.title')}>
      <Body>{t('py.proof.why')}</Body>
      <TextInput accessibilityLabel={t('py.proof.password')} placeholder={t('py.proof.password')} value={password} onChangeText={setPassword} secureTextEntry autoCapitalize="none" autoCorrect={false}
        style={[styles.input, { borderColor: c.colorBorder, color: c.colorText }]} />
      <Button label={t('py.proof.confirm')} busy={busy} onPress={() => void send()} />
      {message ? <Body>{message}</Body> : null}
    </Card>
  );
}

// ------------------------------------------------------------------ the summary (item 18)
function Summary({ summary, cachedAt, controller, onOpen }: { summary: PaySummary; cachedAt: string | null; controller: PayController; onOpen: (id: string) => void }) {
  const { t, language } = useLook();
  const tabs: [Tab, MessageKey][] = [['payslips', 'py.tab.payslips'], ['year', 'py.tab.year']];
  if (summary.loans !== null) tabs.push(['loans', 'py.tab.loans']);
  if (summary.claims !== null) tabs.push(['claims', 'py.tab.claims']);
  if (summary.certificates !== null) tabs.push(['certificates', 'py.tab.certificates']);
  const [tab, setTab] = useState<Tab>('payslips');
  return (
    <View style={styles.gap}>
      {cachedAt ? <Body muted>{t('py.cached', { time: formatTime(language, new Date(cachedAt), Intl.DateTimeFormat().resolvedOptions().timeZone) })}</Body> : null}
      {summary.amountsHidden ? <Body muted>{t('py.amounts_hidden')}</Body> : null}
      <View accessibilityRole="tablist" style={styles.row}>
        {tabs.map(([code, label]) => <Button key={code} label={t(label)} secondary={tab !== code} role="tab" selected={tab === code} onPress={() => setTab(code)} />)}
      </View>
      {tab === 'payslips' ? <Payslips rows={summary.payslips} several={summary.employments !== null} onOpen={onOpen} />
        : tab === 'year' ? <Year summary={summary} />
        : tab === 'loans' ? <Loans summary={summary} />
        : tab === 'claims' ? <Claims summary={summary} />
        : <Certificates summary={summary} controller={controller} />}
    </View>
  );
}

const periodLabel = (t: Translate, language: Language, row: { taxYear: number; periodNo: number }) =>
  t('py.period', { year: String(row.taxYear), period: formatNumber(language, row.periodNo) });

function Payslips({ rows, several, onOpen }: { rows: PayslipRow[]; several: boolean; onOpen: (id: string) => void }) {
  const { t, language } = useLook();
  if (rows.length === 0) return <Body muted>{t('py.payslips.empty')}</Body>;
  return (
    <View style={styles.gap}>
      {rows.map((r) => (
        <Card key={r.id} title={periodLabel(t, language, r)}>
          {several && r.employeeNo ? <Body muted>{t('py.payslip.employment', { number: r.employeeNo })}</Body> : null}
          <Body muted>{t('py.payslip.dates', { from: formatDay(language, r.startDate), to: formatDay(language, r.endDate) })}</Body>
          {r.paymentDate ? <Body muted>{t('py.payslip.paid_on', { date: formatDay(language, r.paymentDate) })}</Body> : null}
          {r.runKind !== 'regular' ? <Body muted>{textOf(t, `py.run_kind.${r.runKind}`, 'py.run_kind.other')}</Body> : null}
          <Row>
            <Body>{t('py.net')}</Body>
            <Amount value={r.net} currency={r.currencyCode} />
          </Row>
          {r.readAt === null ? <Chip label={t('py.chip.new')} tone="info" /> : null}
          <Button label={t('py.payslip.open')} secondary onPress={() => onOpen(r.id)} />
        </Card>
      ))}
    </View>
  );
}

function Lines({ title, lines, currency }: { title: string; lines: PayLine[]; currency: string }) {
  const { t, language } = useLook();
  if (lines.length === 0) return null;
  return (
    <Card title={title}>
      {lines.map((l, i) => (
        <View key={`${l.code}-${i}`} style={styles.line}>
          <Body>{nameOf(l.name, language, l.code)}{l.periodStart ? ` ${t('py.line.arrears', { date: formatDay(language, l.periodStart) })}` : ''}</Body>
          <Amount value={l.amount} currency={currency} />
        </View>
      ))}
    </Card>
  );
}

function Totals({ b }: { b: Breakdown }) {
  const { t, language } = useLook();
  return (
    <Card title={t('py.totals')}>
      <Row><Body>{t('py.gross')}</Body><Amount value={b.gross} currency={b.currencyCode} /></Row>
      <Row><Body>{t('py.deductions_total')}</Body><Amount value={b.totalDeductions} currency={b.currencyCode} /></Row>
      <Row><Body>{t('py.net')}</Body><Amount value={b.net} currency={b.currencyCode} /></Row>
      {b.employerCost !== null ? <Row><Body>{t('py.employer_cost')}</Body><Amount value={b.employerCost} currency={b.currencyCode} /></Row> : null}
      {b.paidDays !== null ? <Body muted>{t('py.paid_days', { days: formatNumber(language, b.paidDays) })}</Body> : null}
    </Card>
  );
}

function YearToDate({ b }: { b: Breakdown }) {
  const { t } = useLook();
  const y = b.yearToDate;
  if (!y) return null;
  return (
    <Card title={t('py.ytd.title', { year: String(b.taxYear) })}>
      <Body muted>{t('py.ytd.periods', { count: y.periods })}</Body>
      <Row><Body>{t('py.gross')}</Body><Amount value={y.gross} currency={b.currencyCode} /></Row>
      <Row><Body>{t('py.deductions_total')}</Body><Amount value={y.deductions} currency={b.currencyCode} /></Row>
      <Row><Body>{t('py.net')}</Body><Amount value={y.net} currency={b.currencyCode} /></Row>
      <Row><Body>{t('py.ytd.taxable')}</Body><Amount value={y.taxableIncome} currency={b.currencyCode} /></Row>
      <Row><Body>{t('py.ytd.tax')}</Body><Amount value={y.tax} currency={b.currencyCode} /></Row>
    </Card>
  );
}

function Year({ summary }: { summary: PaySummary }) {
  const { t, language } = useLook();
  return (
    <View style={styles.gap}>
      {summary.breakdown ? <YearToDate b={summary.breakdown} /> : <Body muted>{t('py.payslips.empty')}</Body>}
      <Card title={t('py.salary.title')}>
        {summary.salaryHistory === null ? <Body muted>{t('py.salary.not_available')}</Body>
          : summary.salaryHistory.length === 0 ? <Body muted>{t('py.salary.empty')}</Body>
          : summary.salaryHistory.map((s) => (
            <View key={s.validFrom} style={styles.line}>
              <Body>{s.validTo ? t('py.salary.between', { from: formatDay(language, s.validFrom), to: formatDay(language, s.validTo) }) : t('py.salary.from', { from: formatDay(language, s.validFrom) })}</Body>
              {s.current ? <Chip label={t('py.chip.current')} tone="ok" /> : null}
              {s.reasonCode ? <Body muted>{textOf(t, `py.salary.reason.${s.reasonCode}`, 'py.salary.reason.other')}</Body> : null}
              <Amount value={s.grossAmount} currency={s.currencyCode} />
            </View>
          ))}
      </Card>
    </View>
  );
}

function Loans({ summary }: { summary: PaySummary }) {
  const { t, language } = useLook();
  const rows = summary.loans ?? [];
  if (rows.length === 0) return <Body muted>{t('py.loans.empty')}</Body>;
  return (
    <View style={styles.gap}>
      {rows.map((l) => (
        <Card key={l.id} title={`${nameOf(l.typeName, language, l.typeCode ?? '')} ${l.loanNo}`}>
          <Chip label={textOf(t, `py.loan.status.${l.status}`, 'py.loan.status.other')} tone={l.status === 'rejected' || l.status === 'cancelled' || l.status === 'written_off' ? 'bad' : l.status === 'settled' ? 'ok' : 'wait'} />
          <Row><Body>{t('py.loan.principal')}</Body><Amount value={l.principal} currency={l.currencyCode} /></Row>
          <Row><Body>{t('py.loan.balance')}</Body><Amount value={l.balance} currency={l.currencyCode} /></Row>
          <Body muted>{t('py.loan.left', { count: l.installmentsLeft, total: formatNumber(language, l.installments) })}</Body>
          {l.nextDue ? <Body muted>{t('py.loan.next', { date: formatDay(language, l.nextDue) })}</Body> : null}
        </Card>
      ))}
    </View>
  );
}

function Claims({ summary }: { summary: PaySummary }) {
  const { t } = useLook();
  const rows = summary.claims ?? [];
  if (rows.length === 0) return <Body muted>{t('py.claims.empty')}</Body>;
  return (
    <View style={styles.gap}>
      {rows.map((c) => (
        <Card key={c.id} title={c.title ? `${c.claimNo} ${c.title}` : c.claimNo}>
          <Chip label={textOf(t, `py.claim.status.${c.status}`, 'py.claim.status.other')} tone={c.status === 'rejected' || c.status === 'cancelled' ? 'bad' : c.status === 'reimbursed' ? 'ok' : 'wait'} />
          <Row><Body>{t('py.claim.total')}</Body><Amount value={c.totalAmount} currency={c.currencyCode} /></Row>
          {c.approvedTotal !== null ? <Row><Body>{t('py.claim.approved')}</Body><Amount value={c.approvedTotal} currency={c.currencyCode} /></Row> : null}
          <Body muted>{textOf(t, `py.claim.payment.${c.paymentStatus}`, 'py.claim.payment.none')}</Body>
        </Card>
      ))}
    </View>
  );
}

function fileMessage(t: Translate, out: FileOutcome): string | null {
  switch (out.kind) {
    case 'offline': return t('py.needs_connection');
    case 'needs_proof': return t('py.proof.again');
    case 'not_allowed': return t('py.share.not_allowed');
    case 'shared': return t('py.share.done');
    case 'share_failed': return t('py.share.failed');
    case 'refused': return reasonText(t, out.code);
    default: return null;
  }
}

function Certificates({ summary, controller }: { summary: PaySummary; controller: PayController }) {
  const { t } = useLook();
  const [viewing, setViewing] = useState<Uint8Array | null>(null);
  const [message, setMessage] = useState<string | null>(null);
  const rows = summary.certificates ?? [];
  if (viewing) {
    return (
      <View style={styles.gap}>
        <Button label={t('py.back')} secondary onPress={() => setViewing(null)} />
        <FileViewer bytes={viewing} kind="pdf" secure />
      </View>
    );
  }
  if (rows.length === 0) return <Body muted>{t('py.certificates.empty')}</Body>;
  return (
    <View style={styles.gap}>
      {message ? <Body>{message}</Body> : null}
      {rows.map((c) => (
        <Card key={c.id} title={t('py.certificate.title', { year: String(c.taxYear) })}>
          {c.provisional ? <Chip label={t('py.certificate.provisional')} tone="wait" /> : null}
          <Button label={t('py.certificate.open')} secondary onPress={() => void controller.openCertificate(c.id).then((out) => { if (out.kind === 'file') setViewing(out.bytes); else setMessage(fileMessage(t, out)); })} />
        </Card>
      ))}
    </View>
  );
}

// ------------------------------------------------------------------ one payslip
function PayslipDetail({ controller, summary, payslipId, onBack, onProofNeeded }: { controller: PayController; summary: PaySummary; payslipId: string; onBack: () => void; onProofNeeded: () => void }) {
  const { t, language } = useLook();
  const [state, setState] = useState<PayLoad | null>(null);
  const [viewing, setViewing] = useState<Uint8Array | null>(null);
  const [message, setMessage] = useState<string | null>(null);
  useEffect(() => {
    let live = true;
    // The breakdown of the latest payslip is already in the summary; another one is asked for (online only: nothing of it is kept).
    if (summary.breakdown?.payslipId === payslipId) setState({ kind: 'server', value: summary });
    else void controller.load(payslipId).then((v) => { if (live) setState(v); });
    return () => { live = false; };
  }, [controller, summary, payslipId]);
  useEffect(() => { if (state?.kind === 'needs_proof') onProofNeeded(); }, [state, onProofNeeded]);
  const row = summary.payslips.find((p) => p.id === payslipId) ?? null;
  const after = (out: FileOutcome) => {
    if (out.kind === 'file') setViewing(out.bytes);
    else if (out.kind === 'needs_proof') onProofNeeded();
    else setMessage(fileMessage(t, out));
  };
  if (viewing) {
    return (
      <View style={styles.gap}>
        <Button label={t('py.back')} secondary onPress={() => setViewing(null)} />
        <FileViewer bytes={viewing} kind="pdf" secure />
      </View>
    );
  }
  let body: ReactNode;
  if (state === null) body = <Body muted>{t('py.loading')}</Body>;
  else if (state.kind === 'needs_proof') body = null; // the effect above sends the person to the proof form
  else if (state.kind === 'offline' || state.kind === 'cached') body = <Body muted>{t('py.needs_connection')}</Body>;
  else if (state.kind === 'error') body = <Body>{reasonText(t, state.code)}</Body>;
  else if (!state.value.breakdown) body = <Body muted>{t('py.payslips.empty')}</Body>;
  else {
    const b = state.value.breakdown;
    body = (
      <View style={styles.gap}>
        <Lines title={t('py.earnings')} lines={b.earnings} currency={b.currencyCode} />
        <Lines title={t('py.deductions')} lines={b.deductions} currency={b.currencyCode} />
        <Lines title={t('py.employer')} lines={b.employer} currency={b.currencyCode} />
        <Lines title={t('py.others')} lines={b.others} currency={b.currencyCode} />
        <Totals b={b} />
        <YearToDate b={b} />
      </View>
    );
  }
  return (
    <View style={styles.gap}>
      <Button label={t('py.back')} secondary onPress={onBack} />
      {row ? <Body>{periodLabel(t, language, row)}</Body> : null}
      {body}
      <Button label={t('py.payslip.pdf')} secondary onPress={() => void controller.openPayslip(payslipId).then(after)} />
      {summary.mobile.downloadAllowed ? (
        <Button label={t('py.share.protected')} secondary onPress={() => void controller.sharePayslip(summary, payslipId, row ? `payslip-${row.taxYear}-${String(row.periodNo).padStart(2, '0')}.pdf` : 'payslip.pdf').then(after)} />
      ) : null}
      {summary.mobile.downloadAllowed ? <Body muted>{t('py.share.note')}</Body> : null}
      {message ? <Body>{message}</Body> : null}
    </View>
  );
}

const styles = StyleSheet.create({
  gap: { gap: theme.scale.space3 },
  row: { flexDirection: 'row', gap: theme.scale.space2, flexWrap: 'wrap' },
  line: { gap: theme.scale.space1 },
  input: { borderWidth: theme.scale.borderWidth, borderRadius: theme.scale.radiusControl, paddingHorizontal: theme.scale.space3, minHeight: theme.density.comfortable.touchTarget },
});
