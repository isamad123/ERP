// The release notes and version page (slice S1.63a Build item 5; FR-ADM-OPS-09, R-679): the release the system runs, each installed module's version
// against the version this release ships (an update waits when it is newer: the provider, or the on-premises operator, applies it), the maintenance end
// date, the change log of each release with whether the maintenance covers it, and on premises the check of the installation against its signed release
// manifest. Read only: nothing is installed from here. Holders of `cfg.licence.read` only; it answers when the licence is locked.
import { useQuery } from '@tanstack/react-query';
import { Banner, EmptyState, PageHeader, ScrollRegion, StatusChip } from '@erp/ui';
import { useDocumentTitle } from '@erp/engine';
import { useText } from '@erp/i18n';
import { opsApi } from '../../api/ops';
import { useShell } from '../../shell/context';
import { Loaded, useFormats } from './ops-parts';

export default function VersionScreen() {
  const { t, server } = useText();
  const { can } = useShell();
  const f = useFormats();
  useDocumentTitle(t('ver.title'));
  const allowed = can('cfg.licence.read');
  const query = useQuery({ queryKey: ['version'], queryFn: opsApi.version, refetchOnMount: 'always', enabled: allowed });
  return (
    <div className="erp-page">
      <PageHeader title={t('ver.title')} description={t('ver.description')} />
      {!allowed ? <Banner tone="danger">{t('ops.denied')}</Banner> : (
        <Loaded query={query}>
          {(v) => (
            <div className="erp-stack">
              <dl className="erp-stack">
                <div><dt className="erp-small erp-muted">{t('ver.release')}</dt><dd><bdi className="erp-code">{v.releaseVersion}</bdi></dd></div>
                <div><dt className="erp-small erp-muted">{t('ver.maintenance')}</dt><dd>{v.maintenanceExpiresAt ? f.day(v.maintenanceExpiresAt) : t('ver.maintenanceOpen')}</dd></div>
              </dl>
              {v.updatePending ? <Banner tone="info">{t('ver.updatePending')}</Banner> : <Banner tone="success">{t('ver.upToDate')}</Banner>}
              <section className="erp-stack" aria-labelledby="ver-modules">
                <h2 id="ver-modules" className="erp-h3">{t('ver.modules')}</h2>
                <ScrollRegion label={t('ver.modules')}>
                  <table className="erp-table erp-table-stack">
                    <caption className="erp-visually-hidden">{t('ver.modules')}</caption>
                    <thead><tr>
                      <th scope="col">{t('ver.col.module')}</th><th scope="col">{t('ver.col.installed')}</th><th scope="col">{t('ver.col.installedAt')}</th>
                      <th scope="col">{t('ver.col.shipped')}</th><th scope="col">{t('ver.col.state')}</th>
                    </tr></thead>
                    <tbody>
                      {v.modules.map((m) => (
                        <tr key={m.module}>
                          <th scope="row"><bdi className="erp-code">{m.module}</bdi></th>
                          <td><bdi className="erp-code">{m.installed ?? '–'}</bdi></td>
                          <td>{f.when(m.installedAt)}</td>
                          <td><bdi className="erp-code">{m.shipped ?? '–'}</bdi></td>
                          <td><StatusChip status={m.updatePending ? 'pending' : 'active'} label={m.updatePending ? t('ver.state.pending') : t('ver.state.current')} /></td>
                        </tr>
                      ))}
                    </tbody>
                  </table>
                </ScrollRegion>
              </section>
              <section className="erp-stack" aria-labelledby="ver-log">
                <h2 id="ver-log" className="erp-h3">{t('ver.changeLog')}</h2>
                {v.changeLog.length === 0 ? <EmptyState title={t('ver.changeLogEmpty')} /> : v.changeLog.map((n) => (
                  <article key={n.version} className="erp-stack" aria-labelledby={`ver-${n.version}`}>
                    <h3 id={`ver-${n.version}`}><bdi className="erp-code">{n.version}</bdi> · {f.day(n.releasedOn)}{' '}
                      <StatusChip status={n.coveredByMaintenance ? 'active' : 'blocked'} label={n.coveredByMaintenance ? t('ver.covered') : t('ver.notCovered')} /></h3>
                    <p>{server(n.notesKey) ?? t('ver.notesMissing')}</p>
                  </article>
                ))}
              </section>
              {v.check.available && (
                <section className="erp-stack" aria-labelledby="ver-check">
                  <h2 id="ver-check" className="erp-h3">{t('ver.check')}</h2>
                  {v.check.problems.length === 0
                    ? <Banner tone="success">{t(v.check.signatureValid === true ? 'ver.check.passed' : 'ver.check.passedUnsigned', { files: f.int(v.check.files), version: v.check.version ?? '' })}</Banner>
                    : <Banner tone="danger">{t('ver.check.failed', { count: f.int(v.check.problems.length) })}</Banner>}
                  {v.check.signatureValid == null && <Banner tone="info">{t('ver.check.unsigned')}</Banner>}
                  {v.check.problems.length > 0 && <ul>{v.check.problems.map((p) => <li key={p}><bdi className="erp-code">{p}</bdi></li>)}</ul>}
                  <p className="erp-small erp-muted">{t('ver.check.when', { when: f.when(v.check.checkedAt) })}</p>
                </section>
              )}
              <p className="erp-small erp-muted">{t('ver.readOnly')}</p>
            </div>
          )}
        </Loaded>
      )}
    </div>
  );
}
