// "My account" (slice S1.95 items 3 and 4; FR-ADM-USR-10, FR-KRN-IAM-01, -02, -04, FR-KRN-AUD-02, FR-KRN-NTF-04; R-2906 to R-2909, R-2911): the password, the second step, where the person is signed in, their own
// sign-ins, and what comes by e-mail. A password or a code lives in the state of the open form only and is cleared when it was sent; it never enters the query cache, an address or a title.
import { useState, type FormEvent } from 'react';
import { useNavigate, useParams } from 'react-router';
import { useInfiniteQuery, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, Dialog, EmptyState, PageHeader, PasswordField, ScrollRegion, StatusChip, Tabs, useToast } from '@erp/ui';
import { isolate, useText } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { account, type OwnSession, type TrustedBrowser } from '../../api/self';
import { NewPasswordFields, useNewPassword } from '../../pages/sign-in';
import { usePageTitle } from '../../pages/errors';
import { useShell } from '../../shell/context';
import NotificationChoices from './self-notifications';
import { CONFIDENTIAL, Loaded, useBrowserName, useSelfAnswer, useWhen } from './self-parts';
import SecondSteps from './self-steps';

const PATH = '/account';
const KEY = ['iam', 'self'] as const;
const WRONG = 'errors.password.current_wrong';

export default function AccountScreen() {
  const { t } = useText();
  const { can, writable } = useShell();
  const navigate = useNavigate();
  const { '*': rest = '' } = useParams();
  usePageTitle(t('self.acc.title'));
  const tabs = [
    ...(can('iam.self.manage') ? [
      { id: 'security', title: t('self.acc.tab.security'), content: <div className="erp-stack"><Password /><SecondSteps /></div> },
      { id: 'places', title: t('self.acc.tab.places'), content: <Places /> },
      { id: 'sign-ins', title: t('self.acc.tab.signIns'), content: <SignIns /> },
    ] : []),
    ...(can('ntf.preferences.read') ? [{ id: 'notifications', title: t('self.acc.tab.notifications'), content: <NotificationChoices /> }] : []),
  ];
  const selected = tabs.find((x) => x.id === rest)?.id ?? tabs[0]?.id;
  return (
    <div className="erp-page erp-stack">
      <PageHeader title={t('self.acc.title')} description={t('self.acc.description')} />
      {!writable && <Banner tone="info">{t('self.readOnly')}</Banner>}
      {selected ? (
        <Tabs label={t('self.acc.title')} tabs={tabs} selectedKey={selected} onSelectionChange={(id) => { if (id !== selected) void navigate(id === tabs[0]?.id ? PATH : `${PATH}/${id}`); }} />
      ) : <EmptyState title={t('self.acc.denied')} />}
    </div>
  );
}

function Password() {
  const { t, server } = useText();
  const { writable } = useShell();
  const { refusal, unclear } = useSelfAnswer();
  const toast = useToast();
  const client = useQueryClient();
  const [doubt, setDoubt] = useState(false); // a change was sent and no answer came: the new password may be in force already (R-3001)
  const [current, setCurrent] = useState('');
  const form = useNewPassword();
  const [currentError, setCurrentError] = useState<string | null>(null);
  const [failed, setFailed] = useState<string | null>(null);
  const [pending, setPending] = useState(false);
  const clear = () => { setCurrent(''); form.fields.onPassword(''); form.fields.onConfirm(''); };
  const submit = async (event: FormEvent) => {
    event.preventDefault();
    setFailed(null);
    setCurrentError(current ? null : t('self.proof.needed'));
    if (!form.validate() || !current) return;
    setPending(true);
    try {
      await account.changePassword(current, form.password);
      clear();
      setDoubt(false);
      toast.success(t('self.pw.done'));
      await client.invalidateQueries({ queryKey: KEY });
    } catch (e) {
      // The rules of the new password go to its field, a wrong current one to that field; both are the server's words.
      const keys = e instanceof ApiProblem ? e.errors : [];
      if (unclear(e)) { clear(); setDoubt(true); await client.invalidateQueries({ queryKey: KEY }); }
      else if (keys.includes(WRONG)) { setCurrent(''); setCurrentError(`${server(WRONG) ?? refusal(e)} ${t('self.proof.lock')}`); }
      else if (keys.length > 0) form.setServerError(refusal(e));
      else setFailed(refusal(e));
    } finally {
      setPending(false);
    }
  };
  return (
    <section className="erp-card erp-self-card erp-stack" aria-labelledby="self-password">
      <h2 id="self-password">{t('self.pw.title')}</h2>
      <p className="erp-muted">{t('self.pw.help')}</p>
      {doubt && <Banner tone="warning">{t('self.pw.unsure')}</Banner>}
      {failed && <Banner tone="danger">{failed}</Banner>}
      <form className="erp-stack erp-self-form" onSubmit={(e) => { void submit(e); }} noValidate>
        <PasswordField label={t('self.pw.current')} autoComplete="current-password" value={current} onChange={setCurrent} isRequired error={currentError} />
        <NewPasswordFields {...form.fields} />
        <div><Button type="submit" variant="primary" isPending={pending} isDisabled={!writable}>{t('self.pw.save')}</Button></div>
      </form>
    </section>
  );
}

function Places() {
  const { t } = useText();
  const { writable } = useShell();
  const when = useWhen();
  const browser = useBrowserName();
  const { refusal } = useSelfAnswer();
  const toast = useToast();
  const client = useQueryClient();
  const sessions = useQuery({ queryKey: [...KEY, 'sessions'], queryFn: ({ signal }) => account.sessions(signal), ...CONFIDENTIAL });
  const browsers = useQuery({ queryKey: [...KEY, 'browsers'], queryFn: ({ signal }) => account.browsers(signal), ...CONFIDENTIAL });
  const [ending, setEnding] = useState<OwnSession | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const act = async (call: () => Promise<unknown>, done: string) => {
    setBusy(true);
    setError(null);
    try {
      await call();
      toast.success(done);
    } catch (e) {
      setError(refusal(e, t('self.unsure')));
    } finally {
      setBusy(false);
      setEnding(null);
      await client.invalidateQueries({ queryKey: KEY });
    }
  };
  const named = (b: TrustedBrowser) => b.label ?? t('self.places.unknown');
  return (
    <div className="erp-stack">
      {error && <Banner tone="danger">{error}</Banner>}
      <section className="erp-card erp-self-card erp-stack" aria-labelledby="self-sessions">
        <h2 id="self-sessions">{t('self.places.sessions')}</h2>
        <p className="erp-muted">{t('self.places.sessions.help')}</p>
        <Loaded query={sessions}>
          {(items) => (
            <ul className="erp-self-list" aria-label={t('self.places.sessions')}>
              {[...items].sort((a, b) => Number(b.isCurrent) - Number(a.isCurrent)).map((s) => (
                <li key={s.id}>
                  <div className="erp-self-main">
                    <strong><bdi>{browser(s.userAgent)}</bdi></strong>
                    <span className="erp-muted">{t('self.places.line', { start: when(s.issuedAt), seen: when(s.lastSeenAt) })}</span>
                    {s.ipAddress && <span className="erp-muted">{t('self.places.address', { address: isolate(s.ipAddress) })}</span>}
                  </div>
                  {s.isCurrent ? <StatusChip status="active" label={t('self.places.here')} />
                    : <Button aria-label={t('self.places.endOne', { name: browser(s.userAgent) })} isDisabled={!writable || busy} onPress={() => setEnding(s)}>{t('self.places.end')}</Button>}
                </li>
              ))}
            </ul>
          )}
        </Loaded>
      </section>
      <section className="erp-card erp-self-card erp-stack" aria-labelledby="self-browsers">
        <h2 id="self-browsers">{t('self.places.browsers')}</h2>
        <p className="erp-muted">{t('self.places.browsers.help')}</p>
        <Loaded query={browsers}>
          {(items) => (items.length === 0 ? <p>{t('self.places.browsers.empty')}</p> : (
            <ul className="erp-self-list" aria-label={t('self.places.browsers')}>
              {items.map((b) => (
                <li key={b.id}>
                  <div className="erp-self-main">
                    <strong><bdi>{named(b)}</bdi></strong>
                    <span className="erp-muted">{t('self.places.browser.line', { start: when(b.createdAt), end: when(b.expiresAt) })}</span>
                  </div>
                  <Button aria-label={t('self.places.forgetOne', { name: named(b) })} isDisabled={!writable || busy} onPress={() => { void act(() => account.forgetBrowser(b.id), t('self.places.forgotten')); }}>{t('self.places.forget')}</Button>
                </li>
              ))}
            </ul>
          ))}
        </Loaded>
      </section>
      {ending && (
        <Dialog title={t('self.places.end.title')} isOpen onOpenChange={(open) => { if (!open && !busy) setEnding(null); }}
          actions={(close) => (<>
            <Button isDisabled={busy} onPress={close}>{t('common.cancel')}</Button>
            <Button variant="danger" isPending={busy} onPress={() => { void act(() => account.endSession(ending.id), t('self.places.ended')); }}>{t('self.places.end')}</Button>
          </>)}>
          <p>{t('self.places.end.body', { name: isolate(browser(ending.userAgent)) })}</p>
        </Dialog>
      )}
    </div>
  );
}

function SignIns() {
  const { t } = useText();
  const when = useWhen();
  const { refusal } = useSelfAnswer();
  const list = useInfiniteQuery({
    queryKey: [...KEY, 'sign-ins'], initialPageParam: undefined as string | undefined, ...CONFIDENTIAL,
    queryFn: ({ pageParam, signal }) => account.signIns(pageParam, signal), getNextPageParam: (last) => last.next ?? undefined,
  });
  const rows = list.data?.pages.flatMap((p) => p.items) ?? [];
  return (
    <section className="erp-card erp-self-card erp-stack" aria-labelledby="self-sign-ins">
      <h2 id="self-sign-ins">{t('self.acc.tab.signIns')}</h2>
      <p className="erp-muted">{t('self.signIns.help')}</p>
      <Loaded query={list}>
        {() => (rows.length === 0 ? <p>{t('self.signIns.empty')}</p> : (
          <ScrollRegion label={t('self.acc.tab.signIns')}>
            <table className="erp-table" aria-label={t('self.acc.tab.signIns')}>
              <thead><tr><th scope="col">{t('self.signIns.when')}</th><th scope="col">{t('self.signIns.result')}</th><th scope="col">{t('self.signIns.address')}</th></tr></thead>
              <tbody>
                {rows.map((r) => {
                  const ok = r.eventType === 'iam.sign_in_succeeded';
                  return (
                    <tr key={r.id}>
                      <th scope="row">{when(r.occurredAt)}</th>
                      <td><StatusChip status={ok ? 'approved' : 'rejected'} label={t(ok ? 'self.signIns.ok' : 'self.signIns.failed')} /></td>
                      <td><bdi>{r.details.ip_address ?? ''}</bdi></td>
                    </tr>
                  );
                })}
              </tbody>
            </table>
          </ScrollRegion>
        ))}
      </Loaded>
      {list.isFetchNextPageError && <Banner tone="danger">{refusal(list.error)}</Banner>}
      {list.hasNextPage && <div><Button isPending={list.isFetchingNextPage} onPress={() => { void list.fetchNextPage(); }}>{t('self.signIns.more')}</Button></div>}
    </section>
  );
}
