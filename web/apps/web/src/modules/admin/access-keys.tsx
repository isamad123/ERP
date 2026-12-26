// Encryption and keys (S1.74d3; FR-ADM-SEC-04, R-1265, R-1380): what each key protects, its version, since when, when its rotation is due and who rotates it; on premises an administrator asks for a
// new key for field values, a second person approves it, and the page follows the work. No key material is ever sent to a browser.
import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, PageHeader, ScrollRegion, StatusChip, useToast } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { keysApi, type KeyRotation, type KeysPage } from '../../api/access-keys';
import { useShell } from '../../shell/context';
import { Loaded, useFormats } from './ops-parts';
import { ReasonDialog } from './users-parts';
import './access-keys-messages';
import './configure.css';

const RUNNING = ['queued', 'running'];
const PURPOSES = ['field_values', 'files', 'sign_in_tokens', 'audit_person_keys'];
const busy = (r: KeyRotation | null) => r !== null && (r.requestStatus === 'pending' || RUNNING.includes(r.jobStatus ?? ''));

export default function KeysScreen() {
  const { t } = useText();
  const { can } = useShell();
  useDocumentTitle(t('keys.title'));
  const allowed = can('iam.keys.read');
  const query = useQuery({ queryKey: ['iam', 'keys'], queryFn: keysApi.read, refetchOnMount: 'always', enabled: allowed, refetchInterval: (q) => (busy(q.state.data?.fieldKeyRotation ?? null) ? 10_000 : false) });
  return (
    <div className="erp-page">
      <PageHeader title={t('keys.title')} description={t('keys.description')} />
      {!allowed ? <Banner tone="danger">{t('ops.denied')}</Banner> : <Loaded query={query}>{(page) => <Keys page={page} reload={async () => { await query.refetch(); }} />}</Loaded>}
    </div>
  );
}

function Keys({ page, reload }: { page: KeysPage; reload: () => Promise<void> }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const toast = useToast();
  const f = useFormats();
  const [asking, setAsking] = useState(false);
  const name = (prefix: string, code: string, known: readonly string[]) => (known.includes(code) ? t(`${prefix}.${code}` as MessageKey) : code);
  return (
    <div className="erp-stack">
      <p className="erp-small erp-muted">{t('keys.period', { days: page.rotationDays })}</p>
      <ScrollRegion className="erp-table-scroll" label={t('keys.title')}>
        <table className="erp-table erp-table-stack" aria-label={t('keys.title')}>
          <thead><tr><th scope="col">{t('keys.purpose')}</th><th scope="col">{t('keys.version')}</th><th scope="col">{t('keys.since')}</th><th scope="col">{t('keys.due')}</th><th scope="col">{t('keys.by')}</th></tr></thead>
          <tbody>
            {page.keys.map((k) => (
              <tr key={k.purpose}>
                <th scope="row">{name('keys.purpose', k.purpose, PURPOSES)}</th>
                <td>{k.rotatedBy === 'not_rotated' ? (k.count === null ? '–' : t('keys.count', { count: k.count })) : <bdi className="erp-code">{k.version}</bdi>}</td>
                <td>{f.day(k.since)}</td>
                <td>{f.day(k.rotationDue)}{k.overdue && <> <StatusChip status="pending" label={t('keys.overdue')} /></>}</td>
                <td>{name('keys.by', k.rotatedBy, ['operator', 'tenant_admin', 'not_rotated'])}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </ScrollRegion>
      <section className="erp-stack" aria-labelledby="keys-rotation">
        <h2 id="keys-rotation" className="erp-h3">{t('keys.rotation')}</h2>
        {!page.fieldKeyRotationAllowed && <p>{t('keys.rotation.vendor')}</p>}
        {page.fieldKeyRotation && <Rotation rotation={page.fieldKeyRotation} />}
        {page.fieldKeyRotationAllowed && writable && can('iam.keys.rotate') && !busy(page.fieldKeyRotation) && <div><Button variant="secondary" onPress={() => setAsking(true)}>{t('keys.rotate')}</Button></div>}
      </section>
      {asking && (
        <ReasonDialog isOpen title={t('keys.rotate')} effect={t('keys.rotate.effect')} confirmLabel={t('keys.rotate.confirm')} onClose={() => setAsking(false)}
          onConfirm={async (reason) => { await keysApi.rotate(reason); await reload(); toast.success(t('keys.rotate.asked')); }} />
      )}
    </div>
  );
}

function Rotation({ rotation: r }: { rotation: KeyRotation }) {
  const { t, server } = useText();
  const f = useFormats();
  const state = r.requestStatus === 'pending' ? 'pending' : r.requestStatus !== 'approved' ? 'refused' : r.jobStatus === 'queued' && r.errorKey ? 'retry' : RUNNING.includes(r.jobStatus ?? '') ? 'running' : r.jobStatus === 'succeeded' ? 'done' : r.jobStatus === null ? 'approved' : 'failed';
  return (
    <div className="erp-card erp-config-card" role="status">
      <span className="erp-row erp-wrap">
        <StatusChip status={state === 'done' ? 'approved' : state === 'refused' || state === 'failed' ? 'rejected' : 'pending'} label={t(`keys.state.${state}` as MessageKey)} />
        <span>{t('keys.asked', { when: f.when(r.requestedAt) })}</span>
      </span>
      {r.errorKey && <Banner tone={state === 'failed' ? 'danger' : 'warning'}>{server(r.errorKey) ?? t('ops.error.generic')}{state === 'retry' && r.nextTryAt && <> {t('keys.nextTry', { when: f.when(r.nextTryAt) })}</>}</Banner>}
      {r.toVersion !== null && <p>{t('keys.versions', { from: `v${r.fromVersion ?? 1}`, to: `v${r.toVersion}` })}</p>}
      {state === 'running' && r.progressPct !== null && <p>{t('keys.progress', { percent: f.int(Math.floor(r.progressPct)) })}</p>}
      {r.reencrypted !== null && <p>{t('keys.reencrypted', { count: r.reencrypted })}{(r.keptLocked ?? 0) > 0 && <> {t('keys.kept', { count: r.keptLocked ?? 0 })}</>}</p>}
      {(r.keptUnreadable ?? 0) > 0 && <Banner tone="warning">{t('keys.unreadable', { count: r.keptUnreadable ?? 0 })}</Banner>}
      {r.columnsNotCovered.length > 0 && <p className="erp-small erp-muted">{t('keys.notCovered')} <bdi className="erp-code">{r.columnsNotCovered.join(', ')}</bdi></p>}
    </div>
  );
}
