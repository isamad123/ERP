// Client of the customer's text overrides (slice S1.19c, CR-127; contract "Text overrides API"). The server checks every request again and
// refuses a text that loses a placeholder; the screen shows its answers as confirmed, never assumed (spec 13 STA-06).
import { problemOf, requestJson, send } from './client';

export type TextCatalogue = 'web' | 'server' | 'label';
export interface TextLanguageValue { shipped: string | null; override: string | null; reviewedOn: string | null; rowVersion: number | null }
export interface TextEntry { catalogue: TextCatalogue; key: string; en: TextLanguageValue; ur: TextLanguageValue }
export interface TextPage { items: TextEntry[]; total: number; offset: number }
export interface TextCount { catalogue: TextCatalogue; shipped: number; overriddenEn: number; overriddenUr: number; reviewedUr: number }
export interface TextWrite { catalogue: TextCatalogue; key: string; texts: { en?: string | null; ur?: string | null }; reviewedOn?: string | null; reason?: string | null }
/** The entry after the change, or the request that holds it for a second person (answered 202). */
export interface TextResult { entry: TextEntry | null; requestId: string | null }
export interface ImportResult { changed: number; unchanged: number; held: boolean; requestId: string | null; dryRun: boolean }

const base = '/api/cfg/texts';

function query(values: Record<string, string | number | boolean | undefined | null>): string {
  const params = new URLSearchParams();
  for (const [name, value] of Object.entries(values)) if (value !== undefined && value !== null && value !== '' && value !== false) params.set(name, String(value));
  const text = params.toString();
  return text ? `?${text}` : '';
}

const answer = (body: unknown): TextResult => {
  const o = body as { entry?: TextEntry | null; requestId?: string | null };
  return { entry: o.entry ?? null, requestId: o.requestId ?? null };
};

export const textsApi = {
  list: (f: { catalogue?: string; search?: string; overriddenOnly?: boolean; offset?: number; limit?: number }, signal?: AbortSignal) =>
    requestJson<TextPage>('GET', `${base}${query(f)}`, signal ? { signal } : {}),
  counts: () => requestJson<{ items: TextCount[] }>('GET', `${base}/counts`),
  save: async (body: TextWrite) => answer(await requestJson<unknown>('PUT', base, { body })),
  reset: async (catalogue: TextCatalogue, key: string, reason?: string) => answer(await requestJson<unknown>('POST', `${base}/reset`, { body: { catalogue, key, reason: reason ?? null } })),
  /** Saves the sheet the browser keeps (never shown in the page). */
  exportSheet: async (format: 'xlsx' | 'csv', overriddenOnly: boolean): Promise<void> => {
    const response = await send('GET', `${base}/export${query({ format, overriddenOnly })}`);
    if (!response.ok) throw await problemOf(response);
    const url = URL.createObjectURL(await response.blob());
    const link = document.createElement('a');
    link.href = url;
    link.download = `texts.${format}`;
    document.body.appendChild(link);
    link.click();
    link.remove();
    URL.revokeObjectURL(url);
  },
  importSheet: async (file: File, dryRun: boolean): Promise<ImportResult> => {
    const form = new FormData();
    form.set('file', file, file.name);
    const response = await send('POST', `${base}/import${query({ dryRun })}`, { form });
    if (!response.ok) throw await problemOf(response);
    return (await response.json()) as ImportResult;
  },
};
