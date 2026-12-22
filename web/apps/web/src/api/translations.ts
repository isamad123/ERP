// Client of master data translation (slice S1.74c, FR-KRN-LOC-05; contract "Translations API"). The server checks every request again.
import { problemOf, requestJson, send } from './client';

export interface TranslationTable { code: string; rows: number; missing: Record<string, number> }
export interface TranslationRow { id: string; values: Record<string, string>; rowVersion: number }
export interface TranslationPage { languages: string[]; rows: TranslationRow[]; total: number }
export interface TranslationImport { changed: number }

const base = '/api/cfg/translations';

export const translationsApi = {
  tables: (signal?: AbortSignal) => requestJson<TranslationTable[]>('GET', `${base}/tables`, signal ? { signal } : {}),
  rows: (f: { table: string; missing?: string; offset: number; limit: number }, signal?: AbortSignal) => {
    const query = new URLSearchParams({ table: f.table, offset: String(f.offset), limit: String(f.limit) });
    if (f.missing) query.set('missing', f.missing);
    return requestJson<TranslationPage>('GET', `${base}/rows?${query.toString()}`, signal ? { signal } : {});
  },
  save: (table: string, id: string, values: Record<string, string>, rowVersion: number) =>
    requestJson<{ id: string }>('PUT', `${base}/rows/${id}?table=${encodeURIComponent(table)}`, { body: { values, rowVersion } }),
  /** Saves the sheet the browser keeps (never shown in the page). */
  exportSheet: async (table: string, format: 'xlsx' | 'csv'): Promise<void> => {
    const response = await send('GET', `${base}/export?${new URLSearchParams({ table, format }).toString()}`);
    if (!response.ok) throw await problemOf(response);
    const url = URL.createObjectURL(await response.blob());
    const link = document.createElement('a');
    link.href = url;
    link.download = `translations.${format}`;
    document.body.appendChild(link);
    link.click();
    link.remove();
    URL.revokeObjectURL(url);
  },
  importSheet: async (file: File, dryRun: boolean): Promise<TranslationImport> => {
    const form = new FormData();
    form.set('file', file, file.name);
    const response = await send('POST', `${base}/import?dryRun=${dryRun}`, { form });
    if (!response.ok) throw await problemOf(response);
    return (await response.json()) as TranslationImport;
  },
};
