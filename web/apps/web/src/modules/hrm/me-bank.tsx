// The accounts a person's pay goes to, on "My profile" (slices S1.100 item 1 and G4; FR-HRM-SSP-01, FR-HRM-EMP-06, FR-HRM-MOB-62, SSP-09; R-3140, R-3141, R-3620): masked as the server gives them, one number in
// full on a press (`useFullNumber`: in the state of its own row only, every reveal logged), and the request to change them, which always waits for a second person: what waits, what came of it, take it back.
import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { Banner, Button, EmptyState, ErrorPanel, Skeleton, useToast } from '@erp/ui';
import { formatDate, formatInteger, isolate, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { banks as bankApi } from '@erp/generated/api/ref';
import { ApiProblem } from '../../api/client';
import { meApi, type OwnAccount, type OwnBankRequest } from '../../api/me';
import { useAnswerWords, useChange } from '../../app/answer';
import { useShell } from '../../shell/context';
import { AccountDialog, StopDialog, useShare } from '../hr/employee-accounts';
import { useFullNumber } from '../hr/employee-accounts-reveal';
import { ME_KEY, nameOf, useRefusal } from './me-parts';
import { everyPage } from '../../api/every-page';

/** A 4xx is a refusal also when its key has no text here (R-3145): the page then names the key instead of asking to try again. */
function useSaid() {
  const { t, server } = useText();
  const refusal = useRefusal();
  return (e: unknown) => (e instanceof ApiProblem && e.status >= 400 && e.status < 500 && !server(e.key) ? t('me.bank.refused', { code: e.key }) : refusal(e));
}

function useDates() {
  const { locale, timeZone, numbers } = useLocaleSettings();
  return (at: string) => formatDate(at.length === 10 ? `${at}T12:00:00Z` : at, locale === 'ur' ? 'ur' : 'en', timeZone, numbers);
}

type Open = { kind: 'edit'; target: OwnAccount | null } | { kind: 'stop'; target: OwnAccount };

export function MyBankAccounts({ employmentId }: { employmentId: string | undefined }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const { locale, numbers } = useLocaleSettings();
  const refusal = useSaid();
  const [open, setOpen] = useState<Open | null>(null);
  const list = useQuery({ queryKey: [...ME_KEY, 'bank', employmentId ?? ''], queryFn: ({ signal }) => meApi.bankAccounts(employmentId, signal), gcTime: 0, retry: false });
  const banks = useQuery({ queryKey: [...ME_KEY, 'bank-names'], queryFn: () => everyPage((page) => bankApi.list(page)), enabled: can('ref.banks.read'), staleTime: 60_000, retry: false });
  const names = (banks.data ?? []).map((b) => ({ id: b.id, isActive: b.isActive, label: nameOf({ code: b.code, name: b.nameI18n }, locale) }));
  const bankOf = (id: string | null) => names.find((b) => b.id === id)?.label ?? null;
  const data = list.data;
  const accounts = data ? [...data.items, ...data.upcoming] : [];
  const ask = !!data?.mayAsk && data.request?.status !== 'pending';
  const row = (a: OwnAccount) => (
    <Account key={a.id} account={a} bank={bankOf(a.bankId)} seconds={data?.revealSeconds ?? 0} alone={accounts.length === 1}
      {...(ask && writable && !a.validTo ? { onChange: () => setOpen({ kind: 'edit', target: a }), ...(a.splitKind === 'remainder' ? {} : { onStop: () => setOpen({ kind: 'stop', target: a }) }) } : {})} />
  );
  // The open form works on the account as it was read last (R-3714).
  const target = open?.target ? accounts.find((a) => a.id === open.target?.id) ?? open.target : null;
  const form = data && {
    own: true, accounts, firstDay: data.firstDay, banks: names.filter((b) => b.isActive || b.id === target?.bankId), reread: () => list.refetch(), onClose: () => setOpen(null),
    send: (request: { changes: Record<string, unknown>[]; reason?: string }) => meApi.requestBankChange({ ...request, ...(employmentId ? { employmentId } : {}) }),
  };
  return (
    <section className="erp-card erp-stack" aria-label={t('me.bank.title')}>
      <h2>{t('me.bank.title')}</h2>
      {list.isPending && <Skeleton />}
      {list.isError && !data && <ErrorPanel title={t('me.loadError')} message={refusal(list.error)} reference={list.error instanceof ApiProblem ? list.error.reference : null}
        action={<Button onPress={() => { void list.refetch(); }}>{t('common.retry')}</Button>} />}
      {data && (<>
        {data.items.length === 0 ? <EmptyState title={t('me.bank.empty')} /> : <ul className="erp-list">{data.items.map(row)}</ul>}
        {data.upcoming.length > 0 && <><h3>{t('bnk.upcoming')}</h3><ul className="erp-list">{data.upcoming.map(row)}</ul></>}
        {accounts.some((a) => a.iban || a.accountNumber) && <p className="erp-help">{t('me.bank.help', { seconds: formatInteger(data.revealSeconds, numbers) })}</p>}
        {data.request && data.request.status !== 'withdrawn' && <Request request={data.request} bankOf={bankOf} reread={() => list.refetch()} />}
        {ask && <div><Button variant="secondary" isDisabled={!writable} onPress={() => setOpen({ kind: 'edit', target: null })}>{t('bnk.own.add')}</Button></div>}
        {!data.mayAsk && <p className="erp-help">{t('me.bank.change')}</p>}
      </>)}
      {form && open?.kind === 'edit' && <AccountDialog {...form} target={target} />}
      {form && open?.kind === 'stop' && target && <StopDialog {...form} target={target} />}
    </section>
  );
}

function Account({ account: a, bank, seconds, alone, onChange, onStop }: { account: OwnAccount; bank: string | null; seconds: number; alone: boolean; onChange?: () => void; onStop?: () => void }) {
  const { t } = useText();
  const date = useDates();
  const share = useShare();
  const { full, asking, problem, press } = useFullNumber((signal) => meApi.revealBankAccount(a.id, signal), seconds, useSaid());
  const line = (label: string, masked: string | null, shown: string | null | undefined) => (masked ? <span>{label}: <bdi dir="ltr">{shown ?? masked}</bdi></span> : null);
  return (
    <li className="erp-stack">
      <span>
        <strong>{t(`me.bank.mode.${a.paymentMode}` as MessageKey)}</strong>{bank ? <> · <bdi>{bank}</bdi></> : null}{a.accountTitle ? <> · <bdi>{a.accountTitle}</bdi></> : null}
        {' · '}{t('me.since', { date: date(a.validFrom) })}{a.validTo && <> · {t('bnk.until', { date: date(a.validTo) })}</>}
      </span>
      <span>{share(a, alone)}</span>
      <div className="erp-stack" aria-live="polite">
        {line(t('me.bank.iban'), a.iban, full?.iban)}
        {line(t('me.bank.number'), a.accountNumber, full?.accountNumber)}
      </div>
      <div className="erp-row erp-wrap">
        {(a.iban || a.accountNumber) && <Button variant="quiet" isPending={asking} onPress={press}>{t(full ? 'me.bank.hide' : 'me.bank.show')}</Button>}
        {onChange && <Button variant="quiet" onPress={onChange}>{t('bnk.own.change')}</Button>}
        {onStop && <Button variant="quiet" onPress={onStop}>{t('bnk.own.stop')}</Button>}
      </div>
      {problem && <Banner tone="danger">{problem}</Banner>}
    </li>
  );
}

/** What the person asked for last: it waits (and can be taken back), or what came of it. */
function Request({ request: r, bankOf, reread }: { request: OwnBankRequest; bankOf: (id: string | null) => string | null; reread: () => Promise<unknown> }) {
  const { t } = useText();
  const { writable } = useShell();
  const toast = useToast();
  const date = useDates();
  const change = useChange(useAnswerWords(t('bnk.failed')), reread);
  const said = (c: OwnBankRequest['changes'][number]) => {
    const account = [c.paymentMode && t(`me.bank.mode.${c.paymentMode}` as MessageKey), bankOf(c.bankId), c.accountTitle, c.last4 && `****${c.last4}`].filter(Boolean).join(' · ');
    if (c.action === 'end') return t('bnk.act.end', { account: isolate(account), date: date(c.validTo ?? r.requestedAt) });
    return `${t(c.action === 'add' ? 'bnk.act.add' : 'bnk.act.change', { account: isolate(account) })}${c.from ? ` · ${t('bnk.from', { date: date(c.from) })}` : ''}`;
  };
  const waits = r.status === 'pending';
  return (
    <Banner tone={waits ? 'info' : r.status === 'approved' ? 'success' : 'warning'} title={t('bnk.req.title')}>
      <div className="erp-stack">
        <p>{t(`bnk.req.${r.status as 'pending'}`, { date: date(r.requestedAt) })}{waits && <> {t('bnk.req.until', { date: date(r.expiresAt) })}</>}</p>
        <ul>{r.changes.map((c, i) => <li key={i}>{said(c)}</li>)}</ul>
        {r.reason && <p>{t('bnk.req.reason', { reason: isolate(r.reason) })}</p>}
        {change.problem && <Banner tone="danger">{change.problem}</Banner>}
        {waits && <div><Button variant="secondary" isPending={change.busy} isDisabled={!writable}
          onPress={() => { void change.run(() => meApi.withdrawBankChange(r.id), async () => { toast.success(t('bnk.req.withdrawn')); await reread(); }); }}>{t('bnk.req.withdraw')}</Button></div>}
      </div>
    </Banner>
  );
}
