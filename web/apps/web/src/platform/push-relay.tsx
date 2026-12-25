// The push relay page of the vendor console (slice S1.77a Build item 3; R-771, R-778): whether this host's relay can deliver (switched on, a provider, every
// setting set), the on-premises licences that registered with it, their keys, today's and the last days' counts and refusals, and the platform's actions:
// block a licence at once, ask for its unblock (a second platform admin approves it on the requests page), revoke an installation key, raise a licence's
// limits; and registration windows (review H1): a key registers with the licence file alone only while a window opened here is open, and a window admits
// one key. The relay keeps no token, title or message text, and neither does this page. The server decides every rule.
import { useEffect, useState } from 'react';
import { Link as RouterLink, useNavigate, useParams } from 'react-router';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, Dialog, EmptyState, ErrorPanel, PageHeader, ScrollRegion, Skeleton, StatusChip, TextAreaField, TextField, useToast, type Status } from '@erp/ui';
import { formatDate, formatDateTime, formatInteger, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ConsoleProblem, pushRelayApi, type PushRelayDetail, type PushRelayKey, type PushRelayLicence, type PushRelayOverview, type PushRelayWindow } from './api';
import { useConsoleSession } from './ConsoleApp';
import { checkLimits, checkWindow, isKnownRefusal, MAX_LIMIT, MAX_WINDOW_HOURS, missingSettings, relayReady, type LimitProblem } from './push-relay-model';
import { useProblem } from './sign-in';
import './customers-messages';
import './push-relay-messages';
import '../modules/admin/users.css';

const KEY = ['platform', 'push-relay'] as const;
const MANAGE = 'platform.push_relay.manage';
const LICENCE_CHIP: Record<string, Status> = { active: 'active', blocked: 'blocked' };
const KEY_CHIP: Record<string, Status> = { active: 'active', retiring: 'pending', retired: 'inactive', revoked: 'blocked' };
const WINDOW_CHIP: Record<string, Status> = { open: 'pending', used: 'approved', closed: 'inactive', expired: 'inactive' };

type Act = { kind: 'block' | 'unblock'; licence: PushRelayLicence } | { kind: 'revoke'; licence: PushRelayLicence; key: PushRelayKey } | { kind: 'limits'; licence: PushRelayLicence }
  | { kind: 'close'; window: PushRelayWindow } | { kind: 'window'; licenceCode: string } | null;
type ReasonAct = Extract<NonNullable<Act>, { kind: 'block' | 'unblock' | 'revoke' | 'close' }>;

/** The dialog of an action, if one is asked for. */
function ActDialog({ act, onClose }: { act: Act; onClose: () => void }) {
  if (!act) return null;
  if (act.kind === 'limits') return <LimitsDialog licence={act.licence} onClose={onClose} />;
  if (act.kind === 'window') return <OpenWindowDialog licenceCode={act.licenceCode} onClose={onClose} />;
  return <ReasonDialog act={act} onClose={onClose} />;
}

function useFormat() {
  const { t } = useText();
  const { locale, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  return {
    when: (value: string | null) => (value ? formatDateTime(value, lang, 'UTC', numbers) : ''),
    day: (value: string | null) => (value ? formatDate(value, lang, 'UTC', numbers) : ''),
    count: (value: number) => formatInteger(value, numbers),
    /** A limit or setting; null is "not set", which makes the relay refuse. */
    limit: (value: number | null) => (value === null ? t('pcp.notSet') : formatInteger(value, numbers)),
    yesNo: (value: boolean) => t(value ? 'pcp.yes' : 'pcp.no'),
  };
}

/** A refused call in the server's words; a 404 here is the licence, key or window, not a platform user. */
function useExplain() {
  const { t } = useText();
  const problem = useProblem();
  return (error: unknown) => (error instanceof ConsoleProblem && error.status === 404 ? t('pcp.notFound') : problem(error));
}

export default function PushRelayPage() {
  const { id } = useParams();
  return id ? <LicencePage id={id} /> : <OverviewPage />;
}

function OverviewPage() {
  const { t } = useText();
  const { can } = useConsoleSession();
  const [act, setAct] = useState<Act>(null);
  useEffect(() => { document.title = `${t('pcp.title')} – ${t('pc.product')}`; }, [t]);
  const overview = useQuery({ queryKey: KEY, queryFn: ({ signal }) => pushRelayApi.overview(signal), refetchInterval: 30_000 });
  const failure = overview.error instanceof ConsoleProblem ? overview.error : null;
  return (
    <div className="erp-page erp-stack">
      <PageHeader title={t('pcp.title')} description={t('pcp.description')} />
      {overview.isPending ? <Skeleton lines={5} /> : overview.isError ? (
        <ErrorPanel message={failure?.status === 403 ? t('pcp.denied') : t('pcp.loadError')} action={<Button variant="primary" onPress={() => { void overview.refetch(); }}>{t('pcc.retry')}</Button>} />
      ) : (
        <>
          <RelayStatus overview={overview.data} />
          <section className="erp-stack" aria-labelledby="push-relay-windows">
            <h2 id="push-relay-windows">{t('pcp.windows.title')}</h2>
            <p>{t('pcp.windows.help')}</p>
            {can(MANAGE) && <span className="erp-console-filter-actions">
              <Button variant="primary" onPress={() => setAct({ kind: 'window', licenceCode: '' })}>{t('pcp.action.openWindow')}</Button>
            </span>}
            {overview.data.openWindows.length === 0 ? <EmptyState title={t('pcp.windows.noneOpen')} />
              : <WindowTable rows={overview.data.openWindows} caption={t('pcp.windows.openCaption')} showLicence manage={can(MANAGE)} onClose={(w) => setAct({ kind: 'close', window: w })} />}
          </section>
          <section className="erp-stack" aria-labelledby="push-relay-licences">
            <h2 id="push-relay-licences">{t('pcp.licences')}</h2>
            {overview.data.licences.length === 0 ? <EmptyState title={t('pcp.empty')}>{t('pcp.emptyHelp')}</EmptyState> : <LicenceTable rows={overview.data.licences} />}
          </section>
        </>
      )}
      <ActDialog act={act} onClose={() => setAct(null)} />
    </div>
  );
}

/** Whether this host's relay can deliver, and each setting with "not set" where the relay refuses. */
function RelayStatus({ overview }: { overview: PushRelayOverview }) {
  const { t } = useText();
  const f = useFormat();
  const missing = missingSettings(overview);
  return (
    <section className="erp-stack" aria-labelledby="push-relay-status">
      <h2 id="push-relay-status">{t('pcp.relay.title')}</h2>
      {relayReady(overview) ? <Banner tone="success">{t('pcp.relay.ready')}</Banner> : (
        <Banner tone="warning" title={t('pcp.relay.refuses')}>
          <ul>
            {!overview.enabled && <li>{t('pcp.relay.disabled')}</li>}
            {!overview.providerConfigured && <li>{t('pcp.relay.noProvider')}</li>}
            {missing.map((s) => <li key={s}>{t('pcp.relay.settingMissing', { setting: t(`pcp.setting.${s}` as MessageKey) })}</li>)}
          </ul>
        </Banner>
      )}
      <dl className="erp-console-facts">
        <div><dt>{t('pcp.relay.enabled')}</dt><dd>{f.yesNo(overview.enabled)}</dd></div>
        <div><dt>{t('pcp.relay.provider')}</dt><dd>{f.yesNo(overview.providerConfigured)}</dd></div>
        <div><dt>{t('pcp.setting.ratePerMinute')}</dt><dd>{f.limit(overview.ratePerMinute)}</dd></div>
        <div><dt>{t('pcp.setting.ratePerDay')}</dt><dd>{f.limit(overview.ratePerDay)}</dd></div>
        <div><dt>{t('pcp.setting.nonceWindowSeconds')}</dt><dd>{f.limit(overview.nonceWindowSeconds)}</dd></div>
        <div><dt>{t('pcp.setting.deliveryRetentionDays')}</dt><dd>{f.limit(overview.deliveryRetentionDays)}</dd></div>
      </dl>
      <p className="erp-muted">{t('pcp.relay.thisHost')}</p>
    </section>
  );
}

function Refusal({ licence }: { licence: PushRelayLicence }) {
  const { t } = useText();
  const f = useFormat();
  const code = licence.lastRefusalCode;
  if (!code) return <>{t('pcp.noRefusal')}</>;
  return (
    <>
      {isKnownRefusal(code) ? t(`pcp.refusal.${code}` as MessageKey) : <bdi className="erp-code">{code}</bdi>}
      {licence.lastRefusalAt && <><br /><span className="erp-muted">{f.when(licence.lastRefusalAt)}</span></>}
    </>
  );
}

function Limits({ licence }: { licence: PushRelayLicence }) {
  const { t } = useText();
  const f = useFormat();
  return (
    <>
      <span>{t('pcp.perMinute', { value: f.limit(licence.limitPerMinute) })}</span><br />
      <span>{t('pcp.perDay', { value: f.limit(licence.limitPerDay) })}</span>
      {(licence.ratePerMinute !== null || licence.ratePerDay !== null) && <><br /><span className="erp-muted">{t('pcp.raised')}</span></>}
    </>
  );
}

function LicenceTable({ rows }: { rows: PushRelayLicence[] }) {
  const { t } = useText();
  const f = useFormat();
  return (
    <ScrollRegion label={t('pcp.licences')}>
      <table className="erp-table erp-table-stack">
        <caption className="erp-visually-hidden">{t('pcp.licences')}</caption>
        <thead><tr>
          <th scope="col">{t('pcp.col.licence')}</th><th scope="col">{t('pcp.col.status')}</th><th scope="col">{t('pcp.col.version')}</th><th scope="col">{t('pcp.col.addOn')}</th>
          <th scope="col">{t('pcp.col.keys')}</th><th scope="col">{t('pcp.col.today')}</th><th scope="col">{t('pcp.col.limits')}</th><th scope="col">{t('pcp.col.lastRefusal')}</th>
          <th scope="col">{t('pcp.col.lastUsed')}</th>
        </tr></thead>
        <tbody>
          {rows.map((l) => (
            <tr key={l.id}>
              <th scope="row"><RouterLink to={`/push-relay/${l.id}`} aria-label={t('pcp.open', { code: l.licenceCode })}><bdi className="erp-code">{l.licenceCode}</bdi></RouterLink></th>
              <td><StatusChip status={LICENCE_CHIP[l.status] ?? 'info'} label={t(`pcp.status.${l.status}` as MessageKey)} /></td>
              <td>{t('pcp.version', { version: f.count(l.licenceVersion) })}<br />
                <span className="erp-muted">{l.licenceEndsOn ? t('pcp.endsOn', { date: f.day(l.licenceEndsOn) }) : t('pcp.noEnd')}</span></td>
              <td>{f.yesNo(l.mobileApps)}</td>
              <td>{f.count(l.activeKeys)}</td>
              <td>{t('pcp.sentRefused', { sent: f.count(l.sentToday), refused: f.count(l.refusedToday) })}</td>
              <td><Limits licence={l} /></td>
              <td><Refusal licence={l} /></td>
              <td>{f.when(l.lastUsedAt) || t('pcp.never')}</td>
            </tr>
          ))}
        </tbody>
      </table>
    </ScrollRegion>
  );
}

function LicencePage({ id }: { id: string }) {
  const { t } = useText();
  const navigate = useNavigate();
  const { can } = useConsoleSession();
  const f = useFormat();
  const [act, setAct] = useState<Act>(null);
  const detail = useQuery({ queryKey: [...KEY, 'licence', id], queryFn: ({ signal }) => pushRelayApi.licence(id, signal), refetchInterval: 30_000 });
  const code = detail.data?.licence.licenceCode ?? '';
  useEffect(() => { document.title = `${code ? `${code} – ` : ''}${t('pcp.title')} – ${t('pc.product')}`; }, [t, code]);
  if (detail.isPending) return <div className="erp-page erp-stack"><Skeleton lines={6} /></div>;
  if (detail.isError) {
    const status = detail.error instanceof ConsoleProblem ? detail.error.status : 0;
    const message = t(status === 404 ? 'pcp.detail.missing' : status === 403 ? 'pcp.denied' : 'pcp.detail.loadError');
    return (
      <div className="erp-page">
        <ErrorPanel title={message} message={message} action={<span className="erp-console-filter-actions">
          {status !== 404 && status !== 403 && <Button variant="primary" onPress={() => { void detail.refetch(); }}>{t('pcc.retry')}</Button>}
          <Button variant="secondary" onPress={() => { void navigate('/push-relay'); }}>{t('pcp.back')}</Button>
        </span>} />
      </div>
    );
  }

  const d = detail.data;
  const l = d.licence;
  const manage = can(MANAGE);
  const blocked = l.status === 'blocked';
  return (
    <div className="erp-page erp-stack">
      <PageHeader title={l.licenceCode} description={t(`pcp.status.${l.status}` as MessageKey)}
        breadcrumbs={[{ label: t('pcp.title'), href: '/push-relay' }, { label: l.licenceCode }]}
        actions={manage ? (
          <span className="erp-console-filter-actions">
            {!blocked && <Button variant="danger" onPress={() => setAct({ kind: 'block', licence: l })}>{t('pcp.action.block')}</Button>}
            {blocked && !d.openUnblockRequestId && <Button variant="primary" onPress={() => setAct({ kind: 'unblock', licence: l })}>{t('pcp.action.unblock')}</Button>}
            <Button variant="secondary" onPress={() => setAct({ kind: 'limits', licence: l })}>{t('pcp.action.limits')}</Button>
            <Button variant="secondary" onPress={() => setAct({ kind: 'window', licenceCode: l.licenceCode })}>{t('pcp.action.openWindow')}</Button>
          </span>
        ) : undefined} />
      {blocked && (
        <Banner tone="danger" title={t('pcp.blocked.title')}>
          {t('pcp.blocked.body', { by: l.blockedBy ?? t('pcp.unknownPerson'), at: f.when(l.blockedAt) })}{' '}
          {l.blockReason && <bdi>{l.blockReason}</bdi>}
        </Banner>
      )}
      {d.openUnblockRequestId && (
        <Banner tone="info">{t('pcp.unblock.waiting')} <RouterLink to="/requests">{t('pcp.unblock.toRequests')}</RouterLink></Banner>
      )}
      <dl className="erp-console-facts">
        <div><dt>{t('pcp.col.version')}</dt><dd>{t('pcp.version', { version: f.count(l.licenceVersion) })}</dd></div>
        <div><dt>{t('pcp.fact.endsOn')}</dt><dd>{l.licenceEndsOn ? f.day(l.licenceEndsOn) : t('pcp.noEnd')}</dd></div>
        <div><dt>{t('pcp.fact.checked')}</dt><dd>{f.when(l.licenceCheckedAt)}</dd></div>
        <div><dt>{t('pcp.col.addOn')}</dt><dd>{f.yesNo(l.mobileApps)}</dd></div>
        <div><dt>{t('pcp.fact.limitMinute')}</dt><dd>{f.limit(l.limitPerMinute)}{l.ratePerMinute !== null && <> <span className="erp-muted">{t('pcp.raised')}</span></>}</dd></div>
        <div><dt>{t('pcp.fact.limitDay')}</dt><dd>{f.limit(l.limitPerDay)}{l.ratePerDay !== null && <> <span className="erp-muted">{t('pcp.raised')}</span></>}</dd></div>
        <div><dt>{t('pcp.col.today')}</dt><dd>{t('pcp.sentRefused', { sent: f.count(l.sentToday), refused: f.count(l.refusedToday) })}</dd></div>
        <div><dt>{t('pcp.col.lastRefusal')}</dt><dd><Refusal licence={l} /></dd></div>
        <div><dt>{t('pcp.col.lastUsed')}</dt><dd>{f.when(l.lastUsedAt) || t('pcp.never')}</dd></div>
      </dl>
      <Keys detail={d} manage={manage} onRevoke={(key) => setAct({ kind: 'revoke', licence: l, key })} />
      <section className="erp-stack" aria-labelledby="push-relay-licence-windows">
        <h2 id="push-relay-licence-windows">{t('pcp.windows.title')}</h2>
        <p>{t('pcp.windows.help')}</p>
        {d.windows.length === 0 ? <EmptyState title={t('pcp.windows.empty')} />
          : <WindowTable rows={d.windows} caption={t('pcp.windows.licenceCaption', { code: l.licenceCode })} manage={manage} onClose={(w) => setAct({ kind: 'close', window: w })} />}
      </section>
      <Days detail={d} />
      <Outcomes detail={d} />
      <p className="erp-muted">{t('pcp.noContent')}</p>
      <ActDialog act={act} onClose={() => setAct(null)} />
    </div>
  );
}

function Keys({ detail, manage, onRevoke }: { detail: PushRelayDetail; manage: boolean; onRevoke: (key: PushRelayKey) => void }) {
  const { t } = useText();
  const f = useFormat();
  return (
    <section className="erp-stack" aria-labelledby="push-relay-keys">
      <h2 id="push-relay-keys">{t('pcp.keys.title')}</h2>
      {detail.installations.length === 0 ? <EmptyState title={t('pcp.keys.empty')} /> : (
        <ScrollRegion label={t('pcp.keys.title')}>
          <table className="erp-table erp-table-stack">
            <caption className="erp-visually-hidden">{t('pcp.keys.title')}</caption>
            <thead><tr>
              <th scope="col">{t('pcp.keys.col.key')}</th><th scope="col">{t('pcp.keys.col.state')}</th><th scope="col">{t('pcp.keys.col.fingerprint')}</th>
              <th scope="col">{t('pcp.keys.col.registered')}</th><th scope="col">{t('pcp.keys.col.ends')}</th><th scope="col">{t('pcp.col.lastUsed')}</th>
              {manage && <th scope="col">{t('pcp.keys.col.actions')}</th>}
            </tr></thead>
            <tbody>
              {detail.installations.map((k) => (
                <tr key={k.id}>
                  <th scope="row"><bdi className="erp-code">{k.keyId}</bdi>
                    {k.replacesKeyId && <><br /><span className="erp-muted">{t('pcp.keys.replaces')} <bdi className="erp-code">{k.replacesKeyId}</bdi></span></>}</th>
                  <td><StatusChip status={KEY_CHIP[k.state] ?? 'info'} label={t(`pcp.keyState.${k.state}` as MessageKey)} /></td>
                  <td><bdi className="erp-code erp-console-details">{k.fingerprint}</bdi></td>
                  <td>{f.when(k.registeredAt)}</td>
                  <td>{k.revokedAt ? <>{t('pcp.keys.revokedBy', { by: k.revokedBy ?? t('pcp.unknownPerson'), at: f.when(k.revokedAt) })}
                    {k.revokeReason && <><br /><bdi className="erp-muted">{k.revokeReason}</bdi></>}</>
                    : k.retiresAt ? t('pcp.keys.retires', { at: f.when(k.retiresAt) }) : ''}</td>
                  <td>{f.when(k.lastUsedAt) || t('pcp.never')}</td>
                  {manage && <td>{k.state !== 'revoked' && (
                    <Button variant="danger" aria-label={t('pcp.action.revokeFor', { key: k.keyId })} onPress={() => onRevoke(k)}>{t('pcp.action.revoke')}</Button>
                  )}</td>}
                </tr>
              ))}
            </tbody>
          </table>
        </ScrollRegion>
      )}
    </section>
  );
}

/** The last 14 days as a table (the accessible form of the counts; UTC days). */
function Days({ detail }: { detail: PushRelayDetail }) {
  const { t } = useText();
  const f = useFormat();
  return (
    <section className="erp-stack" aria-labelledby="push-relay-days">
      <h2 id="push-relay-days">{t('pcp.days.title')}</h2>
      {detail.days.length === 0 ? <EmptyState title={t('pcp.days.empty')} /> : (
        <ScrollRegion label={t('pcp.days.title')}>
          <table className="erp-table erp-table-stack">
            <caption>{t('pcp.days.caption')}</caption>
            <thead><tr><th scope="col">{t('pcp.days.col.day')}</th><th scope="col">{t('pcp.days.col.sent')}</th><th scope="col">{t('pcp.days.col.refused')}</th></tr></thead>
            <tbody>
              {detail.days.map((day) => (
                <tr key={day.day}>
                  <th scope="row">{f.day(day.day)}</th>
                  <td>{f.count(day.sent)}</td>
                  <td>{f.count(day.refused)}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </ScrollRegion>
      )}
    </section>
  );
}

function Outcomes({ detail }: { detail: PushRelayDetail }) {
  const { t } = useText();
  const f = useFormat();
  return (
    <section className="erp-stack" aria-labelledby="push-relay-outcomes">
      <h2 id="push-relay-outcomes">{t('pcp.outcomes.title')}</h2>
      {detail.outcomes.length === 0 ? <EmptyState title={t('pcp.outcomes.empty')} /> : (
        <table className="erp-table erp-table-stack">
          <caption>{t('pcp.outcomes.caption')}</caption>
          <thead><tr><th scope="col">{t('pcp.outcomes.col.outcome')}</th><th scope="col">{t('pcp.outcomes.col.count')}</th></tr></thead>
          <tbody>
            {detail.outcomes.map((o) => (
              <tr key={o.outcome}>
                <th scope="row">{t(`pcp.outcome.${o.outcome}` as MessageKey)}</th>
                <td>{f.count(o.count)}</td>
              </tr>
            ))}
          </tbody>
        </table>
      )}
    </section>
  );
}

/** Block, ask for the unblock, revoke a key or close a registration window: each with a reason that the platform audit keeps. */
function ReasonDialog({ act, onClose }: { act: ReasonAct; onClose: () => void }) {
  const { t } = useText();
  const toast = useToast();
  const explain = useExplain();
  const client = useQueryClient();
  const [reason, setReason] = useState('');
  const run = useMutation({
    mutationFn: (): Promise<unknown> => act.kind === 'revoke' ? pushRelayApi.revokeKey(act.key.id, reason.trim())
      : act.kind === 'close' ? pushRelayApi.closeWindow(act.window.id, reason.trim())
        : act.kind === 'block' ? pushRelayApi.block(act.licence.id, reason.trim())
          : pushRelayApi.askUnblock(act.licence.id, reason.trim()),
    onSuccess: () => { toast.success(t(`pcp.done.${act.kind}` as MessageKey)); void client.invalidateQueries({ queryKey: ['platform'] }); onClose(); },
  });
  const title = act.kind === 'revoke' ? t('pcp.ask.revoke', { key: act.key.keyId })
    : act.kind === 'close' ? t('pcp.ask.close', { code: act.window.licenceCode })
      : t(`pcp.ask.${act.kind}` as MessageKey, { code: act.licence.licenceCode });
  return (
    <Dialog title={title} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => (<>
        <Button variant="secondary" onPress={close}>{t('pcc.cancel')}</Button>
        <Button variant={act.kind === 'unblock' ? 'primary' : 'danger'} isDisabled={reason.trim() === ''} isPending={run.isPending} onPress={() => run.mutate()}>
          {t(`pcp.submit.${act.kind}` as MessageKey)}
        </Button>
      </>)}>
      <div className="erp-stack">
        {run.isError && <Banner tone="danger">{explain(run.error)}</Banner>}
        <p>{t(`pcp.help.${act.kind}` as MessageKey)}</p>
        <TextAreaField label={t('pcp.reason')} value={reason} onChange={setReason} maxLength={500} isRequired />
      </div>
    </Dialog>
  );
}

const LIMIT_PROBLEM: Record<LimitProblem, MessageKey> = { whole: 'pcp.limits.whole', max: 'pcp.limits.max', order: 'pcp.limits.order' };

/** Raised limits for one licence; an empty field goes back to the relay's setting. */
function LimitsDialog({ licence, onClose }: { licence: PushRelayLicence; onClose: () => void }) {
  const { t } = useText();
  const toast = useToast();
  const explain = useExplain();
  const client = useQueryClient();
  const f = useFormat();
  const [minute, setMinute] = useState(licence.ratePerMinute === null ? '' : String(licence.ratePerMinute));
  const [day, setDay] = useState(licence.ratePerDay === null ? '' : String(licence.ratePerDay));
  const [reason, setReason] = useState('');
  const check = checkLimits(minute, day);
  const run = useMutation({
    mutationFn: () => pushRelayApi.limits(licence.id, check.limits ?? { ratePerMinute: null, ratePerDay: null }, reason.trim()),
    onSuccess: () => { toast.success(t('pcp.done.limits')); void client.invalidateQueries({ queryKey: ['platform'] }); onClose(); },
  });
  return (
    <Dialog title={t('pcp.ask.limits', { code: licence.licenceCode })} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => (<>
        <Button variant="secondary" onPress={close}>{t('pcc.cancel')}</Button>
        <Button variant="primary" isDisabled={check.limits === null || reason.trim() === ''} isPending={run.isPending} onPress={() => run.mutate()}>{t('pcp.submit.limits')}</Button>
      </>)}>
      <div className="erp-stack">
        {run.isError && <Banner tone="danger">{explain(run.error)}</Banner>}
        <p>{t('pcp.help.limits', { max: f.count(MAX_LIMIT) })}</p>
        <TextField label={t('pcp.fact.limitMinute')} value={minute} onChange={setMinute} inputMode="numeric"
          help={t('pcp.limits.empty')} error={check.minute ? t(LIMIT_PROBLEM[check.minute], { max: f.count(MAX_LIMIT) }) : undefined} />
        <TextField label={t('pcp.fact.limitDay')} value={day} onChange={setDay} inputMode="numeric"
          help={t('pcp.limits.empty')} error={check.day ? t(LIMIT_PROBLEM[check.day], { max: f.count(MAX_LIMIT) }) : undefined} />
        <TextAreaField label={t('pcp.reason')} value={reason} onChange={setReason} maxLength={500} isRequired />
      </div>
    </Dialog>
  );
}

/** Registration windows: open ones on the overview (with their licence), or every window of one licence, newest first. */
function WindowTable({ rows, caption, showLicence = false, manage, onClose }: {
  rows: PushRelayWindow[]; caption: string; showLicence?: boolean; manage: boolean; onClose: (window: PushRelayWindow) => void;
}) {
  const { t } = useText();
  const f = useFormat();
  return (
    <ScrollRegion label={caption}>
      <table className="erp-table erp-table-stack">
        <caption className="erp-visually-hidden">{caption}</caption>
        <thead><tr>
          {showLicence && <th scope="col">{t('pcp.col.licence')}</th>}
          <th scope="col">{t('pcp.windows.col.state')}</th><th scope="col">{t('pcp.windows.col.opened')}</th><th scope="col">{t('pcp.windows.col.closes')}</th>
          <th scope="col">{t('pcp.windows.col.reason')}</th><th scope="col">{t('pcp.windows.col.outcome')}</th>
          {manage && <th scope="col">{t('pcp.keys.col.actions')}</th>}
        </tr></thead>
        <tbody>
          {rows.map((w) => (
            <tr key={w.id}>
              {showLicence && <th scope="row"><bdi className="erp-code">{w.licenceCode}</bdi></th>}
              <td><StatusChip status={WINDOW_CHIP[w.state] ?? 'info'} label={t(`pcp.windowState.${w.state}` as MessageKey)} /></td>
              <td>{t('pcp.windows.openedBy', { by: w.openedBy ?? t('pcp.unknownPerson'), at: f.when(w.openedAt) })}</td>
              <td>{f.when(w.closesAt)}</td>
              <td><bdi>{w.reason}</bdi></td>
              <td>{w.usedKeyId ? <>{t('pcp.windows.usedBy', { at: f.when(w.usedAt) })} <bdi className="erp-code">{w.usedKeyId}</bdi></>
                : w.closedAt ? t('pcp.windows.closedBy', { by: w.closedBy ?? t('pcp.unknownPerson'), at: f.when(w.closedAt) }) : ''}</td>
              {manage && <td>{w.state === 'open' && (
                <Button variant="secondary" aria-label={t('pcp.action.closeWindowFor', { code: w.licenceCode })} onPress={() => onClose(w)}>{t('pcp.action.closeWindow')}</Button>
              )}</td>}
            </tr>
          ))}
        </tbody>
      </table>
    </ScrollRegion>
  );
}

const CODE_PROBLEM: Record<'required' | 'long', MessageKey> = { required: 'pcp.window.codeRequired', long: 'pcp.window.codeLong' };

/** Open a registration window; the licence code is typed because a brand-new customer has no licence row yet. */
function OpenWindowDialog({ licenceCode, onClose }: { licenceCode: string; onClose: () => void }) {
  const { t } = useText();
  const toast = useToast();
  const explain = useExplain();
  const client = useQueryClient();
  const f = useFormat();
  const [code, setCode] = useState(licenceCode);
  const [hours, setHours] = useState('24');
  const [reason, setReason] = useState('');
  const check = checkWindow(code, hours, reason);
  // The server answers errors.platform.request_already_open when the licence already has an open window; say so in the window's own words.
  const refusal = (error: unknown) => (error instanceof ConsoleProblem && error.key === 'errors.platform.request_already_open' ? t('pcp.window.alreadyOpen') : explain(error));
  const run = useMutation({
    mutationFn: () => pushRelayApi.openWindow(check.input ?? { licenceCode: code.trim(), hours: 0, reason: reason.trim() }),
    onSuccess: () => { toast.success(t('pcp.done.window')); void client.invalidateQueries({ queryKey: ['platform'] }); onClose(); },
  });
  return (
    <Dialog title={t('pcp.ask.window')} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => (<>
        <Button variant="secondary" onPress={close}>{t('pcc.cancel')}</Button>
        <Button variant="primary" isDisabled={check.input === null} isPending={run.isPending} onPress={() => run.mutate()}>{t('pcp.submit.window')}</Button>
      </>)}>
      <div className="erp-stack">
        {run.isError && <Banner tone="danger">{refusal(run.error)}</Banner>}
        <p>{t('pcp.windows.help')}</p>
        <TextField label={t('pcp.window.code')} value={code} onChange={setCode} isRequired isCode help={t('pcp.window.codeHelp')}
          error={check.code && code !== '' ? t(CODE_PROBLEM[check.code]) : undefined} />
        <TextField label={t('pcp.window.hours')} value={hours} onChange={setHours} inputMode="numeric" isRequired
          help={t('pcp.window.hoursHelp', { max: f.count(MAX_WINDOW_HOURS) })} error={check.hours ? t('pcp.window.hoursRange', { max: f.count(MAX_WINDOW_HOURS) }) : undefined} />
        <TextAreaField label={t('pcp.reason')} value={reason} onChange={setReason} maxLength={500} isRequired />
      </div>
    </Dialog>
  );
}
