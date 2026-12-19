// The app's texts as files (S1.78c item 6, CR-171). The English and Urdu catalogues are not compiled into the Hermes bundle: the build ships them as asset files
// (`@erp/mobile-i18n` generated `en.catalog`, `ur.catalog`; Metro treats `.catalog` as an asset, metro.config.js) and the app reads one when it is first needed and
// keeps it in memory. English is read before the first screen (it is every text's fallback), the person's language next; a later switch of language reads that file
// first. The files hold shipped texts only, never customer data; the copy expo-asset may leave in the app's cache is the same shipped file.
import { hasCatalogue, installCatalogue } from '@erp/mobile-i18n';
import type { Language } from '@erp/mobile-i18n';

/** Reads one shipped catalogue's text (the phone: expo-asset and expo-file-system, `texts-phone.ts`; tests: a fake). */
export type CatalogueReader = (language: Language) => Promise<string>;

const pending = new Map<Language, Promise<void>>();

/** Installs one language's texts once; a failed read is forgotten so the next call tries again. */
export function loadCatalogue(read: CatalogueReader, language: Language): Promise<void> {
  if (hasCatalogue(language)) return Promise.resolve();
  let running = pending.get(language);
  if (!running) {
    running = read(language)
      .then((text) => installCatalogue(language, JSON.parse(text)))
      .finally(() => pending.delete(language));
    pending.set(language, running);
  }
  return running;
}

/**
 * English first (every text falls back to it), then the chosen language. Urdu that cannot be read leaves the app in English (each text falls back), never without text;
 * English that cannot be read is an error of the package itself and is reported to the caller.
 */
export async function loadTexts(read: CatalogueReader, language: Language): Promise<void> {
  await loadCatalogue(read, 'en');
  if (language !== 'en') await loadCatalogue(read, language).catch(() => undefined);
}
