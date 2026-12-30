// Statutory table versions (slice S1.36b Build item 11; FR-HRM-PAY-21, AS-4): every version of every table code, its rows read only, why a version can no longer change (in force, or used by a
// pay run), and a new version from a date. The product supplies no statutory value: tables come from the country pack once a tax professional validated them, or from the customer. A new
// version may wait for a second payroll manager (202). A version no calculated run reaches can be corrected or taken away from its first day, always by two people (G7, R-3764); one in use never
// changes: its correction is a new version.
import { useState } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { Plus, Trash2 } from 'lucide-react';
import { Banner, Button, Dialog, EmptyState, ErrorPanel, IconButton, ScrollRegion, SelectField, Skeleton, StatusChip, TextField, useToast } from '@erp/ui';
import { formatDecimal, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem, unclear } from '../../api/client';
import { useChange } from '../../app/answer';
import { TABLE_KINDS, taxApi, type TableVersion, type TableWarning } from '../../api/tax';
import { companyName, useShell } from '../../shell/context';
import { TABLE_CODE, byCode, checkRows, draftsOfRows, emptyRow, rowBodies, type RowDraft } from './tax-model';
import { IsoDateField, isDenied, useDates, useTaxRefusal } from './tax-support';
import './tax-messages';
import './tax.css';

export const TABLES_KEY = ['hrm', 'tax', 'tables'];
const KNOWN_KINDS = new Set<string>(TABLE_KINDS);

export function useTables(enabled = true) {
  return useQuery({ queryKey: TABLES_KEY, queryFn: ({ signal }) => taxApi.tables(undefined, signal), enabled, retry: false });
}

export function useKindText() {
  const { t } = useText();
  return (kind: string) => (KNOWN_KINDS.has(kind) ? t(`tax.kind.${kind}` as MessageKey) : kind);
}

export const describe = (v: Pick<TableVersion, 'description'>, lang: string) => v.description[lang] || v.description.en || '';

export function TablesTab() {
  const { t } = useText();
  const { can, writable, me } = useShell();
  const { locale } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const dates = useDates();
  const kindText = useKindText();
  const tables = useTables();
  const [selected, setSelected] = useState<string | null>(null);
  const [adding, setAdding] = useState(false);
  const [correcting, setCorrecting] = useState<TableVersion | null>(null);
  const [removing, setRemoving] = useState<TableVersion | null>(null);
  const mayChange = can('hrm.statutory_tables.create') && writable;
  const [held, setHeld] = useState<string | null>(null);
  const company = (id: string | null) => (id === null ? t('tax.tables.allCompanies') : (() => { const c = me.companies.find((x) => x.id === id); return c ? companyName(c, lang) : id; })());
  const chosen = tables.data?.items.find((v) => v.id === selected) ?? null;
  return (
    <div className="erp-stack">
      <Banner tone="info" title={t('tax.tables.noValues.title')}>{t('tax.tables.noValues')}</Banner>
      {held && <Banner tone="info" title={t('tax.tables.held.title')}>{t('tax.tables.held', { request: held })}</Banner>}
      {mayChange && (
        <div><Button variant="primary" icon={<Plus size={16} aria-hidden="true" />} onPress={() => setAdding(true)}>{t('tax.tables.new')}</Button></div>
      )}
      {tables.isPending && <><Skeleton lines={5} /><span className="erp-visually-hidden" role="status">{t('tax.loading')}</span></>}
      {tables.isError && (
        <ErrorPanel message={isDenied(tables.error) ? t('tax.tables.denied') : t('tax.tables.error')} reference={tables.error instanceof ApiProblem ? tables.error.reference : null}
          action={isDenied(tables.error) ? undefined : <Button variant="secondary" onPress={() => { void tables.refetch(); }}>{t('tax.retry')}</Button>} />
      )}
      {tables.data && (tables.data.items.length === 0 ? <EmptyState title={t('tax.tables.empty')}>{t('tax.tables.empty.body')}</EmptyState> : (
        byCode(tables.data.items).map((group) => (
          <section key={group.code} className="erp-stack" aria-labelledby={`erp-tax-table-${group.code}`}>
            <h3 id={`erp-tax-table-${group.code}`} className="erp-h4"><bdi>{group.code}</bdi></h3>
            <ScrollRegion label={t('tax.tables.versions', { code: group.code })}>
              <table className="erp-table erp-run-table">
                <caption className="erp-visually-hidden">{t('tax.tables.versions', { code: group.code })}</caption>
                <thead><tr>
                  <th scope="col">{t('tax.col.validFrom')}</th><th scope="col">{t('tax.col.validTo')}</th><th scope="col">{t('tax.col.tableKind')}</th><th scope="col">{t('tax.col.company')}</th>
                  <th scope="col">{t('tax.col.source')}</th><th scope="col">{t('tax.col.description')}</th><th scope="col">{t('tax.col.fixed')}</th><th scope="col">{t('tax.col.rows')}</th>
                </tr></thead>
                <tbody>
                  {group.versions.map((v) => (
                    <tr key={v.id} aria-current={v.id === selected ? 'true' : undefined}>
                      <th scope="row">{dates.day(v.validFrom)}</th>
                      <td>{v.validTo ? dates.day(v.validTo) : t('tax.tables.open')}</td>
                      <td>{kindText(v.kind)}</td>
                      <td>{company(v.companyId)}</td>
                      <td>{v.source === 'pack' ? t('tax.tables.source.pack', { version: v.packVersion ?? '' }) : v.source === 'tenant' ? t('tax.tables.source.tenant') : v.source}</td>
                      <td>{describe(v, lang)}</td>
                      <td>{v.fixedReason === null ? <StatusChip status="draft" label={t('tax.tables.fixed.no')} />
                        : <StatusChip status="active" label={v.fixedReason === 'effective' ? t('tax.tables.fixed.effective') : v.fixedReason === 'used by a pay run' ? t('tax.tables.fixed.used') : v.fixedReason} />}</td>
                      <td>
                        <Button variant={v.id === selected ? 'primary' : 'secondary'} aria-pressed={v.id === selected}
                          aria-label={t('tax.tables.show.aria', { code: v.code, date: dates.day(v.validFrom), count: v.rows.length })}
                          onPress={() => setSelected(v.id === selected ? null : v.id)}>{t('tax.tables.show', { count: v.rows.length })}</Button>
                        {mayChange && v.correctable && (
                          <>
                            <Button variant="quiet" aria-label={t('tax.tables.correct.aria', { code: v.code, date: dates.day(v.validFrom) })} onPress={() => setCorrecting(v)}>{t('tax.tables.correct')}</Button>
                            {v.source !== 'pack' && <Button variant="quiet" aria-label={t('tax.tables.remove.aria', { code: v.code, date: dates.day(v.validFrom) })} onPress={() => setRemoving(v)}>{t('tax.tables.remove')}</Button>}
                          </>
                        )}
                      </td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </ScrollRegion>
            {chosen && chosen.code === group.code && <RowsGrid version={chosen} />}
          </section>
        ))
      ))}
      {adding && <VersionDialog onClose={() => setAdding(false)} onHeld={setHeld} />}
      {correcting && <VersionDialog corrects={correcting} onClose={() => setCorrecting(null)} onHeld={setHeld} />}
      {removing && <RemoveDialog version={removing} onClose={() => setRemoving(null)} onHeld={setHeld} />}
    </div>
  );
}

function RowsGrid({ version }: { version: TableVersion }) {
  const { t } = useText();
  const { numbers } = useLocaleSettings();
  const dates = useDates();
  const num = (v: string | null) => (v === null ? '—' : formatDecimal(v, numbers));
  const label = t('tax.tables.rows', { code: version.code, date: dates.day(version.validFrom) });
  if (version.rows.length === 0) return <EmptyState title={t('tax.tables.noRows')} />;
  return (
    <ScrollRegion label={label}>
      <table className="erp-table erp-run-table">
        <caption>{label}</caption>
        <thead><tr>
          <th scope="col">{t('tax.row.seq')}</th><th scope="col" className="erp-run-num">{t('tax.row.lower')}</th><th scope="col" className="erp-run-num">{t('tax.row.upper')}</th>
          <th scope="col" className="erp-run-num">{t('tax.row.fixed')}</th><th scope="col" className="erp-run-num">{t('tax.row.rate')}</th><th scope="col">{t('tax.row.key')}</th><th scope="col">{t('tax.row.currency')}</th>
        </tr></thead>
        <tbody>
          {version.rows.map((r) => (
            <tr key={r.seq}>
              <th scope="row">{dates.count(r.seq)}</th>
              <td className="erp-run-num">{num(r.lowerBound)}</td>
              <td className="erp-run-num">{num(r.upperBound)}</td>
              <td className="erp-run-num">{num(r.fixedAmount)}</td>
              <td className="erp-run-num">{num(r.rate)}</td>
              <td>{r.key ? <bdi>{r.key}</bdi> : '—'}</td>
              <td>{r.currencyCode ? <bdi>{r.currencyCode}</bdi> : '—'}</td>
            </tr>
          ))}
        </tbody>
      </table>
    </ScrollRegion>
  );
}

const ALL_COMPANIES = 'all';

/** The words of a refusal; no clear answer is "not known", never "not done" (R-3080). */
function useTableWords() {
  const { t } = useText();
  const refusal = useTaxRefusal();
  const dates = useDates();
  return (e: unknown) => {
    if (unclear(e)) return t('ans.unsure');
    // G24 (R-3858): the first day that is possible, where the server knows it.
    const first = e instanceof ApiProblem ? e.extensions.firstPossible : undefined;
    return typeof first === 'string' ? `${refusal(e, 'rows')} ${t('tax.tables.firstPossible', { date: dates.day(first) })}` : refusal(e, 'rows');
  };
}

/** A version that should not exist is taken away; the one before it goes on. Always a second person (R-3764). */
function RemoveDialog({ version, onClose, onHeld }: { version: TableVersion; onClose: () => void; onHeld: (requestId: string) => void }) {
  const { t } = useText();
  const toast = useToast();
  const dates = useDates();
  const queryClient = useQueryClient();
  const change = useChange(useTableWords(), () => queryClient.refetchQueries({ queryKey: TABLES_KEY }));
  const [reason, setReason] = useState('');
  const [shown, setShown] = useState(false);
  const send = () => {
    setShown(true);
    if (reason.trim() === '') return;
    void change.run(() => taxApi.correctTable(version.id, { takeAway: true, reason: reason.trim(), rowVersion: version.rowVersion }), (answer) => {
      onHeld(answer.requestId ?? ''); toast.success(t('tax.tables.held.title')); onClose();
    });
  };
  return (
    <Dialog title={t('tax.tables.remove.aria', { code: version.code, date: dates.day(version.validFrom) })} isOpen onOpenChange={(open) => { if (!open && !change.busy) onClose(); }}
      actions={() => (
        <>
          <Button variant="secondary" isDisabled={change.busy} onPress={onClose}>{t('tax.cancel')}</Button>
          <Button variant="danger" isPending={change.busy} onPress={send}>{t('tax.tables.remove')}</Button>
        </>
      )}>
      <div className="erp-stack">
        <p>{t('tax.tables.remove.help')}</p>
        <TextField label={t('tax.tables.reason')} isRequired maxLength={500} value={reason} onChange={setReason} error={shown && reason.trim() === '' ? t('tax.tables.err.reason') : null} />
        {change.problem && <Banner tone="danger">{change.problem}</Banner>}
      </div>
    </Dialog>
  );
}

/** A new version from a date, or (with `corrects`) the right rows of a version nothing was calculated with, from its own first day. */
function VersionDialog({ corrects, onClose, onHeld }: { corrects?: TableVersion; onClose: () => void; onHeld: (requestId: string) => void }) {
  const { t, server } = useText();
  const toast = useToast();
  const queryClient = useQueryClient();
  const { me } = useShell();
  const { locale } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const kindText = useKindText();
  const dates = useDates();
  const [code, setCode] = useState(corrects?.code ?? '');
  const [kind, setKind] = useState<string>(corrects?.kind ?? 'slab');
  const [companyId, setCompanyId] = useState(corrects?.companyId ?? ALL_COMPANIES);
  const [validFrom, setValidFrom] = useState(corrects?.validFrom ?? '');
  const [en, setEn] = useState(corrects?.description.en ?? '');
  const [ur, setUr] = useState(corrects?.description.ur ?? '');
  const [reason, setReason] = useState('');
  const [rows, setRows] = useState<RowDraft[]>(() => (corrects && corrects.rows.length > 0 ? draftsOfRows(corrects.rows) : [emptyRow(0)]));
  const [next, setNext] = useState(rows.length);
  const [shown, setShown] = useState(false);
  const change = useChange(useTableWords(), () => queryClient.refetchQueries({ queryKey: TABLES_KEY }));
  // G24 (R-3857): what the server asked to look at, for exactly the rows it saw; it saves them only when they are accepted.
  const [warned, setWarned] = useState<{ rows: RowDraft[]; items: TableWarning[] } | null>(null);
  const warnings = warned && warned.rows === rows ? warned.items : [];
  const badRows = checkRows(rows);
  const codeBad = !TABLE_CODE.test(code.trim());
  const dateBad = !/^\d{4}-\d{2}-\d{2}$/.test(validFrom);
  const enBad = en.trim() === '' || en.length > 200;
  const reasonBad = corrects !== undefined && reason.trim() === '';
  const valid = !codeBad && !dateBad && !enBad && !reasonBad && rows.length > 0 && badRows.size === 0;
  const save = () => {
    setShown(true);
    if (!valid) return;
    const written = { description: { en: en.trim(), ...(ur.trim() ? { ur: ur.trim() } : {}) }, rows: rowBodies(rows), ...(warnings.length > 0 ? { acceptWarnings: true } : {}) };
    void change.run(
      async () => {
        try {
          return await (corrects ? taxApi.correctTable(corrects.id, { ...written, reason: reason.trim(), rowVersion: corrects.rowVersion })
        : taxApi.addTable({ code: code.trim(), kind, ...(companyId === ALL_COMPANIES ? {} : { companyId }), validFrom, ...written }));
        } catch (e) {
          if (e instanceof ApiProblem && Array.isArray(e.extensions.warnings)) setWarned({ rows, items: e.extensions.warnings as TableWarning[] });
          throw e;
        }
      },
      async (answer) => {
        if (answer.status === 'pending') { onHeld(answer.requestId ?? ''); toast.success(t('tax.tables.held.title')); } else toast.success(t('tax.tables.saved'));
        await queryClient.invalidateQueries({ queryKey: TABLES_KEY });
        onClose();
      },
    );
  };
  const patch = (key: string, change: Partial<RowDraft>) => setRows((cur) => cur.map((r) => (r.key === key ? { ...r, ...change } : r)));
  const cell = (r: RowDraft, field: Exclude<keyof RowDraft, 'key'>, label: string, n: number) => (
    <td className="erp-tax-cell">
      <TextField label={t('tax.row.cell', { field: label, n })} isCode maxLength={field === 'rowKey' ? 40 : 24} value={r[field]} onChange={(v) => patch(r.key, { [field]: field === 'currencyCode' ? v.toUpperCase() : v })}
        inputMode="text" error={shown && badRows.get(r.key)?.has(field) ? t('tax.row.err') : null} />
    </td>
  );
  return (
    <Dialog title={corrects ? t('tax.tables.correct.aria', { code: corrects.code, date: dates.day(corrects.validFrom) }) : t('tax.tables.new.title')} isOpen onOpenChange={(open) => { if (!open && !change.busy) onClose(); }} drawer
      actions={() => (
        <>
          <Button variant="secondary" isDisabled={change.busy} onPress={onClose}>{t('tax.cancel')}</Button>
          <Button variant="primary" isPending={change.busy} onPress={save}>{warnings.length > 0 ? t('tax.tables.saveAnyway') : corrects ? t('tax.tables.correct.send') : t('tax.tables.new.save')}</Button>
        </>
      )}>
      <div className="erp-stack">
        <p className="erp-muted">{corrects ? t('tax.tables.correct.help') : t('tax.tables.new.help')}</p>
        {!corrects && <>
        <TextField label={t('tax.col.code')} isRequired isCode maxLength={60} value={code} onChange={(v) => setCode(v.toLowerCase())} help={t('tax.tables.code.help')} error={shown && codeBad ? t('tax.tables.err.code') : null} />
        <SelectField label={t('tax.col.tableKind')} isRequired options={TABLE_KINDS.map((k) => ({ id: k, label: kindText(k) }))} value={kind} onChange={setKind} />
        <SelectField label={t('tax.col.company')} options={[{ id: ALL_COMPANIES, label: t('tax.tables.allCompanies') }, ...me.companies.map((c) => ({ id: c.id, label: companyName(c, lang), detail: c.code }))]}
          value={companyId} onChange={setCompanyId} />
        <IsoDateField label={t('tax.col.validFrom')} isRequired value={validFrom} onChange={setValidFrom} error={shown && dateBad ? t('tax.tables.err.date') : null} />
        </>}
        {corrects && <TextField label={t('tax.tables.reason')} isRequired maxLength={500} value={reason} onChange={setReason} error={shown && reasonBad ? t('tax.tables.err.reason') : null} />}
        <TextField label={t('tax.tables.descEn')} isRequired maxLength={200} value={en} onChange={setEn} error={shown && enBad ? t('tax.tables.err.desc') : null} />
        <TextField label={t('tax.tables.descUr')} maxLength={200} value={ur} onChange={setUr} />
        <h3 className="erp-h4">{t('tax.tables.rowsTitle')}</h3>
        <p className="erp-small erp-muted">{t('tax.tables.rows.help')}</p>
        <ScrollRegion label={t('tax.tables.rowsTitle')}>
          <table className="erp-table erp-run-table">
            <caption className="erp-visually-hidden">{t('tax.tables.rowsTitle')}</caption>
            <thead><tr>
              <th scope="col">{t('tax.row.seq')}</th><th scope="col">{t('tax.row.lower')}</th><th scope="col">{t('tax.row.upper')}</th><th scope="col">{t('tax.row.fixed')}</th>
              <th scope="col">{t('tax.row.rate')}</th><th scope="col">{t('tax.row.key')}</th><th scope="col">{t('tax.row.currency')}</th><th scope="col"><span className="erp-visually-hidden">{t('tax.row.remove.col')}</span></th>
            </tr></thead>
            <tbody>
              {rows.map((r, i) => (
                <tr key={r.key}>
                  <th scope="row">{i + 1}</th>
                  {cell(r, 'lowerBound', t('tax.row.lower'), i + 1)}
                  {cell(r, 'upperBound', t('tax.row.upper'), i + 1)}
                  {cell(r, 'fixedAmount', t('tax.row.fixed'), i + 1)}
                  {cell(r, 'rate', t('tax.row.rate'), i + 1)}
                  {cell(r, 'rowKey', t('tax.row.key'), i + 1)}
                  {cell(r, 'currencyCode', t('tax.row.currency'), i + 1)}
                  <td><IconButton label={t('tax.row.remove', { n: i + 1 })} icon={<Trash2 size={16} aria-hidden="true" />} isDisabled={rows.length === 1} onPress={() => setRows((cur) => cur.filter((x) => x.key !== r.key))} /></td>
                </tr>
              ))}
            </tbody>
          </table>
        </ScrollRegion>
        <div><Button variant="secondary" icon={<Plus size={16} aria-hidden="true" />} isDisabled={rows.length >= 200} onPress={() => { setRows([...rows, emptyRow(next)]); setNext(next + 1); }}>{t('tax.row.add')}</Button></div>
        {shown && !valid && <p className="erp-field-error" role="alert">{t('tax.tables.err.form')}</p>}
        {warnings.length > 0 ? (
          <Banner tone="warning" title={change.problem ?? t('tax.tables.saveAnyway')}>
            <ul>{warnings.map((w) => <li key={w.code + w.value}>{server(w.textKey) ?? w.code} <bdi className="erp-code">{w.value}</bdi></li>)}</ul>
          </Banner>
        ) : change.problem && <Banner tone="danger">{change.problem}</Banner>}
      </div>
    </Dialog>
  );
}
