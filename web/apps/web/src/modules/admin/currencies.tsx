// Currencies and exchange rates (slice S1.74d2, FR-ADM-LOC-03, FR-KRN-LOC-04; R-1708, R-2079, R-2080): four tabs. A rate is never changed, a new one for the same day replaces it; a file is taken
// whole or not at all; the gap report says what is missing and fills nothing in. How often a rate is expected has no default: a person says it.
import { useState, type ReactNode } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { useSearchParams } from 'react-router';
import { parseDate, today, type CalendarDate } from '@internationalized/date';
import { EngineProvider, ListPage, useDocumentTitle, type Row, type TableMetadata } from '@erp/engine';
import rateMeta from '@erp/generated/metadata/ref.exchange_rates.json';
import { Banner, Button, CheckboxField, DateField, Dialog, PageHeader, ScrollRegion, SelectField, StatusChip, SwitchField, Tabs, TextField, useToast } from '@erp/ui';
import { useLocaleSettings, useText } from '@erp/i18n';
import { sendText } from '../../api/client';
import { currenciesApi, type Currency, type RateType } from '../../api/currencies';
import type { Names } from '../../api/workflow';
import { useShell } from '../../shell/context';
import { cleanNames, NamePair, useRefused } from './config-parts';
import { Loaded, useFormats } from './ops-parts';
import './config-messages';
import './currencies-messages';

const KEY = ['ref', 'currencies'];
const DAYS = ['cur.day.1', 'cur.day.2', 'cur.day.3', 'cur.day.4', 'cur.day.5', 'cur.day.6', 'cur.day.7'] as const;
const INTERVALS = { none: 'cur.interval.none', day: 'cur.interval.day', working_day: 'cur.interval.working_day', month: 'cur.interval.month' } as const;
const DECIMAL = /^\d{1,9}(\.\d{1,10})?$/;
const engine = { send: sendText };

export default function CurrenciesScreen() {
  const { t } = useText();
  useDocumentTitle(t('cur.title'));
  const { can } = useShell();
  const [params, setParams] = useSearchParams();
  const tabs = [{ id: 'currencies', title: t('cur.tab.currencies'), content: <Currencies /> }];
  if (can('ref.exchange_rates.read')) {
    tabs.push({ id: 'types', title: t('cur.tab.types'), content: <RateTypes /> }, { id: 'rates', title: t('cur.tab.rates'), content: <Rates /> }, { id: 'gaps', title: t('cur.tab.gaps'), content: <Gaps /> });
  }
  return (
    <div className="erp-page">
      <PageHeader title={t('cur.title')} description={t('cur.description')} />
      <Tabs label={t('cur.title')} tabs={tabs} selectedKey={params.get('tab') ?? 'currencies'} onSelectionChange={(tab) => setParams({ tab }, { replace: true })} />
    </div>
  );
}

const useCurrencies = () => useQuery({ queryKey: KEY, queryFn: currenciesApi.currencies, refetchOnMount: 'always' });
const useTypes = () => useQuery({ queryKey: [...KEY, 'types'], queryFn: currenciesApi.types, refetchOnMount: 'always' });
function useManage(what: 'currencies' | 'exchange_rates') {
  const { can, writable } = useShell();
  return writable && can(`ref.${what}.manage`);
}

/** A dialog with one save: `save` answers what is wrong in plain words, or sends the request; then the server's refusal in plain words, or the lists read again. */
function SaveDialog({ title, onClose, save, children }: { title: string; onClose: () => void; save: () => string | Promise<unknown>; children: ReactNode }) {
  const { t } = useText();
  const toast = useToast();
  const refused = useRefused();
  const queryClient = useQueryClient();
  const [failure, setFailure] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const submit = async () => {
    const sent = save();
    setFailure(typeof sent === 'string' ? sent : null);
    if (typeof sent === 'string') return;
    setBusy(true);
    try {
      await sent;
      await queryClient.invalidateQueries({ queryKey: KEY });
      toast.success(t('cur.saved'));
      onClose();
    } catch (error) {
      setFailure(refused(error).summary);
    } finally {
      setBusy(false);
    }
  };
  return (
    <Dialog title={title} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={() => <><Button variant="secondary" onPress={onClose}>{t('common.cancel')}</Button><Button variant="primary" isPending={busy} onPress={() => { void submit(); }}>{t('cur.save')}</Button></>}>
      <div className="erp-stack">{failure && <Banner tone="danger">{failure}</Banner>}{children}</div>
    </Dialog>
  );
}

function Table({ label, heads, children }: { label: string; heads: string[]; children: ReactNode }) {
  return (
    <ScrollRegion className="erp-table-scroll" label={label}>
      <table className="erp-table erp-table-stack" aria-label={label}><thead><tr>{heads.map((h) => <th key={h} scope="col">{h}</th>)}</tr></thead><tbody>{children}</tbody></table>
    </ScrollRegion>
  );
}

// ------------------------------------------------------------------ currencies

function Currencies() {
  const { t } = useText();
  const f = useFormats();
  const manage = useManage('currencies');
  const query = useCurrencies();
  const [open, setOpen] = useState<Currency | 'new' | null>(null);
  return (
    <div className="erp-stack">
      {manage && <div><Button variant="primary" onPress={() => setOpen('new')}>{t('cur.new')}</Button></div>}
      <Loaded query={query}>{(list) => (
        <Table label={t('cur.tab.currencies')} heads={[t('cur.code'), t('cur.name'), t('cur.symbol'), t('cur.decimals'), t('cur.rounding'), t('cur.state'), t('cur.actions')]}>
          {list.map((c) => (
            <tr key={c.code}>
              <th scope="row"><bdi dir="ltr" className="erp-code">{c.code}</bdi></th><td><bdi>{f.name(c.name)}</bdi></td><td><bdi>{c.symbol}</bdi></td><td>{f.int(c.decimals)}</td><td>{c.roundingIncrement ?? '–'}</td>
              <td><StatusChip status={c.isActive ? 'active' : 'inactive'} /></td>
              <td>{manage && <Button variant="secondary" aria-label={t('cur.edit.aria', { name: c.code })} onPress={() => setOpen(c)}>{t('cur.edit')}</Button>}</td>
            </tr>
          ))}
        </Table>
      )}</Loaded>
      {open && <CurrencyDialog currency={open === 'new' ? null : open} onClose={() => setOpen(null)} />}
    </div>
  );
}

function CurrencyDialog({ currency, onClose }: { currency: Currency | null; onClose: () => void }) {
  const { t } = useText();
  const [c, setC] = useState({ code: currency?.code ?? '', name: currency?.name ?? {}, symbol: currency?.symbol ?? '', decimals: String(currency?.decimals ?? 2), rounding: String(currency?.roundingIncrement ?? ''), isActive: currency?.isActive ?? true });
  const set = (part: Partial<typeof c>) => setC({ ...c, ...part });
  return (
    <SaveDialog title={currency ? t('cur.edit.aria', { name: currency.code }) : t('cur.new')} onClose={onClose}
      save={() => /^[A-Z]{3}$/.test(c.code) && (c.name.en ?? '').trim() && c.symbol.trim() && /^[0-4]$/.test(c.decimals) && (c.rounding === '' || DECIMAL.test(c.rounding))
        ? currenciesApi.saveCurrency(currency?.code ?? null, { code: c.code, name: cleanNames(c.name), symbol: c.symbol.trim(), decimals: Number(c.decimals), roundingIncrement: c.rounding === '' ? null : Number(c.rounding), isActive: c.isActive }) : t('cur.error.currency')}>
      <TextField label={t('cur.code')} help={t('cur.code.help')} isCode isRequired isReadOnly={!!currency} maxLength={3} value={c.code} onChange={(code) => set({ code: code.toUpperCase() })} />
      <NamePair label={t('cur.name')} value={c.name} onChange={(name) => set({ name })} />
      <TextField label={t('cur.symbol')} isRequired maxLength={8} value={c.symbol} onChange={(symbol) => set({ symbol })} />
      <TextField label={t('cur.decimals')} isRequired maxLength={1} value={c.decimals} onChange={(decimals) => set({ decimals })} />
      <TextField label={t('cur.rounding')} help={t('cur.rounding.help')} value={c.rounding} onChange={(rounding) => set({ rounding })} />
      <SwitchField label={t('cur.inUse')} isSelected={c.isActive} onChange={(isActive) => set({ isActive })} />
    </SaveDialog>
  );
}

// ------------------------------------------------------------------ rate types

function RateTypes() {
  const { t } = useText();
  const f = useFormats();
  const manage = useManage('exchange_rates');
  const query = useTypes();
  const [open, setOpen] = useState<RateType | 'new' | null>(null);
  return (
    <div className="erp-stack">
      {manage && <div><Button variant="primary" onPress={() => setOpen('new')}>{t('cur.type.new')}</Button></div>}
      <Loaded query={query}>{(list) => (
        <Table label={t('cur.tab.types')} heads={[t('cur.code'), t('cur.name'), t('cur.expected'), t('cur.state'), t('cur.actions')]}>
          {list.map((r) => (
            <tr key={r.id}>
              <th scope="row"><bdi dir="ltr" className="erp-code">{r.code}</bdi></th><td><bdi>{f.name(r.nameI18n)}</bdi></td><td>{t(INTERVALS[(r.expectedInterval ?? 'none') as keyof typeof INTERVALS])}</td>
              <td><StatusChip status={r.isActive ? 'active' : 'inactive'} /></td>
              <td>{manage && <Button variant="secondary" aria-label={t('cur.edit.aria', { name: r.code })} onPress={() => setOpen(r)}>{t('cur.edit')}</Button>}</td>
            </tr>
          ))}
        </Table>
      )}</Loaded>
      {open && <TypeDialog type={open === 'new' ? null : open} onClose={() => setOpen(null)} />}
    </div>
  );
}

function TypeDialog({ type, onClose }: { type: RateType | null; onClose: () => void }) {
  const { t } = useText();
  const f = useFormats();
  const [code, setCode] = useState(type?.code ?? '');
  const [name, setName] = useState<Names>(type?.nameI18n ?? {});
  const [isActive, setActive] = useState(type?.isActive ?? true);
  const [interval, setInterval] = useState(type?.expectedInterval ?? 'none');
  const [days, setDays] = useState(type?.expectedWeekdays ?? '');
  const [calendar, setCalendar] = useState<string | null>(type?.calendarId ?? null);
  const working = interval === 'working_day';
  const calendars = useQuery({ queryKey: [...KEY, 'calendars'], queryFn: currenciesApi.calendars, enabled: working });
  return (
    <SaveDialog title={type ? t('cur.edit.aria', { name: type.code }) : t('cur.type.new')} onClose={onClose}
      save={() => !/^[a-z][a-z0-9_]{0,39}$/.test(code) || !(name.en ?? '').trim() ? t('cur.error.type') : working && (!days || !calendar) ? t('cur.error.working')
        : type ? currenciesApi.changeType(type.id, { name: cleanNames(name), isActive, expectedInterval: interval === 'none' ? null : interval, expectedWeekdays: working ? [...days].map(Number) : null, calendarId: working ? calendar : null })
        : currenciesApi.addType(code, cleanNames(name))}>
      <TextField label={t('cur.code')} isCode isRequired isReadOnly={!!type} maxLength={40} value={code} onChange={setCode} />
      <NamePair label={t('cur.name')} value={name} onChange={setName} />
      {type && (
        <>
          <SelectField label={t('cur.expected')} help={t('cur.expected.help')} options={Object.entries(INTERVALS).map(([id, key]) => ({ id, label: t(key) }))} value={interval} onChange={setInterval} />
          {working && (
            <>
              <fieldset className="erp-fieldset"><legend className="erp-label">{t('cur.weekdays')}</legend>
                <div className="erp-row erp-wrap">{DAYS.map((key, n) => <CheckboxField key={key} label={t(key)} isSelected={days.includes(String(n + 1))} onChange={(on) => setDays(on ? days + String(n + 1) : days.replace(String(n + 1), ''))} />)}</div>
              </fieldset>
              <SelectField label={t('cur.calendar')} isRequired options={(calendars.data ?? []).map((c) => ({ id: c.id, label: f.name(c.nameI18n) }))} value={calendar} onChange={setCalendar} />
            </>
          )}
          <SwitchField label={t('cur.inUse')} isSelected={isActive} onChange={setActive} />
        </>
      )}
    </SaveDialog>
  );
}

// ------------------------------------------------------------------ rates

function Rates() {
  const { t } = useText();
  const { can } = useShell();
  const manage = useManage('exchange_rates');
  const [adding, setAdding] = useState<Partial<Row> | null>(null);
  const [version, setVersion] = useState(0);
  return (
    <div className="erp-stack">
      <p className="erp-muted">{t('cur.rates.note')}</p>
      {manage && <ImportRates onDone={() => setVersion(version + 1)} />}
      <EngineProvider api={engine}>
        <ListPage key={version} metadata={rateMeta as TableMetadata} columns={['rateTypeId', 'fromCurrency', 'toCurrency', 'rateDate', 'rate', 'source', 'supersededAt']} canCreate={manage} canShare={can('cfg.saved_views.share')} canExport={can('itg.exports.run')}
          onCreate={() => setAdding({})} onOpen={(row) => { if (manage) setAdding(row); }} rowLabel={(r) => `${String(r.fromCurrency)} ${String(r.toCurrency)} ${String(r.rateDate)}`} />
      </EngineProvider>
      {adding && <RateDialog like={adding} onClose={() => { setAdding(null); setVersion(version + 1); }} />}
    </div>
  );
}

/** A new rate; opened from a rate it starts with that type, pair and day, because a new rate is how one is corrected. */
function RateDialog({ like, onClose }: { like: Partial<Row>; onClose: () => void }) {
  const start = (field: string) => (typeof like[field] === 'string' ? like[field].trim() : null);
  const day = start('rateDate');
  const { t } = useText();
  const f = useFormats();
  const types = useTypes();
  const currencies = useCurrencies();
  const [type, setType] = useState(start('rateTypeId'));
  const [from, setFrom] = useState(start('fromCurrency'));
  const [to, setTo] = useState(start('toCurrency'));
  const [date, setDate] = useState<CalendarDate | null>(day ? parseDate(day) : null);
  const [rate, setRate] = useState('');
  const options = (currencies.data ?? []).filter((c) => c.isActive).map((c) => ({ id: c.code, label: `${c.code} ${f.name(c.name)}` }));
  return (
    <SaveDialog title={t('cur.rate.new')} onClose={onClose}
      save={() => type && from && to && from !== to && date && DECIMAL.test(rate) && Number(rate) > 0 ? currenciesApi.addRate({ rateTypeId: type, fromCurrency: from, toCurrency: to, rateDate: date.toString(), rate }) : t('cur.error.rate')}>
      <SelectField label={t('cur.type')} isRequired options={(types.data ?? []).filter((r) => r.isActive).map((r) => ({ id: r.id, label: f.name(r.nameI18n, r.code) }))} value={type} onChange={setType} />
      <SelectField label={t('cur.from')} isRequired options={options} value={from} onChange={setFrom} />
      <SelectField label={t('cur.to')} isRequired options={options} value={to} onChange={setTo} />
      <DateField label={t('cur.date')} isRequired value={date} onChange={(d) => setDate(d as CalendarDate | null)} />
      <TextField label={t('cur.rate')} help={t('cur.rate.help')} isRequired value={rate} onChange={setRate} />
    </SaveDialog>
  );
}

function ImportRates({ onDone }: { onDone: () => void }) {
  const { t, server } = useText();
  const f = useFormats();
  const refused = useRefused();
  const [file, setFile] = useState<File | null>(null);
  const [answer, setAnswer] = useState<{ tone: 'success' | 'danger'; text: string; rows: { row: number; error: string }[] } | null>(null);
  const run = async (chosen: File) => {
    try {
      const { imported, problems } = await currenciesApi.importRates(chosen);
      setAnswer(problems.length > 0 ? { tone: 'danger', text: t('cur.import.refused'), rows: problems } : { tone: 'success', text: t('cur.import.done', { count: imported }), rows: [] });
      if (problems.length === 0) onDone();
    } catch (error) {
      setAnswer({ tone: 'danger', text: refused(error).summary, rows: [] });
    }
  };
  return (
    <div className="erp-stack">
      <div className="erp-row erp-wrap">
        <label htmlFor="rates-file">{t('cur.import')}</label>
        <input id="rates-file" type="file" accept=".xlsx,.csv" onChange={(e) => { setFile(e.target.files?.[0] ?? null); setAnswer(null); }} />
        {file && <Button variant="secondary" onPress={() => { void run(file); }}>{t('cur.import.run')}</Button>}
      </div>
      <p className="erp-small erp-muted">{t('cur.import.help')}</p>
      {answer && <Banner tone={answer.tone}>{answer.text}{answer.rows.length > 0 && <ul>{answer.rows.slice(0, 20).map((p) => <li key={p.row}>{t('cur.import.row', { row: f.int(p.row) })} {server(p.error)}</li>)}</ul>}</Banner>}
    </div>
  );
}

// ------------------------------------------------------------------ gaps

function Gaps() {
  const { t } = useText();
  const f = useFormats();
  const { timeZone } = useLocaleSettings();
  const now = today(timeZone);
  const types = useTypes();
  const [type, setType] = useState<string | null>(null);
  const [from, setFrom] = useState<CalendarDate | null>(now.subtract({ months: 1 }));
  const [to, setTo] = useState<CalendarDate | null>(now);
  const [asked, setAsked] = useState<[string, string, string]>(['', '', '']);
  const report = useQuery({ queryKey: [...KEY, 'gaps', asked], queryFn: () => currenciesApi.gaps(...asked), enabled: !!asked[0] });
  return (
    <div className="erp-stack">
      <p className="erp-muted">{t('cur.gaps.note')}</p>
      <div className="erp-row erp-wrap">
        <SelectField label={t('cur.type')} options={(types.data ?? []).filter((r) => r.isActive).map((r) => ({ id: r.id, label: f.name(r.nameI18n, r.code) }))} value={type} onChange={setType} />
        <DateField label={t('cur.gaps.from')} value={from} onChange={(d) => setFrom(d as CalendarDate | null)} />
        <DateField label={t('cur.gaps.to')} value={to} onChange={(d) => setTo(d as CalendarDate | null)} />
        <Button variant="primary" isDisabled={!type || !from || !to} onPress={() => { if (type && from && to) setAsked([type, from.toString(), to.toString()]); }}>{t('cur.gaps.show')}</Button>
      </div>
      {asked[0] && <Loaded query={report}>{({ types: [r] }) => !r?.checked ? <Banner tone="info">{t('cur.gaps.unchecked')}</Banner> : r.pairs.length === 0 ? <p className="erp-muted">{t('cur.gaps.noPairs')}</p> : (
        <Table label={t('cur.tab.gaps')} heads={[t('cur.gaps.pair'), t('cur.gaps.expected'), t('cur.gaps.missing'), t('cur.gaps.days')]}>
          {r.pairs.map((p) => (
            <tr key={p.fromCurrency + p.toCurrency}>
              <th scope="row"><bdi dir="ltr" className="erp-code">{p.fromCurrency} – {p.toCurrency}</bdi></th><td>{f.int(p.expected)}</td><td>{f.int(p.missing)}</td>
              <td>{p.gaps.length === 0 ? t('cur.gaps.none') : p.gaps.map((g) => (g.from === g.to ? f.day(g.from) : t('cur.gaps.range', { from: f.day(g.from), to: f.day(g.to) }))).join(', ')}</td>
            </tr>
          ))}
        </Table>
      )}</Loaded>}
    </div>
  );
}
