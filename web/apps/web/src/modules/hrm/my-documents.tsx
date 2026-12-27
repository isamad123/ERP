// "My documents" (slice S1.24a Build items 2 and 3, ruling Q5; FR-HRM-DOC-01, DOC-02): the employee's own papers, the papers HR asked for with their due dates and notes, and a form to add a paper
// themselves. A paper is handed in in two steps the person does as one: the file is attached (as a personal document, so every view is recorded, scanned before it is used) and the entry is
// handed in with its dates. A rejected paper shows HR's reason and takes a new file as the next version. S1.26 places this page in the self-service home.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { parseDate, type CalendarDate } from '@internationalized/date';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, DateField, Dialog, EmptyState, ErrorPanel, PageHeader, SelectField, Skeleton, StatusChip, TextField, useToast, type Status } from '@erp/ui';
import { formatDate, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem, CANCELLED, unclear } from '../../api/client';
import { VAULT_ACCEPT, vaultApi, vaultFilesApi, type DocumentTypeRow, type VaultEntry } from '../../api/vault';
import { useShell } from '../../shell/context';
import { typeName, useRefusal, VAULT_KEY } from './documents-forms';
import { openFile, VersionsOf } from './documents';
import './documents-messages';

const TONE: Record<string, Status> = { requested: 'pending', submitted: 'on_hold', verified: 'approved', rejected: 'rejected', expired: 'blocked' };
const MINE = [...VAULT_KEY, 'mine'] as const;

export default function MyDocumentsScreen() {
  const { t } = useText();
  const { can, writable } = useShell();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const toast = useToast();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  useDocumentTitle(t('docs.my.title'));
  const [handing, setHanding] = useState<VaultEntry | null>(null);
  const [adding, setAdding] = useState(false);
  const [versions, setVersions] = useState<VaultEntry | null>(null);
  const types = useQuery({ queryKey: ['hrm', 'vault-types'], queryFn: ({ signal }) => vaultApi.types(signal) });
  const list = useQuery({ queryKey: MINE, queryFn: ({ signal }) => vaultApi.list({ mine: true }, signal) });
  const remove = useMutation({
    mutationFn: (e: VaultEntry) => vaultApi.remove(e.id),
    onSuccess: async () => { toast.success(t('docs.removed')); await queryClient.invalidateQueries({ queryKey: VAULT_KEY }); },
    onError: (e) => toast.error(refusal(e)),
  });
  if (!can('hrm.employee_documents.read')) return <div className="erp-page"><PageHeader title={t('docs.my.title')} /><EmptyState title={t('docs.my.denied')} /></div>;
  const date = (d: string | null) => (d ? formatDate(`${d}T12:00:00Z`, lang, timeZone, numbers) : '');
  const items = list.data?.items ?? [];
  return (
    <div className="erp-page">
      <PageHeader title={t('docs.my.title')} description={t('docs.my.description')}
        actions={can('hrm.employee_documents.create') ? <Button variant="primary" isDisabled={!writable || !types.data} onPress={() => setAdding(true)}>{t('docs.my.add')}</Button> : undefined} />
      <div className="erp-stack">
        {list.isPending && <Skeleton />}
        {list.isError && <ErrorPanel title={t('docs.loadError')} message={refusal(list.error)} />}
        {list.data && items.length === 0 && <EmptyState title={t('docs.my.empty')}>{t('docs.my.empty.body')}</EmptyState>}
        {items.map((e) => (
          <section key={e.id} className="erp-card erp-stack" aria-label={typeName({ label: e.typeLabel, code: e.documentType }, lang)}>
            <div className="erp-row erp-wrap">
              <strong>{typeName({ label: e.typeLabel, code: e.documentType }, lang)}</strong>
              <StatusChip status={TONE[e.status] ?? 'inactive'} label={t(`docs.status.${e.status}` as MessageKey)} />
              {e.overdue && <StatusChip status="blocked" label={t('docs.overdue')} />}
            </div>
            {e.title && <span><bdi>{e.title}</bdi></span>}
            {e.requestedDueDate && <span>{t('docs.my.dueBy', { date: date(e.requestedDueDate) })}</span>}
            {e.requestNote && <span>{t('docs.my.note', { note: e.requestNote })}</span>}
            {e.status === 'rejected' && e.rejectedReason && <Banner tone="danger" title={t('docs.my.reason', { reason: e.rejectedReason })}>{null}</Banner>}
            {e.expiryDate && <span>{t('docs.col.expiry')}: <bdi>{date(e.expiryDate)}</bdi>{e.expiresInDays !== null && e.expiresInDays >= 0 && e.expiresInDays <= 60 ? <> · {t('docs.expiresIn', { days: e.expiresInDays })}</> : null}</span>}
            <div className="erp-row erp-wrap">
              {e.fileId && <Button variant="quiet" onPress={() => { void openFile(e.fileId as string).catch((x: unknown) => toast.error(refusal(x))); }}>{t('docs.act.files')}</Button>}
              {e.fileId && <Button variant="quiet" onPress={() => setVersions(e)}>{t('docs.act.versions')}</Button>}
              {(e.status === 'requested' || e.status === 'rejected') && <Button variant="secondary" isDisabled={!writable} onPress={() => setHanding(e)}>{e.fileId ? t('docs.my.replace') : t('docs.my.handIn')}</Button>}
              {e.status !== 'verified' && !e.requestedDueDate && <Button variant="quiet" isDisabled={!writable || remove.isPending} onPress={() => remove.mutate(e)}>{t('docs.my.remove')}</Button>}
            </div>
          </section>))}
      </div>
      {versions?.fileId && <VersionsOf entry={versions} lang={lang} onClose={() => setVersions(null)} />}
      {handing && <HandInDialog entry={list.data?.items.find((e) => e.id === handing.id) ?? handing} onOpenChange={(open) => { if (!open) setHanding(null); }} />}
      {adding && types.data && <AddDialog types={types.data} onOpenChange={(open) => { if (!open) setAdding(false); }} onCreated={(e) => { setAdding(false); setHanding(e); }} />}
    </div>
  );
}

function AddDialog({ types, onOpenChange, onCreated }: { types: DocumentTypeRow[]; onOpenChange: (open: boolean) => void; onCreated: (entry: VaultEntry) => void }) {
  const { t, server } = useText();
  const { writable } = useShell();
  const { locale } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const toast = useToast();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const [type, setType] = useState('');
  const [title, setTitle] = useState('');
  const [problem, setProblem] = useState<ApiProblem | null>(null);
  const create = useMutation({
    mutationFn: () => vaultApi.create({ documentType: type, ...(title.trim() ? { title: title.trim() } : {}) }),
    onSuccess: async (entry) => { toast.success(t('docs.my.created')); await queryClient.invalidateQueries({ queryKey: VAULT_KEY }); onCreated(entry); },
    onError: (e) => setProblem(e instanceof ApiProblem ? e : null),
  });
  const general = problem && !Object.keys(problem.fieldErrors).length ? refusal(problem) : null;
  const typeError = problem?.fieldErrors.documentType?.[0];
  return (
    <Dialog title={t('docs.my.add')} isOpen onOpenChange={onOpenChange}
      actions={(close) => (<>
        <Button variant="quiet" onPress={close}>{t('docs.dialog.cancel')}</Button>
        <Button variant="primary" isPending={create.isPending} isDisabled={!writable || type === ''} onPress={() => create.mutate()}>{t('docs.my.add')}</Button>
      </>)}>
      {general && <Banner tone="danger" title={general}>{null}</Banner>}
      <SelectField label={t('docs.my.type')} isRequired options={types.filter((x) => x.isActive).map((x) => ({ id: x.code, label: typeName(x, lang) }))} value={type} onChange={setType} error={typeError ? server(typeError) ?? typeError : null} />
      <TextField label={t('docs.my.titleField')} value={title} onChange={setTitle} maxLength={200} />
    </Dialog>
  );
}

/** Attaches the chosen file to the entry (the next version when it has one) and hands it in with its dates. A failure after the file arrived keeps the file: the person sends again. */
function HandInDialog({ entry, onOpenChange }: { entry: VaultEntry; onOpenChange: (open: boolean) => void }) {
  const { t, server } = useText();
  const { writable } = useShell();
  const toast = useToast();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const [file, setFile] = useState<File | null>(null);
  const [issue, setIssue] = useState<CalendarDate | null>(entry.issueDate ? parseDate(entry.issueDate) : null);
  const [expiry, setExpiry] = useState<CalendarDate | null>(entry.expiryDate ? parseDate(entry.expiryDate) : null);
  // The newest version of the file: the one before, one that was brought back (S1.99), or one whose hand-in did not go through. A new file follows it, and one that is not handed in yet can be sent as it is.
  const files = useQuery({ queryKey: [...VAULT_KEY, 'files', entry.id], queryFn: ({ signal }) => vaultFilesApi.list(entry.id, signal), gcTime: 0, retry: false, refetchOnMount: 'always' });
  const [sent, setSent] = useState<string | null>(null);
  const newest = sent ?? files.data?.[0]?.id ?? entry.fileId;
  const waiting = sent === null && files.data?.[0] && files.data[0].id !== entry.fileId ? files.data[0] : null;
  const [uploaded, setUploaded] = useState(false);
  const [problem, setProblem] = useState<unknown>(null);
  const send = useMutation({
    mutationFn: async () => {
      if (!uploaded && file) {
        setSent((await vaultFilesApi.upload(entry.id, file, newest)).id);
        setUploaded(true);
      }

      return vaultApi.submit(entry.id, { rowVersion: entry.rowVersion, ...(issue ? { issueDate: issue.toString() } : {}), ...(expiry ? { expiryDate: expiry.toString() } : {}) });
    },
    onSuccess: async () => { toast.success(t('docs.my.sent')); await queryClient.invalidateQueries({ queryKey: VAULT_KEY }); onOpenChange(false); },
    onError: (e) => { setProblem(e); setSent(null); void files.refetch(); void queryClient.invalidateQueries({ queryKey: MINE }); }, // the file may have arrived although the answer did not, or the paper changed: what was typed stays
  });
  const fields = problem instanceof ApiProblem ? problem.fieldErrors : {};
  const field = (name: string) => { const e = fields[name]?.[0]; return e ? server(e) ?? e : null; };
  const shown = Object.keys(fields).length > 0 && Object.keys(fields).every((name) => ['file', 'issueDate', 'expiryDate'].includes(name)); // said at the field itself
  const general = !problem || shown ? null : problem instanceof ApiProblem && problem.key === CANCELLED ? t(CANCELLED) : unclear(problem) ? t('docs.my.unsure') : refusal(problem);
  return (
    <Dialog title={entry.fileId ? t('docs.my.replace') : t('docs.my.handIn')} isOpen onOpenChange={(open) => { if (open || !send.isPending) onOpenChange(open); }}
      actions={(close) => (<>
        <Button variant="quiet" isDisabled={send.isPending} onPress={close}>{t('docs.dialog.cancel')}</Button>
        <Button variant="primary" isPending={send.isPending} isDisabled={!writable || files.isPending || (!file && !uploaded && !waiting)} onPress={() => send.mutate()}>{t('docs.my.send')}</Button>
      </>)}>
      {general && <Banner tone="danger" title={general}>{null}</Banner>}
      <div className="erp-field">
        <label className="erp-label" htmlFor={`file-${entry.id}`}>{t('docs.my.file')}</label>
        <input id={`file-${entry.id}`} type="file" accept={VAULT_ACCEPT} aria-describedby={`file-help-${entry.id}`} data-testid="vault-file"
          onChange={(e) => { setFile(e.target.files?.[0] ?? null); setUploaded(false); }} />
        <span id={`file-help-${entry.id}`} className="erp-help">{t('docs.my.file.help')}</span>
        <span className="erp-muted">{file ? <bdi>{file.name}</bdi> : waiting ? t('docs.my.file.waiting', { name: waiting.fileName }) : t('docs.my.file.none')}</span>
        {field('file') && <span className="erp-error" role="alert">{field('file')}</span>}
      </div>
      <DateField label={t('docs.my.issue')} value={issue} onChange={(v) => setIssue(v ? parseDate(v.toString()) : null)} error={field('issueDate')} />
      <DateField label={t('docs.my.expiry')} value={expiry} onChange={(v) => setExpiry(v ? parseDate(v.toString()) : null)} error={field('expiryDate')} />
    </Dialog>
  );
}
