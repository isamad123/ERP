// Settings beside each other (slice S1.74d2; FR-ADM-SET-05, FR-ADM-SET-09, R-2083): the company in hand and another one, or this environment and a settings file another one made. Nothing is written before a person
// chose the values and gave a reason; then each one is an ordinary change of that setting, with its rules, its history and, where asked for, its second administrator.
import { useState } from 'react';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, CheckboxField, Dialog, ScrollRegion, SelectField, TextField } from '@erp/ui';
import { useLocaleSettings, useText } from '@erp/i18n';
import { settingsApi, type SettingComparison, type SettingItem } from '../../api/settings';
import { companyName, useShell } from '../../shell/context';
import { useChangeText, useWords } from './settings-parts';
import { shortValue, titleOf } from './settings-model';

const BLOCKED = { unknown: 'settings.compare.blocked.unknown', stays: 'settings.compare.blocked.stays', layer: 'settings.compare.blocked.layer' } as const;

export function SettingsCompare({ settings, companyId, onClose }: { settings: SettingItem[]; companyId: string | null; onClose: () => void }) {
  const { t } = useText();
  const { locale, numbers } = useLocaleSettings();
  const { me, can, writable } = useShell();
  const words = useWords();
  const changeText = useChangeText();
  const queryClient = useQueryClient();
  const [chosen, setChosen] = useState<string[]>([]);
  const [reason, setReason] = useState('');
  const [results, setResults] = useState<{ key: string; text: string; ok: boolean }[]>([]);
  const compare = useMutation({ mutationFn: settingsApi.compare, onSuccess: () => { setChosen([]); setResults([]); } });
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
  const shown = (key: string, value: unknown) => { const s = of.get(key); return s ? shortValue(s, value, numbers, words) : JSON.stringify(value) ?? ''; };
  const here = companyId ? companyName(me.companies.find((c) => c.id === companyId) ?? null, locale) : t('settings.company.all');
  const others = me.companies.filter((c) => c.id !== companyId);
  const mayWrite = writable && can('cfg.setting_values.update');

  const save = async () => {
    const file = await settingsApi.file(companyId);
    const url = URL.createObjectURL(new Blob([JSON.stringify(file, null, 2)], { type: 'application/json' }));
    const link = document.createElement('a');
    link.href = url;
    link.download = `settings-${file.madeAt.slice(0, 10)}.json`;
    link.click();
    URL.revokeObjectURL(url);
  };
  const read = async (chosenFile: File) => {
    let file: unknown = null;
    try { file = JSON.parse(await chosenFile.text()); } catch { /* the server says that this is no settings file */ }
    compare.mutate({ companyId, file: file && typeof file === 'object' && !Array.isArray(file) ? file : { format: '', madeAt: '1970-01-01T00:00:00Z', environment: '', settings: [], checksum: '' } });
  };
  return (
    <Dialog drawer isOpen title={t('settings.compare.title', { name: here })} onOpenChange={(open) => { if (!open) onClose(); }}>
      {() => (
        <div className="erp-stack">
          <p>{t('settings.compare.note')}</p>
          {others.length > 0 && <SelectField label={t('settings.compare.company')} options={others.map((c) => ({ id: c.id, label: companyName(c, locale) }))} onChange={(id) => compare.mutate({ companyId, otherCompanyId: id })} />}
          <div className="erp-row erp-wrap">
            <label htmlFor="settings-file">{t('settings.compare.file')}</label>
            <input id="settings-file" type="file" accept=".json" onChange={(e) => { const f = e.target.files?.[0]; if (f) void read(f); }} />
            <Button variant="secondary" onPress={() => { void save(); }}>{t('settings.compare.export')}</Button>
          </div>
          {compare.isError && <Banner tone="danger">{changeText(compare.error)}</Banner>}
          {results.length > 0 && <Banner tone={results.every((r) => r.ok) ? 'success' : 'warning'}><ul>{results.map((r) => <li key={r.key}>{name(r.key)}: {r.text}</li>)}</ul></Banner>}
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
                        <td><bdi>{row.blocked === 'unknown' ? '–' : shown(row.key, row.value)}</bdi></td><td><bdi>{shown(row.key, row.other)}</bdi></td>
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
