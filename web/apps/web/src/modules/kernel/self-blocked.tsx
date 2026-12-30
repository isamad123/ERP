// Files the virus scan stopped (G26, B115; FR-KRN-DOC-03, FR-ADM-OPS-05; R-3923, R-3924): the reader's own, and for whoever answers for the keeping of files those of their companies. The server leaves out what the reader may
// not know: the name of a file is that of its record, so it is shown only to whoever may read the record, and nothing about the kind when the matter is confidential. There is nothing to press: a blocked file is never opened again.
import { useQuery } from '@tanstack/react-query';
import { EmptyState, PageHeader, ScrollRegion } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { blockedFiles } from '../../api/self';
import { usePageTitle } from '../../pages/errors';
import '../admin/exports-admin-messages';
import { CONFIDENTIAL, Loaded, useWhen } from './self-parts';

export default function BlockedFilesScreen() {
  const { t, has } = useText();
  const when = useWhen();
  usePageTitle(t('self.blocked.title'));
  const query = useQuery({ queryKey: ['doc', 'blocked'], queryFn: ({ signal }) => blockedFiles(signal), ...CONFIDENTIAL });
  const kind = (owner: string | null) => { const key = `port.kind.${owner}`; return owner !== null && has(key) ? t(key as MessageKey) : t('self.blocked.noKind'); };
  return (
    <div className="erp-page">
      <PageHeader title={t('self.blocked.title')} description={t('self.blocked.description')} />
      <Loaded query={query}>{({ files, more }) => (files.length === 0 ? <EmptyState title={t('self.blocked.none')}>{t('self.blocked.none.body')}</EmptyState> : (
        <div className="erp-stack">
          <ScrollRegion label={t('self.blocked.title')}>
            <table className="erp-table erp-table-stack" aria-label={t('self.blocked.title')}>
              <thead><tr><th scope="col">{t('self.blocked.file')}</th><th scope="col">{t('self.blocked.kind')}</th><th scope="col">{t('self.blocked.sent')}</th><th scope="col">{t('self.blocked.found')}</th><th scope="col">{t('self.blocked.by')}</th></tr></thead>
              <tbody>{files.map((x) => (
                <tr key={x.fileId}>
                  <th scope="row">{x.fileName === null ? <span className="erp-muted">{t('self.blocked.noName')}</span> : <bdi>{x.fileName}</bdi>}</th>
                  <td>{kind(x.ownerType)}</td><td>{when(x.sentAt)}</td><td>{x.foundAt === null ? '–' : when(x.foundAt)}</td>
                  <td>{x.mine ? t('self.blocked.mine') : x.sentBy === null ? '–' : <bdi>{x.sentBy}</bdi>}</td>
                </tr>))}</tbody>
            </table>
          </ScrollRegion>
          {files.some((x) => x.fileName === null) && <p className="erp-small erp-muted">{t('self.blocked.noName.help')}</p>}
          {more && <p className="erp-small erp-muted">{t('self.blocked.more')}</p>}
        </div>))}</Loaded>
    </div>
  );
}
