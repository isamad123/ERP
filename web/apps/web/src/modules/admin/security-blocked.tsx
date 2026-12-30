// Files the virus scan stopped (G26, B115; FR-KRN-DOC-03, FR-ADM-OPS-05; R-3923, R-3924): the reader's own, and for whoever answers for the keeping of files those of their companies. The server leaves out what the reader may
// not know: the name of a file is that of its record, so it is shown only to whoever may read the record, and nothing about the kind when the matter is confidential. There is nothing to press: a blocked file is never opened again.
import { useQuery } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Button, EmptyState, PageHeader, ScrollRegion } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { securityApi } from '../../api/security';
import './exports-admin-messages';
import { Loaded, useFormats } from './ops-parts';
import { IN_MEMORY } from './security-parts';

export default function BlockedFilesScreen() {
  const { t, has } = useText();
  const f = useFormats();
  useDocumentTitle(t('sec.blocked.title'));
  const query = useQuery({ queryKey: ['doc', 'blocked'], queryFn: ({ signal }) => securityApi.blocked(signal), ...IN_MEMORY });
  const kind = (owner: string | null) => { const key = `port.kind.${owner}`; return owner !== null && has(key) ? t(key as MessageKey) : t('sec.blocked.noKind'); };
  return (
    <div className="erp-page">
      <PageHeader title={t('sec.blocked.title')} description={t('sec.blocked.description')} actions={<Button variant="secondary" onPress={() => { void query.refetch(); }}>{t('ops.refresh')}</Button>} />
      <Loaded query={query}>{({ files, more }) => (files.length === 0 ? <EmptyState title={t('sec.blocked.none')}>{t('sec.blocked.none.body')}</EmptyState> : (
        <div className="erp-stack">
          <ScrollRegion label={t('sec.blocked.title')}>
            <table className="erp-table erp-table-stack" aria-label={t('sec.blocked.title')}>
              <thead><tr><th scope="col">{t('sec.blocked.file')}</th><th scope="col">{t('sec.blocked.kind')}</th><th scope="col">{t('sec.blocked.sent')}</th><th scope="col">{t('sec.blocked.found')}</th><th scope="col">{t('sec.blocked.by')}</th></tr></thead>
              <tbody>{files.map((x) => (
                <tr key={x.fileId}>
                  <th scope="row">{x.fileName === null ? <span className="erp-muted">{t('sec.blocked.noName')}</span> : <bdi>{x.fileName}</bdi>}</th>
                  <td>{kind(x.ownerType)}</td><td>{f.when(x.sentAt)}</td><td>{f.when(x.foundAt)}</td>
                  <td>{x.mine ? t('sec.blocked.mine') : x.sentBy === null ? '–' : <bdi>{x.sentBy}</bdi>}</td>
                </tr>))}</tbody>
            </table>
          </ScrollRegion>
          {files.some((x) => x.fileName === null) && <p className="erp-small erp-muted">{t('sec.blocked.noName.help')}</p>}
          {more && <p className="erp-small erp-muted">{t('sec.blocked.more')}</p>}
        </div>))}</Loaded>
    </div>
  );
}
