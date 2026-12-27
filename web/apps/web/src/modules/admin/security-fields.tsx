// Fields administrators mark as sensitive (slice S1.98; FR-ADM-SEC-05): a mark hides a field from roles that may not see its kind, writes every look at it to the access log and asks for approval of exports. Marking
// counts at once; ending a mark opens the field again, so a second person has to agree (S1.74a1, R-1266). What may be marked, and how, is the server's decision.
import { useCallback, useState } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, ComboBoxField, Dialog, EmptyState, PageHeader, SelectField, Skeleton, StatusChip, TextAreaField, TextField, useToast, type Option } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { FIELD_CLASSES, securityApi, type FieldMark } from '../../api/security';
import { useShell } from '../../shell/context';
import { Loaded, useFormats, useProblemText } from './ops-parts';
import { TABLES, useChangeProblem, useFieldsOf, useNames, useUserNames } from './security-parts';
import { ReasonDialog } from './users-parts';

const KEY = ['cfg', 'field-classifications'];

function useClassName() {
  const { t } = useText();
  return (c: string | null) => (c === null ? t('sec.class.none') : (FIELD_CLASSES as readonly string[]).includes(c) ? t(`sec.class.${c}` as MessageKey) : c);
}

export default function SensitiveFieldsScreen() {
  const { t } = useText();
  const { can, writable } = useShell();
  const toast = useToast();
  const client = useQueryClient();
  const names = useNames();
  useDocumentTitle(t('sec.fields.title'));
  const allowed = can('cfg.field_classifications.read');
  const manage = writable && can('cfg.field_classifications.manage');
  const [adding, setAdding] = useState(false);
  const problem = useChangeProblem();
  const [ending, setEnding] = useState<FieldMark | null>(null);
  const marks = useQuery({ queryKey: KEY, queryFn: ({ signal }) => securityApi.marks(signal), refetchOnMount: 'always', enabled: allowed });
  const reload = () => client.invalidateQueries({ queryKey: KEY });
  return (
    <div className="erp-page">
      <PageHeader title={t('sec.fields.title')} description={t('sec.fields.description')} actions={manage && marks.isSuccess ? <Button variant="primary" onPress={() => setAdding(true)}>{t('sec.fields.add')}</Button> : undefined} />
      {!allowed ? <Banner tone="danger">{t('ops.denied')}</Banner> : (
        <Loaded query={marks} denied={t('sec.allCompanies')}>{(items) => items.length === 0 ? <EmptyState title={t('sec.fields.none')}>{t('sec.fields.none.body')}</EmptyState> : <Marks items={items} end={manage ? setEnding : null} />}</Loaded>
      )}
      {adding && <MarkDialog onClose={() => setAdding(false)} done={reload} />}
      {ending && (
        <ReasonDialog isOpen title={t('sec.fields.end.title', { field: names.field(ending.resource, ending.fieldKey) })} effect={t('sec.fields.end.effect')} confirmLabel={t('sec.fields.end.confirm')} onClose={() => setEnding(null)} problem={problem}
          onConfirm={async (reason) => { try { await securityApi.endMark(ending.id, reason); } finally { await reload(); } toast.info(t('sec.fields.end.done')); }} />
      )}
    </div>
  );
}

function Marks({ items, end }: { items: FieldMark[]; end: ((m: FieldMark) => void) | null }) {
  const { t } = useText();
  const f = useFormats();
  const names = useNames();
  const kind = useClassName();
  const nameOfUser = useUserNames(items.map((m) => m.createdBy));
  return (
    <table className="erp-table erp-table-stack" aria-label={t('sec.fields.title')}>
      <thead><tr>
        <th scope="col">{t('sec.fields.field')}</th><th scope="col">{t('sec.fields.list')}</th><th scope="col">{t('sec.fields.product')}</th><th scope="col">{t('sec.fields.given')}</th><th scope="col">{t('sec.fields.reason')}</th><th scope="col">{t('sec.fields.state')}</th>
        {end && <th scope="col"><span className="erp-visually-hidden">{t('sec.actions')}</span></th>}
      </tr></thead>
      <tbody>
        {items.map((m) => (
          <tr key={m.id}>
            <th scope="row"><bdi>{names.field(m.resource, m.fieldKey)}</bdi></th>
            <td><bdi>{names.table(m.resource)}</bdi></td>
            <td>{kind(m.designClass)}</td>
            <td>{kind(m.fieldClass)}</td>
            <td><bdi>{m.reason}</bdi><div className="erp-small erp-muted">{f.when(m.createdAt)}{nameOfUser(m.createdBy) && <>, <bdi>{nameOfUser(m.createdBy)}</bdi></>}</div></td>
            <td>
              <StatusChip status={m.endedAt ? 'inactive' : m.pendingEndRequestId ? 'pending' : 'active'} label={t(m.endedAt ? 'sec.fields.state.ended' : m.pendingEndRequestId ? 'sec.fields.state.ending' : 'sec.fields.state.active')} />
              {m.endedAt && <div className="erp-small">{f.when(m.endedAt)}</div>}
            </td>
            {end && <td>{!m.endedAt && !m.pendingEndRequestId && <Button variant="quiet" aria-label={`${t('sec.end')}: ${names.field(m.resource, m.fieldKey)}`} onPress={() => end(m)}>{t('sec.end')}</Button>}</td>}
          </tr>
        ))}
      </tbody>
    </table>
  );
}

function MarkDialog({ onClose, done }: { onClose: () => void; done: () => Promise<unknown> }) {
  const { t } = useText();
  const toast = useToast();
  const refusal = useProblemText();
  const changeProblem = useChangeProblem();
  const names = useNames();
  const kind = useClassName();
  const [table, setTable] = useState<Option | null>(null);
  const [field, setField] = useState<string | null>(null);
  const [given, setGiven] = useState<string | null>(null);
  const [reason, setReason] = useState('');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const { can } = useShell();
  // The list of fields comes from the field security of the roles; who may not read that names the field by its code.
  const mayList = can('iam.roles.read') && can('iam.access.preview');
  const fields = useFieldsOf(mayList ? table?.id ?? null : null);
  const nameOfTable = names.table;
  const search = useCallback(async (text: string): Promise<Option[]> => {
    const words = text.trim().toLowerCase().split(/\s+/).filter(Boolean);
    return TABLES.map((id) => ({ id, label: nameOfTable(id), detail: id })).filter((o) => words.every((w) => `${o.label} ${o.id}`.toLowerCase().includes(w))).slice(0, 40);
  }, []); // eslint-disable-line react-hooks/exhaustive-deps -- the catalogue does not change while the dialog is open
  const save = async () => {
    if (!table || !field || !given) return;
    setBusy(true);
    setError(null);
    try {
      await securityApi.mark({ resource: table.id, fieldKey: field, fieldClass: given, reason: reason.trim() });
      await done();
      toast.success(t('sec.fields.add.done', { field: names.field(table.id, field) }));
      onClose();
    } catch (e) { setError(changeProblem(e)); void done(); } finally { setBusy(false); }
  };
  return (
    <Dialog title={t('sec.fields.add')} isOpen onOpenChange={(open) => { if (!open && !busy) onClose(); }}
      actions={() => (
        <>
          <Button variant="secondary" isDisabled={busy} onPress={onClose}>{t('common.cancel')}</Button>
          <Button variant="primary" isPending={busy} isDisabled={!table || !field || !given || !reason.trim()} onPress={() => { void save(); }}>{t('sec.fields.add.confirm')}</Button>
        </>
      )}>
      <div className="erp-stack">
        <p>{t('sec.fields.add.effect')}</p>
        <ComboBoxField label={t('sec.fields.list')} help={table ? t('sec.chosen', { name: table.label }) : t('sec.fields.list.help')} value={table} onChange={(o) => { setTable(o); setField(null); }} search={search} isRequired />
        {table && !mayList && <TextField label={t('sec.fields.field')} help={t('sec.fields.code')} value={field ?? ''} onChange={(v) => setField(v.trim() || null)} isCode isRequired />}
        {table && mayList && fields.isPending && <Skeleton lines={1} />}
        {table && fields.isError && <Banner tone="danger">{refusal(fields.error)} <Button variant="quiet" onPress={fields.refetch}>{t('common.retry')}</Button></Banner>}
        {fields.data && <SelectField label={t('sec.fields.field')} value={field} onChange={setField} isRequired options={fields.data.map((x) => ({ id: x.field, label: `${names.field(table?.id ?? '', x.field)}${x.fieldClass ? ` (${kind(x.fieldClass)})` : ''}` }))} />}
        <SelectField label={t('sec.fields.kind')} help={t('sec.fields.kind.help')} value={given} onChange={setGiven} isRequired options={FIELD_CLASSES.map((c) => ({ id: c, label: `${kind(c)}: ${t(`sec.class.${c}.body` as MessageKey)}` }))} />
        <TextAreaField label={t('sec.fields.reason')} value={reason} onChange={setReason} maxLength={500} isRequired />
        {error && <Banner tone="danger">{error}</Banner>}
      </div>
    </Dialog>
  );
}
