#!/usr/bin/env node
// Writes the product's shipped texts next to the built application as shipped-texts.json (slice S1.19c, CR-127, Build items 10 and 11).
// The API host reads it to check a customer's reworded text against the shipped one (same placeholders, plural and select forms) and to list
// the shipped texts on the Languages screen. It is never served to the browser as a catalogue (the shell loads only the customer's overrides).
// Catalogues: web = packages/i18n/messages/*.{en,ur}.json (core and every lazy screen file), server = the collected server texts,
// label = entity, field and option labels (English from web/generated/labels, Urdu from packages/i18n/labels). Keys starting with "_" are notes.
import { readdirSync, readFileSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
const web = join(here, '..', '..', '..');
const out = join(here, '..', process.argv[2] ?? 'dist');
const i18n = join(web, 'packages', 'i18n');

const read = (file) => JSON.parse(readFileSync(file, 'utf8'));
const texts = (data) => Object.fromEntries(Object.entries(data).filter(([k, v]) => !k.startsWith('_') && typeof v === 'string'));
const merge = (target, data, label) => {
  for (const [k, v] of Object.entries(texts(data))) {
    if (k in target && target[k] !== v) throw new Error(`${label}: key ${k} has two different texts`);
    target[k] = v;
  }
};
const files = (dir, pattern) => readdirSync(dir).filter((f) => pattern.test(f)).sort().map((f) => join(dir, f));

const result = { web: { en: {}, ur: {} }, server: { en: {}, ur: {} }, label: { en: {}, ur: {} } };
for (const lang of ['en', 'ur']) {
  for (const file of files(join(i18n, 'messages'), new RegExp(`(^|\\.)${lang}\\.json$`))) merge(result.web[lang], read(file), file);
  for (const name of ['server', 'modules']) merge(result.server[lang], read(join(i18n, 'src', 'generated', `${name}.${lang}.json`)), name);
}
for (const file of files(join(web, 'generated', 'labels'), /\.en\.json$/)) merge(result.label.en, read(file), file);
for (const file of files(join(i18n, 'labels'), /\.ur\.json$/)) merge(result.label.ur, read(file), file);
// A column every table has stands once in the Urdu file, as columns.<name>: here it is the shipped text of each table's own key (S1.99, as in packages/engine/src/labels.ts).
const { en: english, ur: urdu } = result.label;
for (const key of Object.keys(english)) if (key.startsWith('fields.') && !(key in urdu)) { const common = urdu[`columns.${key.slice(key.lastIndexOf('.') + 1)}`]; if (common) urdu[key] = common; }
result.label.ur = Object.fromEntries(Object.entries(urdu).filter(([k]) => !k.startsWith('columns.')));

writeFileSync(join(out, 'shipped-texts.json'), JSON.stringify(result));
const counts = Object.entries(result).map(([c, l]) => `${c} ${Object.keys(l.en).length}/${Object.keys(l.ur).length}`).join(', ');
console.log(`shipped-texts.json: ${counts}`);
