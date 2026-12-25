// The "Our wording" tab of the Languages screen (slice S1.19c, CR-127; FR-KRN-LOC-07): the customer's own wording of the product's screen
// texts, server messages and labels, English and Urdu side by side with the product's text, reset to the product's text, a confirmation
// date, the counts of what was changed, and the spreadsheet round trip (export, change, import: only the changed texts apply). The
// server checks every change again and refuses a text that loses a placeholder, plural or select form of the product's text.
import { useState } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { parseDate, type CalendarDate } from '@internationalized/date';
import { Banner, Button, DateField, Dialog, EmptyState, ErrorPanel, ScrollRegion, SelectField, Skeleton, StatusChip, SwitchField, TextField, useToast, type Option } from '@erp/ui';
import { formatDate, formatInteger, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { textsApi, type TextCatalogue, type TextEntry, type TextResult } from '../../api/texts';
import { useShell } from '../../shell/context';
import './languages-messages';

const PAGE = 50;
const ALL = 'all';
const CATALOGUES: TextCatalogue[] = ['web', 'server', 'label'];

export default function LanguageTexts() {
  const { t } = useText();
  const { can, writable } = useShell();
  const [search, setSearch] = useState('');
  const [catalogue, setCatalogue] = useState<string>(ALL);
  const [changedOnly, setChangedOnly] = useState(false);
  const [shown, setShown] = useState(PAGE);
  const [editing, setEditing] = useState<TextEntry | null>(null);
  const allowed = can('cfg.text_overrides.read');
  const canWrite = writable && can('cfg.text_overrides.update');
  const filters = { search: search.trim() || undefined, catalogue: catalogue === ALL ? undefined : catalogue, overriddenOnly: changedOnly || undefined, offset: 0, limit: shown };
  const list = useQuery({ queryKey: ['cfg', 'text-overrides', filters], queryFn: ({ signal }) => textsApi.list(filters, signal), enabled: allowed, placeholderData: (previous) => previous });
  const options: Option[] = [{ id: ALL, label: t('lang.txt.catalogue.all') }, ...CATALOGUES.map((c) => ({ id: c, label: t(`lang.txt.catalogue.${c}` as MessageKey) }))];
  if (!allowed) return <Banner tone="danger">{t('lang.txt.denied')}</Banner>;
  const problem = list.error instanceof ApiProblem ? list.error : null;
  const page = list.data;
  return (
    <div className="erp-stack">
      <p className="erp-small erp-muted">{t('lang.txt.intro')}</p>
      <Counts />
      <div className="erp-settings-tools" role="search" aria-label={t('lang.txt.search')}>
        <TextField label={t('lang.txt.search')} help={t('lang.txt.search.help')} value={search} onChange={(v) => { setSearch(v); setShown(PAGE); }} />
        <SelectField label={t('lang.txt.catalogue')} options={options} value={catalogue} onChange={(v) => { setCatalogue(v); setShown(PAGE); }} />
        <SwitchField label={t('lang.txt.changedOnly')} isSelected={changedOnly} onChange={(on) => { setChangedOnly(on); setShown(PAGE); }} />
      </div>
      {!canWrite && list.isSuccess && <Banner tone="info">{t('lang.txt.readOnly')}</Banner>}
      {list.isPending && <Skeleton lines={6} />}
      {list.isError && (
        <ErrorPanel message={problem?.status === 503 ? t('lang.txt.empty') : problem?.status === 403 ? t('lang.txt.denied') : t('lang.txt.loadError')} reference={problem?.reference ?? null}
          action={<Button variant="primary" onPress={() => { void list.refetch(); }}>{t('common.retry')}</Button>} />
      )}
      {page && page.items.length === 0 && <EmptyState title={t('lang.txt.noMatch')} />}
      {page && page.items.length > 0 && (
        <>
          <Rows page={page.items} total={page.total} canWrite={canWrite} onEdit={setEditing} />
          {page.total > page.items.length && <Button variant="secondary" onPress={() => setShown((n) => n + PAGE)}>{t('lang.txt.more', { shown: page.items.length, total: page.total })}</Button>}
        </>
      )}
      <Sheet canWrite={canWrite} />
      {editing && <WordingDrawer entry={editing} canWrite={canWrite} onClose={() => setEditing(null)} />}
    </div>
  );
}

function Counts() {
  const { t } = useText();
  const { numbers } = useLocaleSettings();
  const counts = useQuery({ queryKey: ['cfg', 'text-overrides', 'counts'], queryFn: textsApi.counts });
  const int = (n: number) => formatInteger(n, numbers);
  if (!counts.data) return null;
  return (
    <section className="erp-stack" aria-labelledby="lang-txt-counts">
      <h2 id="lang-txt-counts" className="erp-h3">{t('lang.txt.counts')}</h2>
      <p className="erp-small erp-muted">{t('lang.txt.counts.note')}</p>
      <ScrollRegion className="erp-table-scroll" label={t('lang.txt.counts')}>
        <table className="erp-table erp-table-stack">
          <caption className="erp-visually-hidden">{t('lang.txt.counts')}</caption>
          <thead><tr>
            <th scope="col">{t('lang.txt.counts.col.catalogue')}</th><th scope="col">{t('lang.txt.counts.col.shipped')}</th>
            <th scope="col">{t('lang.txt.counts.col.en')}</th><th scope="col">{t('lang.txt.counts.col.ur')}</th><th scope="col">{t('lang.txt.counts.col.reviewed')}</th>
          </tr></thead>
          <tbody>
            {counts.data.items.map((c) => (
              <tr key={c.catalogue}>
                <th scope="row">{t(`lang.txt.catalogue.${c.catalogue}` as MessageKey)}</th>
                <td>{int(c.shipped)}</td><td>{int(c.overriddenEn)}</td><td>{int(c.overriddenUr)}</td><td>{int(c.reviewedUr)}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </ScrollRegion>
    </section>
  );
}

function Rows({ page, total, canWrite, onEdit }: { page: TextEntry[]; total: number; canWrite: boolean; onEdit: (entry: TextEntry) => void }) {
  const { t } = useText();
  const { locale, timeZone, numbers } = useLocaleSettings();
  return (
    <>
      <p className="erp-small erp-muted" role="status">{t('lang.txt.count', { count: total })}</p>
      <ScrollRegion className="erp-table-scroll" label={t('lang.tab.texts')}>
        <table className="erp-table erp-table-stack erp-labels-table" aria-label={t('lang.tab.texts')}>
          <thead><tr>
            <th scope="col">{t('lang.txt.col.key')}</th><th scope="col">{t('lang.txt.col.en')}</th><th scope="col">{t('lang.txt.col.ur')}</th>
            <th scope="col"><span className="erp-visually-hidden">{t('lang.txt.col.actions')}</span></th>
          </tr></thead>
          <tbody>
            {page.map((entry) => {
              const reworded = entry.en.override !== null || entry.ur.override !== null;
              return (
                <tr key={`${entry.catalogue}:${entry.key}`}>
                  <th scope="row">
                    <span className="erp-stack">
                      <span className="erp-small erp-muted erp-code"><bdi>{entry.key}</bdi></span>
                      <span className="erp-row erp-wrap">
                        <StatusChip status="pending" label={t(`lang.txt.catalogue.${entry.catalogue}` as MessageKey)} />
                        {reworded && <StatusChip status="active" label={t('lang.txt.reworded')} />}
                        {entry.ur.reviewedOn && <span className="erp-small erp-muted">{t('lang.txt.reviewed', { date: formatDate(`${entry.ur.reviewedOn}T12:00:00Z`, locale === 'ur' ? 'ur' : 'en', timeZone, numbers) })}</span>}
                      </span>
                    </span>
                  </th>
                  <td lang="en"><bdi>{entry.en.override ?? entry.en.shipped ?? '–'}</bdi></td>
                  <td lang="ur" dir="rtl"><bdi>{entry.ur.override ?? entry.ur.shipped ?? '–'}</bdi></td>
                  <td>
                    <Button variant="secondary" aria-label={t(canWrite ? 'lang.txt.edit.aria' : 'lang.txt.view.aria', { key: entry.key })} onPress={() => onEdit(entry)}>
                      {canWrite ? t('lang.txt.edit') : t('lang.txt.view')}
                    </Button>
                  </td>
                </tr>
              );
            })}
          </tbody>
        </table>
      </ScrollRegion>
    </>
  );
}

function WordingDrawer({ entry, canWrite, onClose }: { entry: TextEntry; canWrite: boolean; onClose: () => void }) {
  const { t, server } = useText();
  const toast = useToast();
  const queryClient = useQueryClient();
  const [en, setEn] = useState(entry.en.override ?? entry.en.shipped ?? '');
  const [ur, setUr] = useState(entry.ur.override ?? entry.ur.shipped ?? '');
  const [reviewed, setReviewed] = useState<CalendarDate | null>(entry.ur.reviewedOn ? parseDate(entry.ur.reviewedOn) : null);
  const [errors, setErrors] = useState<Record<string, string>>({});
  const [summary, setSummary] = useState<string | null>(null);
  const [busy, setBusy] = useState<'save' | 'reset' | null>(null);
  const hasOwn = entry.en.override !== null || entry.ur.override !== null;
  const dirty = en !== (entry.en.override ?? entry.en.shipped ?? '') || ur !== (entry.ur.override ?? entry.ur.shipped ?? '') || (reviewed?.toString() ?? null) !== entry.ur.reviewedOn;

  const done = async (result: TextResult, message: string) => {
    await queryClient.invalidateQueries({ queryKey: ['cfg', 'text-overrides'] });
    await queryClient.invalidateQueries({ queryKey: ['kernel', 'texts'] });
    await queryClient.invalidateQueries({ queryKey: ['kernel', 'labels'] });
    toast.success(result.requestId ? t('lang.txt.held') : message);
    onClose();
  };
  const run = async (kind: 'save' | 'reset') => {
    setErrors({});
    setSummary(null);
    setBusy(kind);
    try {
      const result = kind === 'reset'
        ? await textsApi.reset(entry.catalogue, entry.key)
        : await textsApi.save({ catalogue: entry.catalogue, key: entry.key, texts: { en, ur }, reviewedOn: reviewed?.toString() ?? null });
      await done(result, kind === 'reset' ? t('lang.txt.reset.done') : t('lang.txt.saved'));
    } catch (error) {
      if (error instanceof ApiProblem) {
        const found: Record<string, string> = {};
        const differences = Array.isArray(error.extensions.differences) ? (error.extensions.differences as string[]) : [];
        for (const [field, keys] of Object.entries(error.fieldErrors)) {
          const name = field.replace(/^texts\./, '');
          const base = server(keys[0] ?? '') ?? t('lang.txt.error.generic');
          // The server names what differs ("The text is missing {name}"); it is shown in its words (spec 13 STA-06).
          found[name] = differences.length > 0 && keys[0] === 'errors.texts.placeholder_mismatch' ? `${base} ${differences.join('; ')}` : base;
        }
        setErrors(found);
        setSummary(Object.keys(found).length === 0 ? (server(error.key) ?? t('lang.txt.error.generic')) : t('lang.txt.error.fix'));
      } else {
        setSummary(t('lang.txt.error.generic'));
      }
    } finally {
      setBusy(null);
    }
  };

  return (
    <Dialog drawer isOpen title={t('lang.txt.drawer')} onOpenChange={(open) => { if (!open) onClose(); }}>
      {() => (
        <form className="erp-stack" onSubmit={(e) => { e.preventDefault(); void run('save'); }} aria-label={t('lang.txt.drawer')}>
          <p className="erp-small erp-muted"><span className="erp-code"><bdi>{entry.key}</bdi></span> · {t(`lang.txt.catalogue.${entry.catalogue}` as MessageKey)}</p>
          {summary && <Banner tone="danger">{summary}</Banner>}
          <div className="erp-i18n-pair">
            <div className="erp-stack">
              <TextField label={t('lang.txt.field.en')} value={en} onChange={setEn} isReadOnly={!canWrite} maxLength={2000} error={errors.en ?? null}
                help={t('lang.txt.product', { text: entry.en.shipped ?? '–' })} />
            </div>
            <div className="erp-stack" lang="ur" dir="rtl">
              <TextField label={t('lang.txt.field.ur')} value={ur} onChange={setUr} isReadOnly={!canWrite} maxLength={2000} error={errors.ur ?? null}
                help={t('lang.txt.product', { text: entry.ur.shipped ?? '–' })} />
            </div>
          </div>
          <DateField label={t('lang.txt.reviewedOn')} help={t('lang.txt.reviewedOn.help')} value={reviewed} onChange={(v) => setReviewed(v ? parseDate(v.toString()) : null)} isReadOnly={!canWrite} />
          <p className="erp-small erp-muted">{t('lang.txt.keeps')}</p>
          {canWrite && (
            <div className="erp-row erp-wrap">
              <Button type="submit" variant="primary" isPending={busy === 'save'} isDisabled={busy !== null || !dirty}>{t('lang.txt.save')}</Button>
              {hasOwn && <Button variant="secondary" isPending={busy === 'reset'} isDisabled={busy !== null} onPress={() => { void run('reset'); }}>{t('lang.txt.reset')}</Button>}
            </div>
          )}
          {hasOwn && canWrite && <p className="erp-small erp-muted">{t('lang.txt.reset.help')}</p>}
          <p className="erp-small erp-muted">{t('lang.txt.refresh')}</p>
        </form>
      )}
    </Dialog>
  );
}

function Sheet({ canWrite }: { canWrite: boolean }) {
  const { t, server } = useText();
  const toast = useToast();
  const queryClient = useQueryClient();
  const [changedOnly, setChangedOnly] = useState(false);
  const [file, setFile] = useState<File | null>(null);
  const [message, setMessage] = useState<string | null>(null);
  const [failure, setFailure] = useState<string | null>(null);
  const [busy, setBusy] = useState<string | null>(null);
  const fail = (error: unknown) => setFailure(error instanceof ApiProblem ? (server(error.key) ?? t('lang.txt.import.error')) : t('lang.txt.import.error'));
  const exporter = async (format: 'xlsx' | 'csv') => {
    setFailure(null);
    setBusy(format);
    try { await textsApi.exportSheet(format, changedOnly); } catch (error) { fail(error); } finally { setBusy(null); }
  };
  const importer = async (dryRun: boolean) => {
    if (!file) return;
    setFailure(null);
    setMessage(null);
    setBusy(dryRun ? 'check' : 'apply');
    try {
      const result = await textsApi.importSheet(file, dryRun);
      if (dryRun) setMessage(t('lang.txt.import.result', { changed: result.changed, unchanged: result.unchanged }));
      else {
        await queryClient.invalidateQueries({ queryKey: ['cfg', 'text-overrides'] });
        await queryClient.invalidateQueries({ queryKey: ['kernel', 'texts'] });
        toast.success(result.held ? t('lang.txt.import.held') : t('lang.txt.import.done', { changed: result.changed }));
        setFile(null);
      }
    } catch (error) { fail(error); } finally { setBusy(null); }
  };
  return (
    <section className="erp-stack" aria-labelledby="lang-txt-sheet">
      <h2 id="lang-txt-sheet" className="erp-h3">{t('lang.txt.sheet')}</h2>
      <p className="erp-small erp-muted">{t('lang.txt.sheet.help')}</p>
      {failure && <Banner tone="danger">{failure}</Banner>}
      <SwitchField label={t('lang.txt.export.changed')} isSelected={changedOnly} onChange={setChangedOnly} />
      <div className="erp-row erp-wrap">
        <Button variant="secondary" isPending={busy === 'xlsx'} isDisabled={busy !== null} onPress={() => { void exporter('xlsx'); }}>{t('lang.txt.export.xlsx')}</Button>
        <Button variant="secondary" isPending={busy === 'csv'} isDisabled={busy !== null} onPress={() => { void exporter('csv'); }}>{t('lang.txt.export.csv')}</Button>
      </div>
      {canWrite && (
        <div className="erp-stack">
          <label htmlFor="lang-txt-file">{t('lang.txt.import.file')}</label>
          <input id="lang-txt-file" type="file" accept=".xlsx,.csv" onChange={(e) => { setFile(e.target.files?.[0] ?? null); setMessage(null); }} />
          <div className="erp-row erp-wrap">
            <Button variant="secondary" isDisabled={!file || busy !== null} isPending={busy === 'check'} onPress={() => { void importer(true); }}>{t('lang.txt.import.check')}</Button>
            <Button variant="primary" isDisabled={!file || busy !== null} isPending={busy === 'apply'} onPress={() => { void importer(false); }}>{t('lang.txt.import.apply')}</Button>
          </div>
          {message && <p role="status">{message}</p>}
        </div>
      )}
    </section>
  );
}
