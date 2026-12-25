// The phone's English texts, as the Sync status screen looks them up (`hasMessage(reason)`): a refusal the matrix produces must have words of its own there, not the general sentence.
import { readdirSync, readFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

/** A file named from this folder. */
export const fromHere = (path: string): string => join(dirname(fileURLToPath(import.meta.url)), path);

const folder = fromHere('../../packages/i18n/messages');
const keys = new Set(readdirSync(folder).filter((f) => f.endsWith('.en.json')).flatMap((f) => Object.keys(JSON.parse(readFileSync(join(folder, f), 'utf8')) as object)));

export const hasText = (key: string): boolean => keys.has(key);
