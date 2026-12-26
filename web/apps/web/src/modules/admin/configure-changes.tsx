// The summary shown in the dialog that publishes an approval route, a document template or a policy (S1.74d2; FR-ADM-NAV-04,
// FR-ADM-NAV-07, R-2082), and to the second person who approves it: what was, what is new, and where. A policy is compared with its latest version, which may start later or have ended (review L8). A summary that cannot be loaded does not stop the person.
import { useQuery } from '@tanstack/react-query';
import { useText } from '@erp/i18n';
import { Banner, ScrollRegion, Skeleton } from '@erp/ui';
import { versionChanges, type PublishedKind } from '../../api/configure-changes';
import './configure-changes-messages';

export function VersionChangesPanel({ kind, versionId }: { kind: PublishedKind; versionId: string }) {
  const { t } = useText();
  const summary = useQuery({ queryKey: ['version-changes', kind, versionId], queryFn: () => versionChanges(kind, versionId), staleTime: 0, gcTime: 0 });
  if (summary.isPending) return <Skeleton />;
  if (summary.isError) return <Banner tone="warning">{t('changes.failed')}</Banner>;
  const { against, changes, more } = summary.data;
  if (against !== null && changes.length === 0) return <p>{t('changes.title')}: {t('changes.none', { n: against })}</p>;
  const place = (path: string) => {
    const line = /^line (\d+)$/.exec(path);
    return line ? t('changes.line', { n: Number(line[1]) }) : <span className="erp-code"><bdi>{path}</bdi></span>;
  };
  const value = (text: string | null) => (text === null ? <span className="erp-muted">{t('changes.absent')}</span> : <bdi>{text}</bdi>);
  return (
    <section className="erp-stack" aria-label={t('changes.title')}>
      <h3 className="erp-h3">{t('changes.title')}</h3>
      <p>{against === null ? t('changes.first') : t(kind === 'policy' ? 'changes.againstLatest' : 'changes.against', { n: against })}</p>
      {against !== null && (
        <ScrollRegion className="erp-table-scroll" label={t('changes.title')}>
          <table className="erp-table erp-table-stack" aria-label={t('changes.title')}>
            <thead><tr><th scope="col">{t('changes.where')}</th><th scope="col">{t('changes.before')}</th><th scope="col">{t('changes.after')}</th></tr></thead>
            <tbody>
              {changes.map((c, i) => (
                <tr key={i}>
                  <th scope="row">{place(c.path)}</th>
                  <td>{value(c.before)}</td>
                  <td>{value(c.after)}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </ScrollRegion>
      )}
      {more && <p className="erp-small erp-muted">{t('changes.more')}</p>}
    </section>
  );
}
