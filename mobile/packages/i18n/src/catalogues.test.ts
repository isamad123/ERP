// S1.78c item 6 (CR-171): the shipped catalogue files. They are exactly the merge of the committed messages/*.json (shipped texts only, never customer data),
// English and Urdu hold the same keys, and the lookup reads them once installed (the Jest setup installs them as the app does at start).
import { readFileSync, readdirSync } from 'node:fs';
import { join } from 'node:path';
import { hasCatalogue, hasMessage, translate } from './index.ts';
import { catalogueFile } from './node.ts';

const messagesDir = join(__dirname, '..', 'messages');
function sources(language: 'en' | 'ur'): Record<string, string> {
  const out: Record<string, string> = {};
  for (const file of readdirSync(messagesDir).filter((f) => f.endsWith(`${language}.json`)).sort()) {
    for (const [k, v] of Object.entries(JSON.parse(readFileSync(join(messagesDir, file), 'utf8')) as Record<string, string>)) if (!k.startsWith('_')) out[k] = v;
  }
  return out;
}
const shipped = (language: 'en' | 'ur') => JSON.parse(readFileSync(catalogueFile(language), 'utf8')) as Record<string, string>;

describe('S1.78c shipped catalogue files', () => {
  it('each file is exactly the merge of the committed sources of its language', () => {
    expect(shipped('en')).toEqual(sources('en'));
    expect(shipped('ur')).toEqual(sources('ur'));
  });

  it('English and Urdu hold the same keys, every value a text', () => {
    expect(Object.keys(shipped('ur')).sort()).toEqual(Object.keys(shipped('en')).sort());
    for (const language of ['en', 'ur'] as const) for (const value of Object.values(shipped(language))) expect(typeof value).toBe('string');
  });

  it('once installed, the lookup reads the files (both languages, every key)', () => {
    expect(hasCatalogue('en') && hasCatalogue('ur')).toBe(true);
    const en = shipped('en');
    const ur = shipped('ur');
    for (const key of Object.keys(en)) {
      expect(hasMessage(key)).toBe(true);
      if (!/[{}]/.test(en[key] as string)) {
        expect(translate('en', key as never)).toBe(en[key]);
        expect(translate('ur', key as never)).toBe(ur[key]);
      }
    }
    expect(hasMessage('no.such.key')).toBe(false);
  });
});
