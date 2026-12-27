// Keeping of files (slice S1.97 item 4; FR-KRN-DOC-04): the files whose time is over and that a person decides about, the files somebody put under legal hold, and the rules how long files of a type are kept.
// A rule that destroys files is confirmed with a tick, because the nightly run then destroys every such file past its time for good (R-2948). The page proposes no period; a legal minimum comes with a pack.
import { useState } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { EngineProvider, ListPage, useDocumentTitle, useLabel, type Row, type TableMetadata } from '@erp/engine';
import ruleMeta from '@erp/generated/metadata/doc.retention_rules.json';
import { retentionRules } from '@erp/generated/api/doc';
import { Banner, Button, CheckboxField, EmptyState, PageHeader, SelectField, Tabs, TextAreaField, TextField, useToast } from '@erp/ui';
import { useText } from '@erp/i18n';
import { sendText } from '../../api/client';
import { companyApi, type DueFile, type HeldFile, type RetentionRule } from '../../api/company';
import { useShell } from '../../shell/context';
import { SaveDialog, Table } from '../organization/company-parts';
import { Loaded, useFormats, useProblemText } from './ops-parts';

const KEY = ['doc', 'keeping'];
const engine = { send: sendText };
const ACTIONS = ['review', 'archive', 'delete'] as const;

export default function FilesScreen() {
  const { t } = useText();
  const { can } = useShell();
  useDocumentTitle(t('co.file.title'));
  const tabs = [
    ...(can('doc.files.retention_review') ? [{ id: 'due', title: t('co.file.tab.due'), content: <Due /> }] : []),
    ...(can('doc.files.legal_hold') ? [{ id: 'held', title: t('co.file.tab.held'), content: <Held /> }] : []),
    ...(can('doc.retention_rules.read') ? [{ id: 'rules', title: t('co.file.tab.rules'), content: <Rules /> }] : []),
  ];
  return (
    <div className="erp-page erp-stack">
      <PageHeader title={t('co.file.title')} description={t('co.file.description')} />
      {tabs.length === 0 ? <EmptyState title={t('co.denied')} /> : <Tabs label={t('co.file.title')} tabs={tabs} />}
    </div>
  );
}

/** What kind of record a file belongs to, in words; a kind without a label is shown by its name. */
function useOwner() {
  const label = useLabel();
  return (type: string) => { const text = label(`entities.${type}.one`); return text === `entities.${type}.one` ? type : text; };
}

/** Opens the file for whoever may read its record; the server refuses everybody else, in its words. */
function OpenFile({ file }: { file: DueFile | HeldFile }) {
  const { t } = useText();
  const toast = useToast();
  const words = useProblemText();
  const [busy, setBusy] = useState(false);
  const open = async () => {
    setBusy(true);
    try {
      const url = URL.createObjectURL(await companyApi.content(file.fileId));
      const link = document.createElement('a');
      link.href = url;
      link.download = file.fileName;
      link.click();
      window.setTimeout(() => URL.revokeObjectURL(url), 60_000);
    } catch (error) { toast.error(words(error, { 'errors.document.not_found': t('co.file.notYours') })); } finally { setBusy(false); }
  };
  return <Button variant="secondary" isPending={busy} aria-label={t('co.file.open.aria', { file: file.fileName })} onPress={() => { void open(); }}>{t('co.file.open')}</Button>;
}

function Due() {
  const { t } = useText();
  const { can, writable } = useShell();
  const f = useFormats();
  const owner = useOwner();
  const [holding, setHolding] = useState<DueFile | null>(null);
  const query = useQuery({ queryKey: [...KEY, 'due'], queryFn: ({ signal }) => companyApi.due(signal), refetchOnMount: 'always' });
  return (
    <div className="erp-stack">
      <p className="erp-muted">{t('co.file.due.help')}</p>
      <Loaded query={query}>{(rows) => (rows.length === 0 ? <EmptyState title={t('co.file.due.none')} /> : (
        <Table label={t('co.file.tab.due')} heads={[t('co.file.name'), t('co.file.type'), t('co.file.owner'), t('co.file.dueOn'), t('co.actions')]}>
          {[...rows].sort((a, b) => a.dueOn.localeCompare(b.dueOn)).map((x) => (
            <tr key={x.fileId}>
              <th scope="row"><bdi>{x.fileName}</bdi></th><td><bdi className="erp-code">{x.documentType}</bdi></td><td>{owner(x.ownerType)}</td><td>{f.day(x.dueOn)}</td>
              <td><div className="erp-row erp-wrap"><OpenFile file={x} />{writable && can('doc.files.legal_hold') && <Button variant="secondary" aria-label={t('co.file.hold.aria', { file: x.fileName })} onPress={() => setHolding(x)}>{t('co.file.hold')}</Button>}</div></td>
            </tr>
          ))}
        </Table>
      ))}</Loaded>
      {holding && <HoldDialog file={holding} onClose={() => setHolding(null)} />}
    </div>
  );
}

function HoldDialog({ file, onClose }: { file: DueFile; onClose: () => void }) {
  const { t } = useText();
  const [reason, setReason] = useState('');
  const [tried, setTried] = useState(false);
  return (
    <SaveDialog title={t('co.file.hold.aria', { file: file.fileName })} action={t('co.file.hold')} done={t('co.file.hold.done')} reload={KEY} onClose={onClose}
      ready={() => { setTried(true); return reason.trim() !== ''; }} send={() => companyApi.hold(file.fileId, true, reason.trim())}>
      <p>{t('co.file.hold.help')}</p>
      <TextAreaField label={t('co.file.reason')} isRequired value={reason} onChange={setReason} maxLength={1000} error={tried && reason.trim() === '' ? t('co.need') : null} />
    </SaveDialog>
  );
}

function Held() {
  const { t } = useText();
  const { writable } = useShell();
  const owner = useOwner();
  const [releasing, setReleasing] = useState<HeldFile | null>(null);
  const query = useQuery({ queryKey: [...KEY, 'held'], queryFn: ({ signal }) => companyApi.held(signal), refetchOnMount: 'always' });
  return (
    <div className="erp-stack">
      <p className="erp-muted">{t('co.file.held.help')}</p>
      <Loaded query={query}>{(rows) => (rows.length === 0 ? <EmptyState title={t('co.file.held.none')} /> : (
        <Table label={t('co.file.tab.held')} heads={[t('co.file.name'), t('co.file.owner'), t('co.file.reason'), t('co.actions')]}>
          {rows.map((x) => (
            <tr key={x.fileId}>
              <th scope="row"><bdi>{x.fileName}</bdi></th><td>{owner(x.ownerType)}</td><td dir="auto">{x.reason}</td>
              <td><div className="erp-row erp-wrap"><OpenFile file={x} />{writable && <Button variant="secondary" aria-label={t('co.file.release.aria', { file: x.fileName })} onPress={() => setReleasing(x)}>{t('co.file.release')}</Button>}</div></td>
            </tr>
          ))}
        </Table>
      ))}</Loaded>
      {releasing && (
        <SaveDialog title={t('co.file.release.aria', { file: releasing.fileName })} action={t('co.file.release')} danger done={t('co.file.release.done')} reload={KEY} onClose={() => setReleasing(null)} ready={() => true} send={() => companyApi.hold(releasing.fileId, false, null)}>
          <p>{t('co.file.release.help')}</p>
        </SaveDialog>
      )}
    </div>
  );
}

function Rules() {
  const { t } = useText();
  const { can, writable } = useShell();
  const queryClient = useQueryClient();
  const [open, setOpen] = useState<RetentionRule | 'new' | null>(null);
  const [version, setVersion] = useState(0);
  const change = writable && can('doc.retention_rules.update');
  return (
    <div className="erp-stack">
      <p className="erp-muted">{t('co.rule.help')}</p>
      <EngineProvider api={engine}>
        <ListPage key={version} metadata={ruleMeta as TableMetadata} columns={['documentType', 'keepMonths', 'actionAfter', 'legalMinimumMonths']} canCreate={writable && can('doc.retention_rules.create')} canShare={can('cfg.saved_views.share')} canExport={can('itg.exports.run')}
          onCreate={() => setOpen('new')} onOpen={(row: Row) => { if (change) setOpen(row as unknown as RetentionRule); }} rowLabel={(row) => String(row.documentType)} />
      </EngineProvider>
      {open && <RuleDialog rule={open === 'new' ? null : open} onClose={() => { setOpen(null); setVersion(version + 1); void queryClient.invalidateQueries({ queryKey: ['engine', 'doc.retention_rules'] }); }} />}
    </div>
  );
}

function RuleDialog({ rule, onClose }: { rule: RetentionRule | null; onClose: () => void }) {
  const { t } = useText();
  const [type, setType] = useState(rule?.documentType ?? '');
  const [months, setMonths] = useState(rule ? String(rule.keepMonths) : '');
  const [action, setAction] = useState<string | null>(rule?.actionAfter ?? null);
  const [sure, setSure] = useState(false);
  const [tried, setTried] = useState(false);
  const whole = /^\d{1,4}$/.test(months.trim());
  const destroys = action === 'delete';
  const minimum = rule?.legalMinimumMonths ?? null;
  const body = () => ({ documentType: type.trim(), keepMonths: Number(months), actionAfter: action as RetentionRule['actionAfter'], legalMinimumMonths: minimum });
  return (
    <SaveDialog title={rule ? t('co.rule.change.aria', { type: rule.documentType }) : t('co.rule.new')} action={t(destroys ? 'co.rule.saveDestroy' : 'co.save')} danger={destroys} done={t('co.saved')} reload={KEY} onClose={onClose}
      ready={() => { setTried(true); return type.trim() !== '' && whole && action !== null && (!destroys || sure); }}
      send={() => (rule ? retentionRules.update(rule.id, { ...body(), rowVersion: rule.rowVersion }) : retentionRules.create(body()))}>
      <TextField label={t('co.file.type')} help={t('co.rule.type.help')} isCode isRequired isReadOnly={!!rule} maxLength={40} value={type} onChange={(v) => { setType(v); setSure(false); }} error={tried && type.trim() === '' ? t('co.need') : null} />
      <TextField label={t('co.rule.months')} isRequired inputMode="numeric" maxLength={4} value={months} onChange={(v) => { setMonths(v); setSure(false); }} error={tried && !whole ? t('co.rule.months.need') : null} />
      {minimum !== null && <p className="erp-muted">{t('co.rule.minimum', { months: minimum })}</p>}
      <SelectField label={t('co.rule.after')} isRequired options={ACTIONS.map((a) => ({ id: a, label: t(`co.rule.after.${a}`) }))} value={action} onChange={(a) => { setAction(a); setSure(false); }} error={tried && action === null ? t('co.need') : null} />
      {destroys && (
        <Banner tone="danger" title={t('co.rule.destroy')}>
          <p>{t('co.rule.destroy.body')}</p>
          <CheckboxField label={t('co.rule.destroy.sure', { type: type.trim() || '…', months: whole ? Number(months) : 0 })} isSelected={sure} onChange={setSure} />
          {tried && !sure && <p>{t('co.rule.destroy.need')}</p>}
        </Banner>
      )}
    </SaveDialog>
  );
}
