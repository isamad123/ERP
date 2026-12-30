// One's own payment accounts on the phone (slice S1.68c item 13 and slice G4; FR-HRM-MOB-61, MOB-62, EMP-06, MSEC-09, FR-XM-32): masked accounts with a reveal that needs a fresh proof and hides itself, what the
// person asked for last, and the form to ask for a change, which always waits for a second person. What is typed lives in the open form only: it is not kept without a connection, not in a draft, not in a log.
import { useCallback, useEffect, useState } from 'react';
import { View } from 'react-native';
import { bankChanges, bankGaps, restNow, restPlanned } from '@erp/mobile-api-client';
import type { BankAccount, BankForm, OwnBank } from '@erp/mobile-api-client';
import { formatDay } from '@erp/mobile-i18n';
import type { MessageKey } from '@erp/mobile-i18n';
import { Body, Button, Card, Chip, TextInput, useLook } from '../shell/ui';
import type { ProfileController, RevealOutcome, Unproven } from './controller';
import { LoadState, nameOf, reasonText, styles, textFor, useInput, useLoaded } from './parts';

type Proof = { password: string };
const MODES = ['bank_transfer', 'mobile_wallet', 'cheque', 'cash'];
const blank = (bank: OwnBank, a: BankAccount | null): BankForm => ({
  paymentMode: a?.paymentMode ?? 'bank_transfer', bankId: a?.bankId ?? '', title: a?.accountTitle ?? '', iban: '', number: '', from: a?.validFrom && a.validFrom > bank.firstDay ? a.validFrom : bank.firstDay,
  share: a?.share ?? 'remainder', value: a?.value ?? '', other: 'none', otherValue: '',
});

/** The password the server asks for once more, for the reveal and for a request. */
function Proof({ say, busy, onProof }: { say: MessageKey; busy: boolean; onProof: (proof: Proof) => void }) {
  const { t } = useLook();
  const inputStyle = useInput();
  const [password, setPassword] = useState('');
  return (
    <View style={styles.gap}>
      <Body>{t('pf.reveal.ask')}</Body>
      <TextInput accessibilityLabel={t('pf.reveal.password')} placeholder={t('pf.reveal.password')} value={password} onChangeText={setPassword} secureTextEntry autoCapitalize="none" autoCorrect={false} style={inputStyle} />
      <Button label={t(say)} busy={busy} onPress={() => onProof({ password })} />
    </View>
  );
}

/** Runs what may want a proof: the message to show, whether the password is asked for, and whether it is done. */
function useProven() {
  const { t } = useLook();
  const [state, setState] = useState<{ asking: boolean; busy: boolean; message: string | null }>({ asking: false, busy: false, message: null });
  const run = async <T extends { kind: string }>(call: () => Promise<T | Unproven>): Promise<T | null> => {
    setState((s) => ({ ...s, busy: true }));
    const out = (await call()) as Unproven | (T & { kind: 'done' });
    const asking = out.kind === 'needs_proof' || out.kind === 'proof_failed' || (out.kind === 'offline' && state.asking);
    setState({ asking, busy: false, message: out.kind === 'proof_failed' ? t('pf.reveal.failed') : out.kind === 'offline' ? t('pf.ask.offline') : out.kind === 'refused' ? reasonText(t, out.code) : null });
    return ['needs_proof', 'proof_failed', 'offline', 'busy', 'refused'].includes(out.kind) ? null : (out as T);
  };
  return { ...state, run };
}

export function BankScreen({ controller, onNotice }: { controller: ProfileController; onNotice: (text: string | null) => void }) {
  const { t, language } = useLook();
  const { state, reload } = useLoaded(() => controller.bank(), [controller]);
  const [seconds, setSeconds] = useState(15);
  const [form, setForm] = useState<{ target: BankAccount | null } | null>(null);
  const taking = useProven();
  useEffect(() => { void controller.load().then((l) => { if (l.kind === 'server') setSeconds(l.value.summary.mobile.bankRevealSeconds); }); }, [controller]);
  if (!state || state.kind !== 'server') return <LoadState state={state} onRetry={reload} />;
  const bank = state.value;
  const r = bank.request;
  if (form) return <AskForm controller={controller} bank={bank} target={form.target} onClose={(sent) => { setForm(null); if (sent) onNotice(t('pf.ask.sent')); reload(); }} />;
  const ask = bank.mayAsk && r?.status !== 'pending';
  const card = (a: BankAccount) => <AccountCard key={a.id} controller={controller} account={a} seconds={seconds} {...(ask && !a.validTo ? { onChange: () => setForm({ target: a }) } : {})} />;
  const withdraw = async (id: string) => { if (await taking.run(() => controller.withdrawBank(id))) onNotice(t('pf.withdrawn')); reload(); };
  return (
    <View style={styles.gap}>
      <Body muted>{t('pf.bank.note')}</Body>
      {r && r.status !== 'withdrawn' ? (
        <Card title={t('pf.ask.mine')}>
          <Chip label={textFor(t, `pf.ask.is.${r.status}`, 'pf.chip.other')} tone={r.status === 'approved' ? 'ok' : r.status === 'pending' ? 'wait' : 'bad'} />
          {r.requestedAt ? <Body muted>{formatDay(language, r.requestedAt.slice(0, 10))}</Body> : null}
          {r.last4.map((x) => <Body key={x}>{`••••${x}`}</Body>)}
          {r.reason ? <Body>{r.reason}</Body> : null}
          {r.status === 'pending' ? <Button label={t('pf.requests.withdraw')} secondary busy={taking.busy} onPress={() => void withdraw(r.id)} /> : null}
          {taking.message ? <Body>{taking.message}</Body> : null}
        </Card>
      ) : null}
      {bank.accounts.length + bank.upcoming.length === 0 ? <Body muted>{t('pf.bank.empty')}</Body> : [...bank.accounts, ...bank.upcoming].map(card)}
      {ask ? <Button label={t('pf.ask.new')} secondary onPress={() => setForm({ target: null })} /> : null}
      {bank.mayAsk ? null : <Body muted>{t('pf.reason.bank_own_requests_off')}</Body>}
    </View>
  );
}

function AccountCard({ controller, account, seconds, onChange }: { controller: ProfileController; account: BankAccount; seconds: number; onChange?: () => void }) {
  const { t, language } = useLook();
  const [shown, setShown] = useState<{ accountNumber: string | null; iban: string | null } | null>(null);
  const proven = useProven();
  // The full value hides itself after the company's number of seconds, and when the person leaves the screen: it is never kept in a place the screen does not own (MSEC-11).
  useEffect(() => {
    if (!shown) return undefined;
    const timer = setTimeout(() => setShown(null), seconds * 1000);
    return () => clearTimeout(timer);
  }, [shown, seconds]);
  const { run } = proven;
  const reveal = useCallback(async (proof?: Proof) => {
    const out = await run(() => controller.reveal(account.id, proof) as Promise<Extract<RevealOutcome, { kind: 'revealed' }> | Unproven>);
    if (out) setShown(out.value);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [controller, account.id]);
  return (
    <Card title={account.accountTitle ?? t('pf.bank.account')}>
      <Body>{`${textFor(t, `pf.bank.mode.${account.paymentMode}`, 'pf.bank.mode.other')}: ${account.value ?? ''}${account.value ? ' ' : ''}${textFor(t, `pf.ask.gets.${account.share}`, 'pf.none')}`}</Body>
      <Body>{shown ? `${shown.iban ?? shown.accountNumber ?? ''}` : `${account.iban ?? account.accountNumber ?? t('pf.masked')}`}</Body>
      {account.validFrom ? <Body muted>{t('pf.bank.since', { date: formatDay(language, account.validFrom) })}</Body> : null}
      {shown ? <Body muted>{t('pf.reveal.hides', { seconds })}</Body> : null}
      {proven.asking ? <Proof say="pf.reveal.confirm" busy={proven.busy} onProof={(p) => void reveal(p)} />
        : shown ? <Button label={t('pf.reveal.hide')} secondary onPress={() => setShown(null)} /> : <Button label={t('pf.reveal.show')} secondary busy={proven.busy} onPress={() => void reveal()} />}
      {proven.message ? <Body>{proven.message}</Body> : null}
      {onChange ? <Button label={t('pf.ask.change')} secondary onPress={onChange} /> : null}
    </Card>
  );
}

function AskForm({ controller, bank, target, onClose }: { controller: ProfileController; bank: OwnBank; target: BankAccount | null; onClose: (sent: boolean) => void }) {
  const { t, language } = useLook();
  const inputStyle = useInput();
  const [f, setForm] = useState(() => blank(bank, target));
  const [find, setFind] = useState('');
  const [gap, setGap] = useState<string | null>(null);
  const banks = useLoaded(() => controller.banks(), [controller]).state;
  const { asking, busy, message, run } = useProven();
  const set = (patch: Partial<BankForm>) => { setForm((o) => ({ ...o, ...patch })); setGap(null); };
  const line = (k: 'title' | 'iban' | 'number' | 'value' | 'otherValue' | 'from', label: MessageKey) => (
    <TextInput key={k} accessibilityLabel={t(label)} placeholder={t(label)} value={f[k]} onChangeText={(v) => set({ [k]: v })} autoCapitalize="none" autoCorrect={false} style={[...inputStyle, gap === k ? styles.bad : null]} maxLength={200} />
  );
  const choices = (label: string, value: string, items: { id: string; label: string }[], onPick: (id: string) => void) => (
    <View accessibilityRole="tablist" accessibilityLabel={label} style={styles.row}>
      <Body>{label}</Body>
      {items.map((o) => <Button key={o.id} label={o.label} secondary={value !== o.id} role="tab" selected={value === o.id} onPress={() => onPick(o.id)} />)}
    </View>
  );
  const shares = (ids: string[]) => ids.map((id) => ({ id, label: textFor(t, `pf.ask.gets.${id}`, 'pf.none') }));
  const bankNames = (banks?.kind === 'server' ? banks.value : []).map((b) => ({ id: b.id, label: nameOf(b.name, language, b.id) }));
  const found = bankNames.filter((b) => b.id === f.bankId || (find.trim().length > 1 && b.label.toLowerCase().includes(find.trim().toLowerCase()))).slice(0, 8);
  const now = restNow(f, target, bank);
  const planned = restPlanned(f, target, bank);
  const stops = f.share === 'none';
  const submit = async (proof?: Proof) => {
    const missing = bankGaps(f, target, bank)[0] ?? null;
    setGap(missing);
    if (!missing && await run(() => controller.askBank(bankChanges(f, target, bank), proof))) onClose(true);
  };
  return (
    <Card title={t(target ? 'pf.ask.change' : 'pf.ask.new')}>
      <Body muted>{t('pf.ask.note')}</Body>
      {choices(t('pf.ask.share'), f.share, shares(['remainder', 'percent', 'amount', ...(target && target.share !== 'remainder' ? ['none'] : [])]), (share) => set({ share }))}
      {f.share === 'percent' || f.share === 'amount' ? line('value', 'pf.ask.value') : null}
      {now ? choices(t('pf.ask.other', { account: now.iban ?? now.accountNumber ?? now.accountTitle ?? '' }), f.other, shares(['none', 'percent', 'amount']), (other) => set({ other })) : null}
      {now && f.other !== 'none' ? line('otherValue', 'pf.ask.value') : null}
      {planned?.validFrom ? <Body>{t(target ? 'pf.ask.planned' : 'pf.ask.until', { account: planned.iban ?? planned.accountNumber ?? planned.accountTitle ?? '', date: formatDay(language, planned.validFrom) })}</Body> : null}
      {stops ? null : choices(t('pf.ask.mode'), f.paymentMode, MODES.map((id) => ({ id, label: textFor(t, `pf.bank.mode.${id}`, 'pf.bank.mode.other') })), (paymentMode) => set({ paymentMode }))}
      {!stops && (f.paymentMode === 'bank_transfer' || f.paymentMode === 'mobile_wallet') ? <>
        <TextInput accessibilityLabel={t('pf.ask.bank')} placeholder={t('pf.ask.bank')} value={find} onChangeText={setFind} autoCorrect={false} style={[...inputStyle, gap === 'bank' ? styles.bad : null]} maxLength={60} />
        {found.length > 0 ? choices(t('pf.ask.found'), f.bankId, found, (bankId) => set({ bankId })) : null}
        {banks && banks.kind !== 'server' ? <LoadState state={banks} onRetry={() => onClose(false)} /> : null}
        {line('title', 'pf.ask.title')}{line('iban', 'pf.ask.iban')}{line('number', 'pf.ask.number')}
        {target ? <Body muted>{t('pf.ask.keep')}</Body> : null}
      </> : null}
      <Body muted>{t('pf.ask.from')}</Body>
      {line('from', 'pf.ask.from')}
      {gap ? <Body>{t('pf.gap', { field: textFor(t, `pf.ask.${gap}`, 'pf.field.other') })}</Body> : null}
      {message ? <Body>{message}</Body> : null}
      {asking ? <Proof say="pf.send" busy={busy} onProof={(p) => void submit(p)} /> : <Button label={t('pf.send')} busy={busy} onPress={() => void submit()} />}
      <Button label={t('pf.cancel')} secondary onPress={() => onClose(false)} />
    </Card>
  );
}
