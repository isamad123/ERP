// Translations of master data names (slice S1.74c, FR-KRN-LOC-05, R-1709): choose what to translate and the language, see the English name
// beside the other one, save row by row, or take the sheet out and load it back. The server checks every change again.
import { useState } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, EmptyState, ErrorPanel, PageHeader, ScrollRegion, SelectField, Skeleton, SwitchField, TextField, useToast, type Option } from '@erp/ui';
import { useDocumentTitle } from '@erp/engine';
import { useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { translationsApi, type TranslationRow } from '../../api/translations';
import { useShell } from '../../shell/context';
import './translations-messages';

const PAGE = 50;

export default function TranslationsScreen() {
  const { t } = useText();
  const { can, writable } = useShell();
  useDocumentTitle(t('translations.title'));
  const allowed = can('cfg.translations.read');
  const canWrite = writable && can('cfg.translations.update');
  const [table, setTable] = useState<string>('');
  const [language, setLanguage] = useState('ur');
  const [missingOnly, setMissingOnly] = useState(false);
  const [shown, setShown] = useState(PAGE);
  const tables = useQuery({ queryKey: ['cfg', 'translations', 'tables'], queryFn: ({ signal }) => translationsApi.tables(signal), enabled: allowed });
  const chosen = table || tables.data?.[0]?.code || '';
  const filters = { table: chosen, missing: missingOnly ? language : undefined, offset: 0, limit: shown };
  const rows = useQuery({ queryKey: ['cfg', 'translations', 'rows', filters], queryFn: ({ signal }) => translationsApi.rows(filters, signal), enabled: allowed && chosen !== '', placeholderData: (previous) => previous });
  if (!allowed) return <Banner tone="danger">{t('translations.denied')}</Banner>;
  const failure = tables.error ?? rows.error;
  const problem = failure instanceof ApiProblem ? failure : null;
  const options: Option[] = (tables.data ?? []).map((x) => ({ id: x.code, label: t('translations.table.option', { name: t(`translations.table.${x.code}` as MessageKey), missing: x.missing[language] ?? 0 }) }));
  const languages: Option[] = (rows.data?.languages ?? [language]).map((code) => ({ id: code, label: code === 'ur' ? t('translations.language.ur') : code }));
  return (
    <div className="erp-stack">
      <PageHeader title={t('translations.title')} />
      <p className="erp-muted">{t('translations.intro')}</p>
      {failure && (
        <ErrorPanel message={t('translations.loadError')} reference={problem?.reference ?? null}
          action={<Button variant="primary" onPress={() => { void tables.refetch(); void rows.refetch(); }}>{t('common.retry')}</Button>} />
      )}
      {tables.isPending && <Skeleton lines={6} />}
      {tables.data && (
        <>
          <div className="erp-settings-tools">
            <SelectField label={t('translations.table')} options={options} value={chosen} onChange={(v) => { setTable(v); setShown(PAGE); }} />
            <SelectField label={t('translations.language')} options={languages} value={language} onChange={(v) => { setLanguage(v); setShown(PAGE); }} />
            <SwitchField label={t('translations.missingOnly')} isSelected={missingOnly} onChange={(on) => { setMissingOnly(on); setShown(PAGE); }} />
          </div>
          {rows.isPending && <Skeleton lines={6} />}
          {rows.data && rows.data.rows.length === 0 && <EmptyState title={t('translations.empty')} />}
          {rows.data && rows.data.rows.length > 0 && (
            <>
              <ScrollRegion className="erp-table-scroll" label={t('translations.title')}>
                <table className="erp-table erp-table-stack" aria-label={t('translations.title')}>
                  <thead><tr>
                    <th scope="col">{t('translations.col.english')}</th><th scope="col">{t('translations.col.name')}</th>
                    <th scope="col"><span className="erp-visually-hidden">{t('translations.col.actions')}</span></th>
                  </tr></thead>
                  <tbody>
                    {rows.data.rows.map((row) => <Row key={`${chosen}:${language}:${row.id}:${row.rowVersion}`} table={chosen} language={language} row={row} canWrite={canWrite} />)}
                  </tbody>
                </table>
              </ScrollRegion>
              {rows.data.total > rows.data.rows.length && <Button variant="secondary" onPress={() => setShown((n) => Math.min(n + PAGE, 200))}>{t('translations.more', { shown: rows.data.rows.length, total: rows.data.total })}</Button>}
            </>
          )}
          {chosen !== '' && <Sheet table={chosen} canWrite={canWrite} />}
        </>
      )}
    </div>
  );
}

function Row({ table, language, row, canWrite }: { table: string; language: string; row: TranslationRow; canWrite: boolean }) {
  const { t, server } = useText();
  const toast = useToast();
  const queryClient = useQueryClient();
  const english = row.values.en ?? '';
  const [value, setValue] = useState(row.values[language] ?? '');
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const save = async () => {
    setError(null);
    setBusy(true);
    try {
      await translationsApi.save(table, row.id, { [language]: value }, row.rowVersion);
      toast.success(t('translations.saved'));
      await queryClient.invalidateQueries({ queryKey: ['cfg', 'translations'] });
    } catch (e) {
      setError(e instanceof ApiProblem ? (server(e.key) ?? t('translations.error')) : t('translations.error'));
    } finally {
      setBusy(false);
    }
  };
  return (
    <tr>
      <th scope="row" lang="en"><bdi>{english}</bdi></th>
      <td lang={language} dir={language === 'ur' ? 'rtl' : 'ltr'}>
        <TextField label={t('translations.name.aria', { name: english })} value={value} onChange={setValue} isReadOnly={!canWrite} maxLength={200} error={error} />
      </td>
      <td>
        {canWrite && (
          <Button variant="secondary" aria-label={t('translations.save.aria', { name: english })} isDisabled={busy || value === (row.values[language] ?? '')} onPress={() => { void save(); }}>
            {t('translations.save')}
          </Button>
        )}
      </td>
    </tr>
  );
}

function Sheet({ table, canWrite }: { table: string; canWrite: boolean }) {
  const { t, server } = useText();
  const queryClient = useQueryClient();
  const [file, setFile] = useState<File | null>(null);
  const [checked, setChecked] = useState<number | null>(null);
  const [done, setDone] = useState<number | null>(null);
  const [problems, setProblems] = useState<string[]>([]);
  const run = async (dryRun: boolean) => {
    if (!file) return;
    setProblems([]);
    setDone(null);
    try {
      const result = await translationsApi.importSheet(file, dryRun);
      if (dryRun) setChecked(result.changed);
      else {
        setChecked(null);
        setDone(result.changed);
        await queryClient.invalidateQueries({ queryKey: ['cfg', 'translations'] });
      }
    } catch (e) {
      setChecked(null);
      const rows = e instanceof ApiProblem && Array.isArray(e.extensions.problems) ? (e.extensions.problems as { row: number; error: string }[]) : [];
      setProblems(rows.length > 0
        ? rows.map((p) => t('translations.import.problem', { row: p.row, reason: server(p.error) ?? p.error }))
        : [e instanceof ApiProblem ? (server(e.key) ?? t('translations.error')) : t('translations.error')]);
    }
  };
  return (
    <section className="erp-stack" aria-labelledby="translations-sheet">
      <h2 id="translations-sheet" className="erp-h3">{t('translations.sheet')}</h2>
      <p className="erp-small erp-muted">{t('translations.sheet.intro')}</p>
      <div className="erp-row erp-wrap">
        <Button variant="secondary" onPress={() => { void translationsApi.exportSheet(table, 'xlsx'); }}>{t('translations.export.xlsx')}</Button>
        <Button variant="secondary" onPress={() => { void translationsApi.exportSheet(table, 'csv'); }}>{t('translations.export.csv')}</Button>
      </div>
      {canWrite && (
        <div className="erp-row erp-wrap">
          <label htmlFor="translations-file">{t('translations.import')}</label>
          <input id="translations-file" type="file" accept=".xlsx,.csv" onChange={(e) => { setFile(e.target.files?.[0] ?? null); setChecked(null); setDone(null); setProblems([]); }} />
          {file && <Button variant="secondary" onPress={() => { void run(true); }}>{t('translations.import.check')}</Button>}
          {file && checked !== null && checked > 0 && <Button variant="primary" onPress={() => { void run(false); }}>{t('translations.import.apply')}</Button>}
        </div>
      )}
      {checked !== null && <Banner tone="info">{t('translations.import.changes', { count: checked })}</Banner>}
      {done !== null && <Banner tone="success">{t('translations.import.done', { count: done })}</Banner>}
      {problems.length > 0 && <Banner tone="danger"><ul>{problems.map((p) => <li key={p}>{p}</li>)}</ul></Banner>}
    </section>
  );
}
