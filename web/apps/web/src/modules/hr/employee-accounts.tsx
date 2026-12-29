// The forms about payment accounts (slice G4, R-3626; FR-HRM-EMP-06, EMP-18, FR-HRM-MOB-62), used by HR on the employee's page and by the person on "My profile": add an account or change one, with the share of
// the pay it gets and what happens to the account that got the rest so far, and stop one. What is typed stays in the state of the open form only; it is sent once however often it is pressed; an answer nobody
// understands is "not known" (app/answer.tsx). HR also answers the warning that somebody else has the same account.
import { useState } from 'react';
import { Banner, Button, Dialog, SelectField, TextAreaField, TextField, useToast } from '@erp/ui';
import { formatDate, formatDecimal, isolate, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import type { PersonMatch } from '../../api/employees';
import { Meanwhile, useAnswerWords, useChange } from '../../app/answer';
import { useShell } from '../../shell/context';
import { RecordPicker } from '../organization/org-record-picker';
import { IsoDateField } from './employee-pickers';
import { changesOf, emptyForm, hasBank, MODES, problemsOf, restNext, restNow, restPlanned, SHARES, standing, type Account, type AccountForm, type Change } from './employee-accounts-model';
import './employee-accounts-messages';

const SAME = 'errors.hrm.bank_account.possible_duplicates';

export interface AccountRequest { changes: Change[]; reason?: string; duplicates?: string }
export interface AccountsProps {
  /** The person asks for their own accounts: no order of payment, and HR's words are not theirs. */
  own?: boolean;
  accounts: Account[]; firstDay: string; banks: { id: string; label: string }[];
  send: (request: AccountRequest) => Promise<{ status: string }>;
  reread: () => Promise<unknown>;
  onClose: () => void;
}

/** What goes to an account, in words. */
export function useShare(): (a: Account, alone: boolean) => string {
  const { t } = useText();
  const { numbers } = useLocaleSettings();
  return (a, alone) => {
    const value = a.splitValue == null ? '' : formatDecimal(String(a.splitValue), numbers);
    if (a.splitKind === 'percent') return t('bnk.share.percent', { value });
    if (a.splitKind === 'amount') return t('bnk.share.amount', { value });
    return t(alone ? 'bnk.share.all' : 'bnk.share.rest');
  };
}

export function useAccountName(banks: { id: string; label: string }[]): (a: Account) => string {
  const { t } = useText();
  return (a) => isolate([t(`bnk.mode.${a.paymentMode}` as MessageKey), banks.find((b) => b.id === a.bankId)?.label, a.accountTitle, a.iban ?? a.accountNumber].filter(Boolean).join(' · '));
}

/** Sends one request; says what came of it, and keeps the refusal for the fields it names. */
function useRequest({ own, send, reread, onClose }: AccountsProps) {
  const { t } = useText();
  const toast = useToast();
  const say = useAnswerWords(t('bnk.failed'));
  const [refused, setRefused] = useState<ApiProblem | null>(null);
  const change = useChange((e) => { setRefused(e instanceof ApiProblem ? e : null); return say(e); }, reread);
  return {
    refused, problem: change.problem, busy: change.busy,
    run: (request: AccountRequest) => {
      setRefused(null);
      return change.run(() => send(request), async (answer) => {
        toast.success(t(answer.status === 'pending' ? own ? 'bnk.sent.own' : 'bnk.sent' : 'bnk.done'));
        await reread().catch(() => undefined);
        onClose();
      });
    },
  };
}

export function AccountDialog({ target, ...props }: AccountsProps & { target: Account | null }) {
  const { t, server } = useText();
  const { can } = useShell();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const { own = false, accounts, firstDay, banks } = props;
  // `target` is the account as the page read it last; the form knows how it stood when it was opened, so that somebody else's change is seen, named and not undone (R-3714).
  const [was] = useState(target);
  const [first] = useState(() => emptyForm(firstDay, target));
  const [typed, setForm] = useState<AccountForm>(first);
  const f = standing(typed, first, emptyForm(firstDay, target));
  const [pressed, setPressed] = useState(false);
  const request = useRequest(props);
  const nameOf = useAccountName(banks);
  const share = useShare();
  const set = (patch: Partial<AccountForm>) => setForm((s) => ({ ...s, ...patch }));
  const missing = problemsOf(f, target, accounts);
  const now = restNow(f, target, accounts);
  const next = restNext(f, target, accounts);
  const planned = target ? null : restPlanned(f, target, accounts);
  const shares = SHARES.map((id) => ({ id, label: t(`bnk.kind.${id}`) }));
  const same = request.refused?.key === SAME;
  const mode = (id: string) => t(`bnk.mode.${id}` as MessageKey);
  const bankName = (id: string) => banks.find((b) => b.id === id)?.label ?? '';
  const stood = (a: Account | null) => ({ share: a ? share(a, false) : '', iban: a?.iban ?? '', number: a?.accountNumber ?? '' });
  const [before, after] = [stood(was), stood(target)];
  const go = (duplicates?: string) => {
    setPressed(true);
    if (Object.keys(missing).length > 0) return;
    void request.run({ changes: changesOf(f, target, accounts), ...(f.reason.trim() ? { reason: f.reason.trim() } : {}), ...(duplicates ? { duplicates } : {}) });
  };
  /** The form's own word about a field, else the server's about this account (the first change of the request). */
  const error = (field: keyof AccountForm, sent?: string): string | null => {
    const mine = pressed ? missing[field] : undefined;
    if (mine) return t(`bnk.error.${mine}`);
    const key = sent ? request.refused?.fieldErrors[`changes[0].${sent}`]?.[0] : undefined;
    return key ? server(key) ?? null : null;
  };
  const line = (field: 'accountTitle' | 'iban' | 'accountNumber', label: string, more: { help?: string; isCode?: boolean; isRequired?: boolean } = {}) =>
    <TextField label={label} value={f[field]} onChange={(v) => set({ [field]: v })} error={error(field, field)} autoComplete="off" {...more} />;
  const percentOrAmount = (kind: string, field: 'value' | 'otherValue', sent?: string) => (kind === 'percent' || kind === 'amount'
    ? <TextField label={t(kind === 'percent' ? 'bnk.field.percent' : 'bnk.field.amount')} isRequired value={f[field]} onChange={(v) => set({ [field]: v })} error={error(field, sent)} inputMode="decimal" isCode /> : null);
  return (
    <Dialog title={t(target ? 'bnk.change.title' : 'bnk.add.title')} isOpen onOpenChange={(open) => { if (!open && !request.busy) props.onClose(); }}
      actions={() => (<>
        <Button variant="quiet" isDisabled={request.busy} onPress={props.onClose}>{t('common.cancel')}</Button>
        {!same && <Button variant="primary" isPending={request.busy} onPress={() => go()}>{t(own ? 'bnk.ask' : 'bnk.save')}</Button>}
      </>)}>
      <div className="erp-stack">
        {request.problem && !same && <Banner tone="danger">{request.problem}</Banner>}
        {same && <SameAccount matches={(request.refused?.extensions.matches ?? []) as PersonMatch[]} mayDecide={can('hrm.person_duplicate_cases.update')} busy={request.busy} onAnswer={go} />}
        {own && <p className="erp-help">{t('bnk.own.note')}</p>}
        {target && <p>{nameOf(target)}</p>}
        {was && target && <Meanwhile values={[
          [t('bnk.field.mode'), mode(first.paymentMode), mode(typed.paymentMode), mode(target.paymentMode)], [t('bnk.field.bank'), bankName(first.bankId), bankName(typed.bankId), bankName(target.bankId ?? '')],
          [t('bnk.field.title'), first.accountTitle, typed.accountTitle, target.accountTitle ?? ''], [t('bnk.field.iban'), before.iban, before.iban, after.iban], [t('bnk.field.number'), before.number, before.number, after.number],
          [t('bnk.field.share'), before.share, before.share, after.share],
        ]} />}
        <SelectField label={t('bnk.field.mode')} options={MODES.map((id) => ({ id, label: t(`bnk.mode.${id}`) }))} value={f.paymentMode} onChange={(v) => set({ paymentMode: v })} error={error('paymentMode', 'paymentMode')} />
        {hasBank(f.paymentMode) && (<>
          <RecordPicker label={t(f.paymentMode === 'bank_transfer' ? 'bnk.field.bank' : 'bnk.field.provider')} isRequired options={banks} value={f.bankId} onChange={(v) => set({ bankId: v })} error={error('bankId', 'bankId')} />
          {line('accountTitle', t('bnk.field.title'), { isRequired: true })}
          {line('iban', t('bnk.field.iban'), { isCode: true, ...(target?.iban || target?.accountNumber ? { help: t('bnk.keep') } : {}) })}
          {line('accountNumber', t('bnk.field.number'), { isCode: true })}
        </>)}
        <SelectField label={t('bnk.field.share')} options={shares} value={f.share} onChange={(v) => set({ share: v })} error={error('share', 'splitKind')} />
        {percentOrAmount(f.share, 'value', 'splitValue')}
        <IsoDateField label={t('bnk.field.from')} isRequired value={f.from} onChange={(v) => set({ from: v })} error={error('from', target ? 'effectiveFrom' : 'validFrom')} />
        {now && (<>
          <SelectField label={t('bnk.other', { account: nameOf(now) })} options={[{ id: 'end', label: t('bnk.other.end') }, ...shares.filter((s) => s.id !== 'remainder')]} value={f.other} onChange={(v) => set({ other: v })} />
          {percentOrAmount(f.other, 'otherValue')}
        </>)}
        {planned && <p className="erp-help">{t('bnk.until.planned', { account: nameOf(planned), date: isolate(formatDate(`${planned.validFrom}T12:00:00Z`, locale === 'ur' ? 'ur' : 'en', timeZone, numbers)) })}</p>}
        {next.length > 0 && <SelectField label={t('bnk.rest')} isRequired options={next.map((a) => ({ id: a.id, label: nameOf(a) }))} value={f.rest} onChange={(v) => set({ rest: v })} error={error('rest')} />}
        {!own && <TextField label={t('bnk.field.order')} help={target?.priority ? t('bnk.order.keep', { order: String(target.priority) }) : t('bnk.order.help')} value={f.order} onChange={(v) => set({ order: v })} error={error('order', 'priority')} inputMode="numeric" isCode />}
        <TextAreaField label={t('bnk.field.reason')} value={f.reason} onChange={(v) => set({ reason: v })} maxLength={500} />
      </div>
    </Dialog>
  );
}

/** Somebody else has this account (FR-HRM-EMP-18): who, and what HR answers. */
function SameAccount({ matches, mayDecide, busy, onAnswer }: { matches: PersonMatch[]; mayDecide: boolean; busy: boolean; onAnswer: (answer: string) => void }) {
  const { t } = useText();
  return (
    <Banner tone="warning" title={t('bnk.same')}>
      <ul>{matches.map((m, i) => <li key={m.personId ?? i}>{m.inScope ? <><bdi>{m.name}</bdi> <bdi>{m.personNo}</bdi></> : t('bnk.same.hidden')}</li>)}</ul>
      <p>{t(mayDecide ? 'bnk.same.body' : 'bnk.same.reviewOnly')}</p>
      <div className="erp-row erp-wrap">
        {mayDecide && <Button variant="secondary" isPending={busy} onPress={() => onAnswer('distinct')}>{t('bnk.same.distinct')}</Button>}
        <Button variant="secondary" isPending={busy} onPress={() => onAnswer('review')}>{t('bnk.same.review')}</Button>
      </div>
    </Banner>
  );
}

export function StopDialog({ target, ...props }: AccountsProps & { target: Account }) {
  const { t } = useText();
  const [day, setDay] = useState('');
  const request = useRequest(props);
  const nameOf = useAccountName(props.banks);
  return (
    <Dialog title={t('bnk.stop.title')} isOpen onOpenChange={(open) => { if (!open && !request.busy) props.onClose(); }}
      actions={() => (<>
        <Button variant="quiet" isDisabled={request.busy} onPress={props.onClose}>{t('common.cancel')}</Button>
        <Button variant="danger" isPending={request.busy} isDisabled={day === ''} onPress={() => { void request.run({ changes: [{ action: 'end', id: target.id, rowVersion: target.rowVersion, validTo: day }] }); }}>{t(props.own ? 'bnk.ask' : 'bnk.stop')}</Button>
      </>)}>
      <div className="erp-stack">
        {request.problem && <Banner tone="danger">{request.problem}</Banner>}
        <p>{nameOf(target)}</p>
        <p>{t('bnk.stop.body')}</p>
        <IsoDateField label={t('bnk.stop.day')} isRequired value={day} onChange={setDay} />
      </div>
    </Dialog>
  );
}
