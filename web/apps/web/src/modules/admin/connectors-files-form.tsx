// Setting up or changing one file exchange (S1.74d4; FR-ADM-INT-05). The choices are what the server offers this person: import templates of types they may import, SFTP servers the operator has set up,
// lists they may export and the columns they may see (R-2208).
// Saving takes the exchange over: from then on it runs with the rights of the person who saved it, and the form says so and names the owner until now. An outgoing exchange is saved only when the columns of
// this list for this company have been read, and it says so when the file will hold the rows of all companies (R-2570 to R-2572).
import { useState } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, CheckboxField, Dialog, RadioGroupField, SelectField, Skeleton, TextField, useToast } from '@erp/ui';
import { useLabel } from '@erp/engine';
import { useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { connectorsApi } from '../../api/connectors';
import { fileExchangesApi, type ExchangeContent, type ExportSourceColumn, type ExchangeWrite, type FileExchange, type Frequency } from '../../api/connectors-files';
import { importsApi } from '../../api/imports';
import { nameOf } from '../../api/workflow';
import { companyName, useShell } from '../../shell/context';
import { partText } from './exports-areas';
import { useProblemText } from './ops-parts';

const TIME = /^([01]\d|2[0-3]):[0-5]\d$/;

/** Columns that say how the system keeps a row, not what it is about. */
const KEEPING = ['row_version', 'created_by', 'updated_by', 'is_deleted', 'deleted_at', 'deleted_by'];

/** The list by its name in the product, else by its code. */
export const exchangeList = (label: (key: string) => string, code: string) => (label(`entities.${code}`) === `entities.${code}` ? code : label(`entities.${code}`));

export function FileExchangeForm({ exchange: x, onClose }: { exchange: FileExchange | null; onClose: () => void }) {
  const { t } = useText();
  const label = useLabel();
  const { locale, timeZone } = useLocaleSettings();
  const { me, can, activeCompany } = useShell();
  const toast = useToast();
  const client = useQueryClient();
  const problemText = useProblemText();
  const [v, setV] = useState({
    name: x?.name ?? '', companyId: x?.companyId ?? activeCompany?.id ?? (me.companies.length === 1 ? me.companies[0]?.id : null) ?? '', content: x?.content ?? ('import' as ExchangeContent), templateId: x?.templateId ?? '', filePattern: x?.filePattern ?? '', autoCommit: x?.autoCommit ?? false,
    fileName: x?.fileName ?? '', source: x?.source ?? '', format: x?.format ?? ('csv' as 'csv' | 'xlsx'), columns: x?.definition?.columns ?? ([] as string[]), transport: x?.transport ?? ('folder' as 'folder' | 'sftp'), connectorId: x?.connectorId ?? '', folder: x?.folder ?? '',
    frequency: x?.frequency ?? ('daily' as Frequency), runTime: x?.runTime ?? '', timeZone: x?.timeZone ?? timeZone, weekday: String(x?.weekday ?? 1), monthDay: String(x?.monthDay ?? 1),
  });
  const [failure, setFailure] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [only, setOnly] = useState(x === null || !x.allCompanies); // limited to the company of the exchange
  const set = (change: Partial<typeof v>) => setV((old) => ({ ...old, ...change }));
  const outgoing = v.content === 'export';
  const servers = useQuery({ queryKey: ['itg', 'connectors'], queryFn: connectorsApi.catalogue, enabled: can('itg.connectors.read') });
  const templates = useQuery({ queryKey: ['itg', 'imports', 'templates', 'all'], queryFn: () => importsApi.templates(), enabled: can('itg.imports.manage') });
  const types = useQuery({ queryKey: ['itg', 'imports', 'types'], queryFn: importsApi.types, enabled: can('itg.imports.manage') });
  const sources = useQuery({ queryKey: ['itg', 'exports', 'sources'], queryFn: fileExchangesApi.sources, enabled: outgoing && can('itg.exports.run') });
  const columns = useQuery({ queryKey: ['itg', 'exports', 'sources', v.source, v.companyId], queryFn: () => fileExchangesApi.columns(v.source, v.companyId), enabled: outgoing && v.source !== '' && v.companyId !== '' && can('itg.exports.run') });
  // A list without a name in the product is a report that asks for its own dates; those are sent as scheduled reports. Two lists may have one name ("Templates"), so each stands with its area.
  const listName = (code: string, area: string) => `${label(`entities.${code}`)} (${partText(t, 'area', area)})`;
  const named = (sources.data ?? []).filter((s) => !s.alwaysHeld && label(`entities.${s.code}`) !== `entities.${s.code}`).map((s) => ({ id: s.code, label: listName(s.code, s.area) }));
  const lists = named.map((s) => (named.some((o) => o.id !== s.id && o.label === s.label) ? { ...s, label: `${s.label} ${s.id}` } : s)).sort((a, b) => a.label.localeCompare(b.label, locale));
  const offered = (columns.data ?? []).filter((c) => !KEEPING.includes(c.key));
  const personal = offered.filter((c) => c.personName); // the server leaves them out of the files (R-3902)
  const sent = v.columns.filter((c) => !personal.some((o) => o.field === c));
  // What the exchange already sends and this person is not offered: it is named, so it can be taken out, and never dropped in silence.
  const others = columns.data ? sent.filter((c) => !offered.some((o) => o.field === c && o.fieldClass === null)) : [];
  // The server says which lists can be limited to a company: a column alone does not mean that the list knows the filter.
  const limited = sources.data?.find((s) => s.code === v.source)?.limitedToCompany ?? false;
  const everywhere = outgoing && v.source !== '' && sources.data !== undefined && !(limited && only);
  const unread = v.content === 'import' ? [templates, types].find((q) => q.isError) : undefined;
  const columnName = (c: ExportSourceColumn) => (c.names ? nameOf(c.names, locale) : label(`fields.${v.source}.${c.key}`));
  const mayRun = new Set(types.data?.filter((x2) => x2.canRun).map((x2) => x2.code));
  const sftp = servers.data?.flatMap((g) => g.connectors).find((c) => c.code === 'sftp')?.instances.filter((i) => i.id !== null) ?? [];
  const problem = (): MessageKey | null => (v.name.trim() === '' || v.companyId === '' ? 'fex.need.name' : v.content === 'import' && v.templateId === '' ? 'fex.need.template' : !outgoing && v.filePattern.trim() === '' ? 'fex.need.pattern'
    : v.content === 'exchange_rates' && !v.autoCommit ? 'fex.need.rates' : outgoing && v.source === '' ? 'fex.need.list' : outgoing && !can('itg.exports.run') ? 'fex.list.denied' : outgoing && (!sources.data || !columns.data) ? 'fex.need.read' : outgoing && sent.length === 0 ? 'fex.need.columns' : outgoing && v.fileName.trim() === '' ? 'fex.need.fileName' : v.transport === 'sftp' && v.connectorId === '' ? 'fex.need.server' : !TIME.test(v.runTime) ? 'fex.need.time' : null);
  const save = async () => {
    const missing = problem();
    setFailure(missing ? t(missing) : null);
    if (missing) return;
    const list = x?.definition ?? {};
    // What the form does not show stays as it is; the company is always this exchange's, or the file holds all of them and the form has said so.
    const filter = Object.fromEntries(Object.entries((list.query ?? {}) as Record<string, unknown>).filter(([k]) => k.toLowerCase() !== 'companyid'));
    const query = limited && only ? { ...filter, companyId: v.companyId } : filter;
    const known = offered.map((c) => c.field);
    const chosen = [...sent.filter((c) => !known.includes(c)), ...known.filter((c) => sent.includes(c))];
    const body: ExchangeWrite = {
      name: v.name.trim(), companyId: v.companyId, content: v.content, direction: outgoing ? 'outbound' : 'inbound', transport: v.transport, connectorId: v.transport === 'sftp' ? v.connectorId : null, folder: v.folder.trim(),
      frequency: v.frequency, runTime: v.runTime, timeZone: v.timeZone, weekday: v.frequency === 'weekly' ? Number(v.weekday) : null, monthDay: v.frequency === 'monthly' ? Number(v.monthDay) : null, rowVersion: x?.rowVersion ?? null,
      ...(outgoing ? { fileName: v.fileName.trim(), source: v.source, format: v.format, query, search: list.search ?? null, sort: list.sort ?? null, language: list.language ?? locale, columns: chosen }
        : { filePattern: v.filePattern.trim(), templateId: v.content === 'import' ? v.templateId : null, autoCommit: v.autoCommit }),
    };
    setBusy(true);
    try {
      await fileExchangesApi.save(x?.id ?? null, body);
      await client.invalidateQueries({ queryKey: ['itg', 'file-exchanges'] });
      toast.success(t('fex.saved'));
      onClose();
    } catch (error) { setFailure(problemText(error, { 'errors.data.conflict': t('fex.conflict') })); setBusy(false); }
  };
  const days = Array.from({ length: 28 }, (_, i) => ({ id: String(i + 1), label: String(i + 1) }));
  return (
    <Dialog drawer title={x ? t('fex.change.title', { name: x.name }) : t('fex.new')} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={() => (<><Button variant="secondary" onPress={onClose}>{t('common.cancel')}</Button><Button variant="primary" isPending={busy} onPress={() => { void save(); }}>{t('fex.save')}</Button></>)}>
      <div className="erp-stack">
        <Banner tone="info">{t('fex.takeover')}</Banner>
        {x && x.ownerId !== me.userId && <Banner tone="warning">{t(outgoing ? 'fex.takeover.rows' : 'fex.takeover.from', { name: x.ownerName ?? '–' })}</Banner>}
        <TextField label={t('fex.name')} isRequired maxLength={100} value={v.name} onChange={(name) => set({ name })} />
        {me.companies.length > 1 && <SelectField label={t('fex.company')} isRequired value={v.companyId || null} onChange={(companyId) => set({ companyId })} options={me.companies.map((c) => ({ id: c.id, label: companyName(c, locale) }))} />}
        {x === null
          ? <RadioGroupField label={t('fex.what')} value={v.content} onChange={(c) => set({ content: c as ExchangeContent, autoCommit: false })} options={(['import', 'exchange_rates', 'export'] as const).map((id) => ({ id, label: t(`fex.content.${id}`) }))} />
          : <p>{t(`fex.content.${v.content}`)}{outgoing && <>: <bdi>{exchangeList(label, v.source)}</bdi></>}</p>}
        {v.content === 'import' && !can('itg.imports.manage') && <Banner tone="warning">{t('fex.template.denied')}</Banner>}
        {unread && <Banner tone="danger">{problemText(unread.error)}</Banner>}
        {v.content === 'import' && (
          <SelectField label={t('fex.template')} help={t('fex.template.help')} isRequired value={v.templateId || null} onChange={(templateId) => set({ templateId })}
            options={(templates.data ?? []).filter((x2) => (x2.isActive && mayRun.has(x2.entityType)) || x2.id === v.templateId).map((x2) => ({ id: x2.id, label: `${nameOf(x2.name, locale)} (${x2.code})` }))} />
        )}
        {outgoing && !can('itg.exports.run') && <Banner tone="warning">{t('fex.list.denied')}</Banner>}
        {outgoing && sources.isError && <Banner tone="danger">{problemText(sources.error)}</Banner>}
        {outgoing && columns.isError && <Banner tone="danger">{problemText(columns.error)}</Banner>}
        {outgoing && x === null && sources.isLoading && <Skeleton lines={2} />}
        {outgoing && x === null && sources.data && <SelectField label={t('fex.list')} help={t('fex.list.help')} isRequired value={v.source || null} onChange={(source) => set({ source, columns: [] })} options={lists} />}
        {outgoing && x?.allCompanies && limited && <CheckboxField label={t('fex.list.only')} isSelected={only} onChange={setOnly} />}
        {everywhere && <Banner tone="warning">{t('fex.list.everywhere')}</Banner>}
        {outgoing && columns.isLoading && <Skeleton lines={4} />}
        {outgoing && offered.length > 0 && (
          <fieldset className="erp-fieldset">
            <legend className="erp-label">{t('fex.columns')}</legend>
            {offered.filter((c) => c.fieldClass === null).map((c) => (
              <CheckboxField key={c.field} label={columnName(c)} {...(c.access === 'masked' ? { help: t('fex.column.masked') } : {})} isSelected={v.columns.includes(c.field)}
                onChange={(on) => set({ columns: on ? [...v.columns, c.field] : v.columns.filter((f) => f !== c.field) })} />
            ))}
            {others.map((c) => <CheckboxField key={c} label={c} help={t('fex.column.other')} isSelected onChange={() => set({ columns: v.columns.filter((f) => f !== c) })} />)}
            {personal.length > 0 && <p className="erp-small">{t('fex.columns.names', { names: personal.map(columnName).join(locale === 'ur' ? '، ' : ', ') })}</p>}
            {offered.some((c) => c.fieldClass !== null && !c.personName) && <p className="erp-small erp-muted">{t('fex.columns.sensitive', { names: offered.filter((c) => c.fieldClass !== null && !c.personName).map(columnName).join(locale === 'ur' ? '، ' : ', ') })}</p>}
          </fieldset>
        )}
        {outgoing && <RadioGroupField label={t('fex.format')} value={v.format} onChange={(c) => set({ format: c === 'xlsx' ? 'xlsx' : 'csv' })} options={[{ id: 'csv', label: 'CSV' }, { id: 'xlsx', label: 'Excel' }]} />}
        {outgoing
          ? <TextField label={t('fex.fileName')} help={t('fex.fileName.help')} isRequired isCode maxLength={80} value={v.fileName} onChange={(fileName) => set({ fileName })} />
          : <TextField label={t('fex.pattern')} help={t('fex.pattern.help')} isRequired isCode maxLength={80} value={v.filePattern} onChange={(filePattern) => set({ filePattern })} />}
        {!outgoing && <CheckboxField label={t(v.content === 'import' ? 'fex.auto' : 'fex.auto.rates')} isSelected={v.autoCommit} onChange={(autoCommit) => set({ autoCommit })} />}
        {v.content === 'import' && <p className="erp-small erp-muted">{t('fex.auto.help')}</p>}
        <RadioGroupField label={t('fex.place')} value={v.transport} onChange={(c) => set({ transport: c === 'sftp' ? 'sftp' : 'folder' })} options={(['folder', 'sftp'] as const).map((id) => ({ id, label: t(`fex.transport.${id}`) }))} />
        {v.transport === 'sftp' && servers.isError && <Banner tone="danger">{problemText(servers.error)}</Banner>}
        {v.transport === 'sftp' && !servers.isError && (sftp.length > 0
          ? <SelectField label={t('fex.server')} isRequired value={v.connectorId || null} onChange={(connectorId) => set({ connectorId })} options={sftp.map((i) => ({ id: i.id ?? '', label: i.name ?? '–', isDisabled: i.status !== 'active' }))} />
          : <Banner tone="warning">{t('fex.server.none')}</Banner>)}
        <TextField label={t('fex.folder')} help={t('fex.folder.help')} isCode maxLength={200} value={v.folder} onChange={(folder) => set({ folder })} />
        <SelectField label={t('fex.often')} value={v.frequency} onChange={(c) => set({ frequency: c as Frequency })} options={(['hourly', 'daily', 'weekly', 'monthly'] as const).map((id) => ({ id, label: t(`fex.often.${id}`) }))} />
        {v.frequency === 'weekly' && <SelectField label={t('fex.weekday')} value={v.weekday} onChange={(weekday) => set({ weekday })} options={['1', '2', '3', '4', '5', '6', '7'].map((id) => ({ id, label: t(`sched.day.${id}` as MessageKey) }))} />}
        {v.frequency === 'monthly' && <SelectField label={t('fex.monthDay')} value={v.monthDay} onChange={(monthDay) => set({ monthDay })} options={days} />}
        <TextField label={t('fex.time')} help={t(v.frequency === 'hourly' ? 'fex.time.hourly' : 'fex.time.help', { zone: v.timeZone })} isRequired isCode maxLength={5} value={v.runTime} onChange={(runTime) => set({ runTime })} />
        {failure && <Banner tone="danger">{failure}</Banner>}
      </div>
    </Dialog>
  );
}
