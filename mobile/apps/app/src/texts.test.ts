// S1.78c item 6 (CR-171): the texts as files. Each test takes a fresh copy of the text store (the Jest setup installs the shipped catalogues for every other test).
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import type * as I18n from '@erp/mobile-i18n';
import type * as Texts from './texts';

type Fresh = { i18n: typeof I18n; texts: typeof Texts };
function fresh(): Fresh {
  let out: Fresh | undefined;
  jest.isolateModules(() => {
    // eslint-disable-next-line @typescript-eslint/no-require-imports -- a fresh module registry needs require (jest.isolateModules)
    out = { i18n: require('@erp/mobile-i18n') as typeof I18n, texts: require('./texts') as typeof Texts };
  });
  return out as Fresh;
}

const shipped = (language: 'en' | 'ur') => readFileSync(join(__dirname, '..', '..', '..', 'packages', 'i18n', 'src', 'generated', `${language}.catalog`), 'utf8');

function reader(files: Partial<Record<'en' | 'ur', string | Error>>) {
  const reads: string[] = [];
  const read = async (language: 'en' | 'ur') => {
    reads.push(language);
    const file = files[language];
    if (file === undefined || file instanceof Error) throw file ?? new Error('missing');
    return file;
  };
  return { read, reads };
}

describe('S1.78c texts as files (CR-171)', () => {
  it('before a catalogue is read there is no text; after start English and the chosen language are installed from the shipped files', async () => {
    const { i18n, texts } = fresh();
    expect(i18n.hasCatalogue('en')).toBe(false);
    expect(i18n.translate('en', 'push.default_title')).toBe('');
    const { read, reads } = reader({ en: shipped('en'), ur: shipped('ur') });
    await texts.loadTexts(read, 'ur');
    expect(reads).toEqual(['en', 'ur']);
    expect(i18n.translate('en', 'push.default_title')).toBe(JSON.parse(shipped('en'))['push.default_title']);
    expect(i18n.translate('ur', 'push.default_title')).toBe(JSON.parse(shipped('ur'))['push.default_title']);
    expect(i18n.hasMessage('push.default_title')).toBe(true);
  });

  it('English only reads one file; a language already read is never read again', async () => {
    const { texts } = fresh();
    const { read, reads } = reader({ en: shipped('en'), ur: shipped('ur') });
    await texts.loadTexts(read, 'en');
    await texts.loadTexts(read, 'en');
    expect(reads).toEqual(['en']);
    await texts.loadTexts(read, 'ur');
    await texts.loadTexts(read, 'ur');
    expect(reads).toEqual(['en', 'ur']);
  });

  it('two callers at once share one read', async () => {
    const { texts } = fresh();
    const { read, reads } = reader({ en: shipped('en') });
    await Promise.all([texts.loadCatalogue(read, 'en'), texts.loadCatalogue(read, 'en')]);
    expect(reads).toEqual(['en']);
  });

  it('an Urdu file that cannot be read leaves every text in English (never without text) and is tried again next time', async () => {
    const { i18n, texts } = fresh();
    const failing = reader({ en: shipped('en'), ur: new Error('unreadable') });
    await texts.loadTexts(failing.read, 'ur');
    expect(i18n.hasCatalogue('ur')).toBe(false);
    expect(i18n.translate('ur', 'push.default_title')).toBe(JSON.parse(shipped('en'))['push.default_title']);
    const working = reader({ en: shipped('en'), ur: shipped('ur') });
    await texts.loadTexts(working.read, 'ur');
    expect(working.reads).toEqual(['ur']);
    expect(i18n.hasCatalogue('ur')).toBe(true);
  });

  it('an English file that cannot be read is reported to the caller, and a broken file is never half installed', async () => {
    const { i18n, texts } = fresh();
    await expect(texts.loadTexts(reader({ en: new Error('unreadable') }).read, 'en')).rejects.toThrow('unreadable');
    await expect(texts.loadTexts(reader({ en: '["not", "an", "object"]' }).read, 'en')).rejects.toThrow('not an object of texts');
    await expect(texts.loadTexts(reader({ en: '{"a.key": 1}' }).read, 'en')).rejects.toThrow('a.key is not a text');
    expect(i18n.hasCatalogue('en')).toBe(false);
  });
});
