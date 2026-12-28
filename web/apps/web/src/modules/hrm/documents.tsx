// HR's document vault screen (slice S1.24a; FR-HRM-DOC-01 to DOC-03, GHR-02): every employee's papers in the caller's scope with filters (status, type, overdue requests, papers about to expire),
// opening the file (each open is in the access log), verifying or rejecting a handed-in paper with a reason, removing an entry, asking employees for papers and managing the document types.
// What a person sees of a paper is decided by the server (data scope, the type's field class); a paper that is hidden from them is simply not in the list.
import { lazy, Suspense, useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, CheckboxField, EmptyState, ErrorPanel, PageHeader, ScrollRegion, SelectField, Skeleton, StatusChip, Tabs, useToast, type Status } from '@erp/ui';
import { formatDate, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { vaultApi, vaultFilesApi, type DocumentTypeRow, type VaultEntry } from '../../api/vault';
import { useShell } from '../../shell/context';
import { RejectDialog, RequestDialog, TypeDialog, typeName, useRefusal, VAULT_KEY } from './documents-forms';
import './documents-messages';

const FileVersions = lazy(() => import('./proof-files-versions')); // S1.99

const STATUSES = ['requested', 'submitted', 'verified', 'rejected', 'expired'] as const;
const TONE: Record<string, Status> = { requested: 'pending', submitted: 'on_hold', verified: 'approved', rejected: 'rejected', expired: 'blocked' };

/** Opens a paper's file in a new tab through the signed-in client (no token in an address). */
export async function openFile(fileId: string): Promise<void> {
  const url = URL.createObjectURL(await vaultFilesApi.content(fileId));
  window.open(url, '_blank', 'noopener');
  window.setTimeout(() => URL.revokeObjectURL(url), 60_000);
}

export default function DocumentsScreen() {
  const { t } = useText();
  const { can } = useShell();
  useDocumentTitle(t('docs.title'));
  const [tab, setTab] = useState('papers');
  if (!can('hrm.employee_documents.read')) return <div className="erp-page"><PageHeader title={t('docs.title')} /><EmptyState title={t('docs.denied')} /></div>;
  const tabs = [
    { id: 'papers', title: t('docs.tab.papers'), content: <Papers /> },
    ...(can('hrm.document_types.manage') ? [{ id: 'types', title: t('docs.tab.types'), content: <Types /> }] : []),
  ];
  return (
    <div className="erp-page">
      <PageHeader title={t('docs.title')} description={t('docs.description')} />
      <Tabs label={t('docs.tab.label')} tabs={tabs} selectedKey={tab} onSelectionChange={setTab} />
    </div>
  );
}

function Papers() {
  const { t } = useText();
  const { can, writable } = useShell();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const toast = useToast();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const [status, setStatus] = useState('all');
  const [type, setType] = useState('all');
  const [overdue, setOverdue] = useState(false);
  const [soon, setSoon] = useState(false);
  const [rejecting, setRejecting] = useState<VaultEntry | null>(null);
  const [asking, setAsking] = useState(false);
  const [versions, setVersions] = useState<VaultEntry | null>(null);
  const types = useQuery({ queryKey: ['hrm', 'vault-types'], queryFn: ({ signal }) => vaultApi.types(signal) });
  const list = useQuery({
    queryKey: [...VAULT_KEY, status, type, overdue, soon],
    queryFn: ({ signal }) => vaultApi.list({ ...(status !== 'all' ? { status } : {}), ...(type !== 'all' ? { documentType: type } : {}), ...(overdue ? { overdue } : {}), ...(soon ? { expiringSoon: soon } : {}) }, signal),
  });
  const verify = useMutation({
    mutationFn: (e: VaultEntry) => vaultApi.verify(e.id, e.rowVersion),
    onSuccess: async () => { toast.success(t('docs.verified')); await queryClient.invalidateQueries({ queryKey: VAULT_KEY }); },
    onError: (e) => toast.error(refusal(e)),
  });
  const remove = useMutation({
    mutationFn: (e: VaultEntry) => vaultApi.remove(e.id),
    onSuccess: async () => { toast.success(t('docs.removed')); await queryClient.invalidateQueries({ queryKey: VAULT_KEY }); },
    onError: (e) => toast.error(refusal(e)),
  });
  const date = (d: string | null) => (d ? <bdi>{formatDate(`${d}T12:00:00Z`, lang, timeZone, numbers)}</bdi> : '');
  const typeOptions = types.data ?? [];
  const items = list.data?.items ?? [];
  return (
    <div className="erp-stack">
      <div className="erp-row erp-wrap">
        {can('hrm.document_requests.create') && <Button variant="primary" isDisabled={!writable || !types.data} onPress={() => setAsking(true)}>{t('docs.act.request')}</Button>}
      </div>
      <SelectField label={t('docs.filter.status')} options={[{ id: 'all', label: t('docs.filter.status.all') }, ...STATUSES.filter((s) => s !== 'expired').map((s) => ({ id: s, label: t(`docs.status.${s}` as MessageKey) }))]} value={status} onChange={setStatus} />
      <SelectField label={t('docs.filter.type')} options={[{ id: 'all', label: t('docs.filter.type.all') }, ...typeOptions.map((x) => ({ id: x.code, label: typeName(x, lang) }))]} value={type} onChange={setType} />
      <CheckboxField label={t('docs.filter.overdue')} isSelected={overdue} onChange={setOverdue} />
      <CheckboxField label={t('docs.filter.expiring')} isSelected={soon} onChange={setSoon} />
      {list.isPending && <Skeleton />}
      {list.isError && <ErrorPanel title={t('docs.loadError')} message={refusal(list.error)} />}
      {list.data && (items.length === 0 ? <EmptyState title={t('docs.empty')}>{t('docs.empty.body')}</EmptyState> : (
        <ScrollRegion label={t('docs.title')}>
          <table className="erp-table erp-pos-table">
            <thead><tr>
              <th scope="col">{t('docs.col.employee')}</th><th scope="col">{t('docs.col.type')}</th><th scope="col">{t('docs.col.status')}</th>
              <th scope="col">{t('docs.col.due')}</th><th scope="col">{t('docs.col.expiry')}</th><th scope="col">{t('docs.col.actions')}</th>
            </tr></thead>
            <tbody>{items.map((e) => (
              <tr key={e.id}>
                <td><bdi>{e.employeeNo}</bdi>{e.employeeName ? <> <bdi>{e.employeeName}</bdi></> : null}</td>
                <td>{typeName({ label: e.typeLabel, code: e.documentType }, lang)}{e.title ? <> · <bdi>{e.title}</bdi></> : null}</td>
                <td><StatusChip status={TONE[e.status] ?? 'inactive'} label={t(`docs.status.${e.status}` as MessageKey)} />{e.overdue ? <> <StatusChip status="blocked" label={t('docs.overdue')} /></> : null}
                  {e.rejectedReason ? <div className="erp-muted">{e.rejectedReason}</div> : null}</td>
                <td>{date(e.requestedDueDate)}</td>
                <td>{date(e.expiryDate)}{e.expiresInDays !== null && e.expiresInDays >= 0 && e.expiresInDays <= 60 ? <> · {t('docs.expiresIn', { days: e.expiresInDays })}</> : null}</td>
                <td className="erp-row erp-wrap">
                  {e.fileId && <Button variant="quiet" onPress={() => { void openFile(e.fileId as string).catch((x: unknown) => toast.error(refusal(x))); }}>{t('docs.act.files')}</Button>}
                  {e.fileId && <Button variant="quiet" aria-label={t('docs.act.versions.of', { type: typeName({ label: e.typeLabel, code: e.documentType }, lang), number: e.employeeNo })} onPress={() => setVersions(e)}>{t('docs.act.versions')}</Button>}
                  {e.status === 'submitted' && can('hrm.employee_documents.verify') && <>
                    <Button variant="quiet" isDisabled={!writable || verify.isPending} onPress={() => verify.mutate(e)}>{t('docs.act.verify')}</Button>
                    <Button variant="quiet" isDisabled={!writable} onPress={() => setRejecting(e)}>{t('docs.act.reject')}</Button>
                  </>}
                  {can('hrm.employee_documents.delete') && <Button variant="quiet" isDisabled={!writable || remove.isPending} onPress={() => remove.mutate(e)}>{t('docs.act.remove')}</Button>}
                </td>
              </tr>))}</tbody>
          </table>
        </ScrollRegion>
      ))}
      {versions?.fileId && <VersionsOf entry={versions} lang={lang} onClose={() => setVersions(null)} />}
      {rejecting && <RejectDialog entry={rejecting} onOpenChange={(open) => { if (!open) setRejecting(null); }} />}
      {asking && types.data && <RequestDialog types={types.data} onOpenChange={(open) => { if (!open) setAsking(false); }} />}
    </div>
  );
}

/** The versions of a paper's file (S1.99, R-3048); an earlier one is brought back only while the paper still takes a file, and the paper is then handed in again. */
export function VersionsOf({ entry, lang, onClose }: { entry: VaultEntry; lang: string; onClose: () => void }) {
  const { t } = useText();
  const { can, writable } = useShell();
  return (
    <Suspense fallback={null}>
      <FileVersions fileId={entry.fileId ?? ''} title={typeName({ label: entry.typeLabel, code: entry.documentType }, lang)} handedIn={entry.fileId} note={t('docs.versions.handIn')} touched={VAULT_KEY} onClose={onClose}
        mayReplace={writable && can('hrm.employee_documents.update') && (entry.status === 'requested' || entry.status === 'rejected')} />
    </Suspense>
  );
}

function Types() {
  const { t } = useText();
  const { writable } = useShell();
  const { locale } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const refusal = useRefusal();
  const [editing, setEditing] = useState<DocumentTypeRow | 'new' | null>(null);
  const types = useQuery({ queryKey: ['hrm', 'vault-types'], queryFn: ({ signal }) => vaultApi.types(signal) });
  return (
    <div className="erp-stack">
      <div className="erp-row erp-wrap"><Button variant="primary" isDisabled={!writable} onPress={() => setEditing('new')}>{t('docs.act.addType')}</Button></div>
      {types.isPending && <Skeleton />}
      {types.isError && <ErrorPanel title={t('docs.loadError')} message={refusal(types.error)} />}
      {types.data && (
        <ScrollRegion label={t('docs.types.title')}>
          <table className="erp-table erp-pos-table">
            <thead><tr>
              <th scope="col">{t('docs.types.col.label')}</th><th scope="col">{t('docs.types.col.category')}</th><th scope="col">{t('docs.types.col.expires')}</th>
              <th scope="col">{t('docs.types.col.days')}</th><th scope="col">{t('docs.types.col.class')}</th><th scope="col">{t('docs.types.col.active')}</th><th scope="col">{t('docs.col.actions')}</th>
            </tr></thead>
            <tbody>{types.data.map((x) => (
              <tr key={x.code}>
                <td>{typeName(x, lang)} <bdi className="erp-muted">{x.code}</bdi></td>
                <td>{t(`docs.category.${x.category}` as MessageKey)}</td>
                <td>{x.expires ? t('docs.types.yes') : t('docs.types.no')}</td>
                <td>{x.reminderDays ? <bdi>{x.reminderDays.join(', ')}</bdi> : t('docs.types.defaultDays')}</td>
                <td>{t(`docs.class.${x.fieldClass}` as MessageKey)}{x.hrOnly ? <> · {t('docs.types.hrOnly')}</> : null}</td>
                <td>{x.isActive ? t('docs.types.yes') : t('docs.types.no')}</td>
                <td><Button variant="quiet" isDisabled={!writable} onPress={() => setEditing(x)}>{t('docs.act.edit')}</Button></td>
              </tr>))}</tbody>
          </table>
        </ScrollRegion>
      )}
      {editing && <TypeDialog key={editing === 'new' ? 'new' : editing.code} row={editing === 'new' ? null : editing} onOpenChange={(open) => { if (!open) setEditing(null); }} />}
      <Banner tone="info" title={t('docs.types.title')}>{t('docs.type.days.help')}</Banner>
    </div>
  );
}
