// The accounts a person's pay goes to, on "My profile" (slice S1.100 item 1; FR-HRM-SSP-01, FR-HRM-EMP-06, SSP-09; R-3140, R-3141): masked as the server gives them, and one number in full on a press. A full
// number lives in the state of its own row and nowhere else: no query or mutation (their caches keep an answer), no title, address or message. It goes after the customer's number of seconds, when the page is
// left and when the window is no longer looked at. Every reveal is logged by the server.
import { useEffect, useRef, useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { Banner, Button, EmptyState, ErrorPanel, Skeleton } from '@erp/ui';
import { formatDate, formatInteger, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { banks as bankApi } from '@erp/generated/api/ref';
import { ApiProblem } from '../../api/client';
import { meApi, type OwnAccount } from '../../api/me';
import { useShell } from '../../shell/context';
import { ME_KEY, nameOf, useRefusal } from './me-parts';
import { everyPage } from '../../api/every-page';

/** A 4xx is a refusal also when its key has no text here (R-3145): the page then names the key instead of asking to try again. */
function useSaid() {
  const { t, server } = useText();
  const refusal = useRefusal();
  return (e: unknown) => (e instanceof ApiProblem && e.status >= 400 && e.status < 500 && !server(e.key) ? t('me.bank.refused', { code: e.key }) : refusal(e));
}

export function MyBankAccounts({ employmentId }: { employmentId: string | undefined }) {
  const { t } = useText();
  const { can } = useShell();
  const { locale, numbers } = useLocaleSettings();
  const refusal = useSaid();
  const list = useQuery({ queryKey: [...ME_KEY, 'bank', employmentId ?? ''], queryFn: ({ signal }) => meApi.bankAccounts(employmentId, signal), gcTime: 0, retry: false });
  const banks = useQuery({ queryKey: [...ME_KEY, 'bank-names'], queryFn: () => everyPage((page) => bankApi.list(page)), enabled: can('ref.banks.read'), staleTime: 60_000, retry: false });
  const bankOf = (id: string | null) => { const b = banks.data?.find((x) => x.id === id); return b ? nameOf({ code: b.code, name: b.nameI18n }, locale) : null; };
  const data = list.data;
  return (
    <section className="erp-card erp-stack" aria-label={t('me.bank.title')}>
      <h2>{t('me.bank.title')}</h2>
      {list.isPending && <Skeleton />}
      {list.isError && !data && <ErrorPanel title={t('me.loadError')} message={refusal(list.error)} reference={list.error instanceof ApiProblem ? list.error.reference : null}
        action={<Button onPress={() => { void list.refetch(); }}>{t('common.retry')}</Button>} />}
      {data && (data.items.length === 0 ? <EmptyState title={t('me.bank.empty')} /> : (
        <>
          <ul className="erp-list">{data.items.map((a) => <Account key={a.id} account={a} bank={bankOf(a.bankId)} seconds={data.revealSeconds} />)}</ul>
          {data.items.some((a) => a.iban || a.accountNumber) && <p className="erp-help">{t('me.bank.help', { seconds: formatInteger(data.revealSeconds, numbers) })}</p>}
        </>
      ))}
      {data && <p className="erp-help">{t('me.bank.change')}</p>}
    </section>
  );
}

function Account({ account: a, bank, seconds }: { account: OwnAccount; bank: string | null; seconds: number }) {
  const { t } = useText();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const refusal = useSaid();
  const [full, setFull] = useState<{ accountNumber: string | null; iban: string | null } | null>(null);
  const [asking, setAsking] = useState(false);
  const [problem, setProblem] = useState<string | null>(null);
  const request = useRef<AbortController | null>(null);

  // Left, or not looked at: the number goes, and an answer still on its way is not shown.
  useEffect(() => {
    const away = () => { if (document.hidden) { request.current?.abort(); setFull(null); } };
    document.addEventListener('visibilitychange', away);
    return () => { document.removeEventListener('visibilitychange', away); request.current?.abort(); };
  }, []);
  useEffect(() => {
    if (!full) return undefined;
    const timer = window.setTimeout(() => setFull(null), seconds * 1000);
    return () => window.clearTimeout(timer);
  }, [full, seconds]);

  const reveal = async () => {
    const mine = new AbortController();
    request.current = mine;
    setProblem(null);
    setAsking(true);
    try {
      const answer = await meApi.revealBankAccount(a.id, mine.signal);
      if (!mine.signal.aborted) setFull({ accountNumber: answer.accountNumber, iban: answer.iban });
    } catch (e) {
      if (!mine.signal.aborted) setProblem(refusal(e));
    }
    setAsking(false);
  };

  const line = (label: string, masked: string | null, shown: string | null | undefined) => (masked ? <span>{label}: <bdi dir="ltr">{shown ?? masked}</bdi></span> : null);
  return (
    <li className="erp-stack">
      <span>
        <strong>{t(`me.bank.mode.${a.paymentMode}` as MessageKey)}</strong>{bank ? <> · <bdi>{bank}</bdi></> : null}{a.accountTitle ? <> · <bdi>{a.accountTitle}</bdi></> : null}
        {' · '}{t('me.since', { date: formatDate(`${a.validFrom}T12:00:00Z`, locale === 'ur' ? 'ur' : 'en', timeZone, numbers) })}
      </span>
      <div className="erp-stack" aria-live="polite">
        {line(t('me.bank.iban'), a.iban, full?.iban)}
        {line(t('me.bank.number'), a.accountNumber, full?.accountNumber)}
      </div>
      {(a.iban || a.accountNumber) && <div><Button variant="quiet" isPending={asking} onPress={() => { if (full) setFull(null); else void reveal(); }}>{t(full ? 'me.bank.hide' : 'me.bank.show')}</Button></div>}
      {problem && <Banner tone="danger">{problem}</Banner>}
    </li>
  );
}
