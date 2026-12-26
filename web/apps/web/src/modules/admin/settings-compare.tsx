// Settings beside each other (slice S1.74d2; FR-ADM-SET-05, FR-ADM-SET-09, R-2083): the company in hand and another one, or this environment and a settings file another one made. Nothing is written before a person
// chose the values and gave a reason; then each one is an ordinary change of that setting, with its rules, its history and, where asked for, its second administrator.
import { useState } from 'react';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, CheckboxField, Dialog, ScrollRegion, SelectField, TextField } from '@erp/ui';
import { formatDateTime, useLocaleSettings, useText } from '@erp/i18n';
import { settingsApi, type SettingComparison, type SettingItem } from '../../api/settings';
import { companyName, useShell } from '../../shell/context';
import { useChangeText, useWords } from './settings-parts';
import { partingText, shortValue, titleOf } from './settings-model';

const BLOCKED = { unknown: 'settings.compare.blocked.unknown', stays: 'settings.compare.blocked.stays', layer: 'settings.compare.blocked.layer' } as const;

const NO_FILE = '{"format":"","madeAt":"1970-01-01T00:00:00Z","environment":"","settings":[],"checksum":""}';
type Source = { otherCompanyId: string } | { text: string };

/** Where and when a file was made, as it says itself; nothing when it does not say. */
function originOf(text: string): { environment: string; madeAt: string } | null {
  try {
    const { environment, madeAt } = JSON.parse(text) as { environment?: unknown; madeAt?: unknown };
    return typeof environment === 'string' && typeof madeAt === 'string' && !Number.isNaN(Date.parse(madeAt)) ? { environment, madeAt } : null;
  } catch { return null; }
}

export function SettingsCompare({ settings, companyId, onClose }: { settings: SettingItem[]; companyId: string | null; onClose: () => void }) {
  const { t } = useText();
  const { locale, numbers, timeZone } = useLocaleSettings();
  const { me, can, writable } = useShell();
  const words = useWords();
  const changeText = useChangeText();
  const queryClient = useQueryClient();
  const [chosen, setChosen] = useState<string[]>([]);
  const [reason, setReason] = useState('');
  const [results, setResults] = useState<{ key: string; text: string; ok: boolean }[]>([]);
  const compare = useMutation({
    mutationFn: (source: Source) => ('text' in source ? settingsApi.compareFile(companyId, source.text) : settingsApi.compare({ companyId, otherCompanyId: source.otherCompanyId })),
    onSuccess: () => { setChosen([]); setResults([]); },
  });
  const origin = compare.data && compare.variables && 'text' in compare.variables ? originOf(compare.variables.text) : null;
  const copy = useMutation({
    mutationFn: async (rows: SettingComparison[]) => {
      const done: typeof results = [];
      // One after the other: each is its own change, so a refused one does not take the others with it.
      for (const row of rows) {
        try {
          const answer = await settingsApi.set(row.key, { layer: companyId ? 'company' : 'tenant', scopeId: companyId }, row.other, reason.trim());
          done.push({ key: row.key, ok: true, text: t(answer?.outcome === 'pending' ? 'settings.saved.pending' : 'settings.saved') });
        } catch (error) {
          done.push({ key: row.key, ok: false, text: changeText(error) });
        }
      }
      return done;
    },
    onSuccess: (done) => { setResults(done); setChosen([]); void queryClient.invalidateQueries({ queryKey: ['cfg'] }); },
  });
  const of = new Map(settings.map((s) => [s.key, s]));
  const name = (key: string) => { const s = of.get(key); return s ? titleOf(s, locale) : key; };
  const shown = (key: string, value: unknown, beside: unknown) => {
    const s = of.get(key);
    if (typeof value !== 'string' || value.length <= 60) return <bdi>{s ? shortValue(s, value, numbers, words) : JSON.stringify(value) ?? ''}</bdi>;
    return <details><summary><bdi>{partingText(value, beside)}</bdi></summary><p className="erp-pre-line"><bdi>{value}</bdi></p></details>;
  };
  const here = companyId ? companyName(me.companies.find((c) => c.id === companyId) ?? null, locale) : t('settings.company.all');
  const others = me.companies.filter((c) => c.id !== companyId);
  const mayWrite = writable && can('cfg.setting_values.update');

  const save = useMutation({
    mutationFn: async () => {
      const text = await settingsApi.file(companyId);
      const url = URL.createObjectURL(new Blob([text], { type: 'application/json' }));
      const link = document.createElement('a');
      link.href = url;
      link.download = `settings-${originOf(text)?.madeAt.slice(0, 10) ?? ''}.json`;
      link.click();
      URL.revokeObjectURL(url);
    },
  });
  const read = async (chosenFile: File) => {
    const text = await chosenFile.text();
    let file: unknown = null;
    try { file = JSON.parse(text); } catch { /* the server says that this is no settings file */ }
    compare.mutate({ text: file && typeof file === 'object' && !Array.isArray(file) ? text : NO_FILE });
  };
  return (
    <Dialog drawer isOpen title={t('settings.compare.title', { name: here })} onOpenChange={(open) => { if (!open) onClose(); }}>
      {() => (
        <div className="erp-stack">
          <p>{t('settings.compare.note')}</p>
          {others.length > 0 && <SelectField label={t('settings.compare.company')} options={others.map((c) => ({ id: c.id, label: companyName(c, locale) }))} onChange={(id) => compare.mutate({ otherCompanyId: id })} />}
          <div className="erp-row erp-wrap">
            <label htmlFor="settings-file">{t('settings.compare.file')}</label>
            <input id="settings-file" type="file" accept=".json" onChange={(e) => { const f = e.target.files?.[0]; if (f) void read(f); }} />
            <Button variant="secondary" isPending={save.isPending} onPress={() => save.mutate()}>{t('settings.compare.export')}</Button>
          </div>
          {save.isError && <Banner tone="danger">{changeText(save.error)}</Banner>}
          {compare.isError && <Banner tone="danger">{changeText(compare.error)}</Banner>}
          {results.length > 0 && <Banner tone={results.every((r) => r.ok) ? 'success' : 'warning'}><ul>{results.map((r) => <li key={r.key}>{name(r.key)}: {r.text}</li>)}</ul></Banner>}
          {origin && <p>{t('settings.compare.origin', { environment: origin.environment, when: formatDateTime(origin.madeAt, locale === 'ur' ? 'ur' : 'en', timeZone, numbers) })}</p>}
          {compare.data?.length === 0 && <p role="status">{t('settings.compare.same')}</p>}
          {compare.data && compare.data.length > 0 && (
            <>
              <ScrollRegion className="erp-table-scroll" label={t('settings.compare.differences')}>
                <table className="erp-table erp-table-stack" aria-label={t('settings.compare.differences')}>
                  <thead><tr><th scope="col">{t('settings.compare.setting')}</th><th scope="col">{here}</th><th scope="col">{t('settings.compare.other')}</th></tr></thead>
                  <tbody>
                    {compare.data.map((row) => (
                      <tr key={row.key}>
                        <th scope="row">
                          {row.canCopy && mayWrite
                            ? <CheckboxField label={name(row.key)} isSelected={chosen.includes(row.key)} onChange={(on) => setChosen(on ? [...chosen, row.key] : chosen.filter((k) => k !== row.key))} />
                            : name(row.key)}
                          {row.blocked && <p className="erp-small erp-muted">{t(BLOCKED[row.blocked])}</p>}
                        </th>
                        <td>{row.blocked === 'unknown' ? '–' : shown(row.key, row.value, row.other)}</td><td>{shown(row.key, row.other, row.value)}</td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </ScrollRegion>
              {mayWrite && (
                <>
                  <TextField label={t('settings.editor.reason')} help={t('settings.editor.reason.help')} value={reason} onChange={setReason} isRequired />
                  <div><Button variant="primary" isPending={copy.isPending} isDisabled={chosen.length === 0 || reason.trim() === ''} onPress={() => copy.mutate(compare.data.filter((r) => chosen.includes(r.key)))}>{t('settings.compare.copy', { count: chosen.length })}</Button></div>
                </>
              )}
            </>
          )}
        </div>
      )}
    </Dialog>
  );
}
