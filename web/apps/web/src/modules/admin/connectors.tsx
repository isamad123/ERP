// Connector manager (slice S1.74d2, FR-ADM-INT-03, R-2077, R-2078): what the product can connect to, by group; what is set up and by whom; whether its secret is stored (never the secret); the last run,
// the last check and the log of checks. A group without a shipped connector says so.
import { useState } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, Dialog, Link, PageHeader, StatusChip, useToast } from '@erp/ui';
import { useText } from '@erp/i18n';
import { connectorsApi, type Connector, type ConnectorEvent, type ConnectorInstance } from '../../api/connectors';
import { useShell } from '../../shell/context';
import { Loaded, useFormats, useProblemText } from './ops-parts';
import './connectors-messages';
import './configure.css';

const KEY = ['itg', 'connectors'];
const OUTCOMES = { ok: 'conn.outcome.ok', failed: 'conn.outcome.failed', not_configured: 'conn.outcome.not_configured', paused: 'conn.outcome.paused', blocked: 'conn.outcome.blocked' } as const;
const STATES = { active: ['active', 'conn.state.active'], disabled: ['inactive', 'conn.state.disabled'], error: ['blocked', 'conn.state.error'] } as const;

export default function ConnectorsScreen() {
  const { t, server } = useText();
  useDocumentTitle(t('conn.title'));
  const groups = useQuery({ queryKey: KEY, queryFn: connectorsApi.catalogue, refetchOnMount: 'always' });
  return (
    <div className="erp-page">
      <PageHeader title={t('conn.title')} description={t('conn.description')} actions={<Button variant="secondary" onPress={() => { void groups.refetch(); }}>{t('ops.refresh')}</Button>} />
      <Loaded query={groups}>{(list) => (
        <div className="erp-stack">
          {list.map((g) => (
            <section key={g.code} className="erp-stack" aria-labelledby={`conn-${g.code}`}>
              <h2 id={`conn-${g.code}`} className="erp-h3">{server(g.nameKey)}</h2>
              {g.connectors.length === 0 ? <p className="erp-muted">{t('conn.none')}</p> : g.connectors.map((c) => <ConnectorCard key={c.code} connector={c} />)}
            </section>
          ))}
        </div>
      )}</Loaded>
    </div>
  );
}

function ConnectorCard({ connector: c }: { connector: Connector }) {
  const { t, server } = useText();
  const name = server(c.nameKey) ?? c.code;
  return (
    <div className="erp-card erp-config-card">
      <h3 className="erp-label">{name}</h3>
      <p className="erp-small erp-muted">{c.managePath ? <Link href={c.managePath}>{t('conn.setBy.screen')}</Link> : t('conn.setBy.operator')}</p>
      {c.instances.length === 0 && <p className="erp-muted">{t('conn.notSet')}</p>}
      {c.instances.map((i) => <Instance key={i.id ?? 'all'} connector={c} instance={i} name={i.name ?? name} />)}
    </div>
  );
}

function Instance({ connector: c, instance: i, name }: { connector: Connector; instance: ConnectorInstance; name: string }) {
  const { t, server } = useText();
  const { can, writable } = useShell();
  const f = useFormats();
  const toast = useToast();
  const queryClient = useQueryClient();
  const problemText = useProblemText();
  const [log, setLog] = useState(false);
  const [busy, setBusy] = useState(false);
  const [failure, setFailure] = useState<string | null>(null);
  const [state, label] = STATES[i.status as keyof typeof STATES] ?? STATES.error;
  const check = async () => {
    setBusy(true);
    setFailure(null);
    try {
      await connectorsApi.check(c.code, i.id);
      toast.success(t('conn.check.asked'));
    } catch (error) {
      setFailure(problemText(error));
    } finally {
      setBusy(false);
      void queryClient.invalidateQueries({ queryKey: KEY });
    }
  };
  return (
    <section className="erp-stack" aria-label={name}>
      <div className="erp-row erp-wrap"><strong><bdi>{name}</bdi></strong><StatusChip status={state} label={t(label)} /></div>
      <dl className="erp-row erp-wrap">
        {c.fields.map((field) => (
          <div key={field.name}>
            <dt className="erp-small erp-muted">{server(field.labelKey)}</dt>
            <dd>{field.type === 'secret' ? t(i.secretStored ? 'conn.secret.stored' : 'conn.secret.missing') : <bdi dir="ltr">{i.values[field.name] ?? '–'}</bdi>}</dd>
          </div>
        ))}
        <div><dt className="erp-small erp-muted">{t('conn.lastRun')}</dt><dd>{f.when(i.lastRunAt)}</dd></div>
        {c.canCheck && <div><dt className="erp-small erp-muted">{t('conn.lastCheck')}</dt><dd>{i.lastCheck ? <Result event={i.lastCheck} /> : '–'}</dd></div>}
      </dl>
      {failure && <Banner tone="danger">{failure}</Banner>}
      {c.canCheck && (
        <div className="erp-row erp-wrap">
          {writable && can('itg.connectors.check') && <Button variant="primary" isPending={busy} aria-label={t('conn.check.aria', { name })} onPress={() => { void check(); }}>{t('conn.check')}</Button>}
          <Button variant="secondary" aria-label={t('conn.log.aria', { name })} onPress={() => setLog(true)}>{t('conn.log')}</Button>
        </div>
      )}
      {log && <Log connector={c} id={i.id} name={name} onClose={() => setLog(false)} />}
    </section>
  );
}

/** When, what, and the plain reason of a check. */
function Result({ event }: { event: ConnectorEvent }) {
  const { t, server } = useText();
  const f = useFormats();
  const outcome = OUTCOMES[event.outcome as keyof typeof OUTCOMES] ?? OUTCOMES.failed;
  return <>{f.when(event.at)}: <strong>{t(outcome)}</strong>{event.errorKey && <> {server(event.errorKey)}</>}</>;
}

function Log({ connector, id, name, onClose }: { connector: Connector; id: string | null; name: string; onClose: () => void }) {
  const { t } = useText();
  const events = useQuery({ queryKey: [...KEY, connector.code, id], queryFn: () => connectorsApi.events(connector.code, id), refetchOnMount: 'always' });
  return (
    <Dialog title={t('conn.log.aria', { name })} isOpen onOpenChange={(open) => { if (!open) onClose(); }} actions={() => <Button variant="secondary" onPress={onClose}>{t('common.close')}</Button>}>
      <Loaded query={events}>{(list) => list.length === 0 ? <p className="erp-muted">{t('conn.log.empty')}</p> : (
        <ul className="erp-stack">{list.map((e, n) => <li key={n}><Result event={e} />{e.requestedByName && <span className="erp-small erp-muted"> <bdi>{e.requestedByName}</bdi></span>}</li>)}</ul>
      )}</Loaded>
    </Dialog>
  );
}
