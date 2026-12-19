import type { MessageKey } from './generated/keys.g.ts';

export type { MessageKey };
export type Language = 'en' | 'ur';

/**
 * The texts of each language (S1.78c item 6, CR-171). They are not compiled into the app: the build ships `en.catalog` and `ur.catalog` (scripts/catalogues.mjs) as
 * asset files, the app reads them at start and installs them here before its first screen (`apps/app/src/texts.ts`); tests install them from the same files
 * (`installShippedCatalogues` in `./node.ts`). Shipped texts only: a catalogue never holds customer data.
 */
type Catalogue = Readonly<Record<string, string>>;
const catalogues: Partial<Record<Language, Catalogue>> = {};

/** Installs the texts of one language, read from its shipped catalogue file. Anything that is not an object of texts is refused (a broken file is never half used). */
export function installCatalogue(language: Language, texts: unknown): void {
  if (texts === null || typeof texts !== 'object' || Array.isArray(texts)) throw new Error(`catalogue ${language}: not an object of texts`);
  const checked: Record<string, string> = {};
  for (const [key, value] of Object.entries(texts as Record<string, unknown>)) {
    if (typeof value !== 'string') throw new Error(`catalogue ${language}: ${key} is not a text`);
    checked[key] = value;
  }
  catalogues[language] = Object.freeze(checked);
}

/** Whether the texts of this language have been installed. */
export function hasCatalogue(language: Language): boolean {
  return catalogues[language] !== undefined;
}

/** The plural category of a whole number in the two shipped languages (both have `one` and `other`; `=n` forms are matched first by the formatter). */
function pluralCategory(n: number): 'one' | 'other' {
  return n === 1 ? 'one' : 'other';
}

/** Index of the brace that closes the one opened at `start` (-1 when it never closes). */
function closing(text: string, start: number): number {
  let depth = 0;
  for (let i = start; i < text.length; i++) {
    if (text[i] === '{') depth += 1;
    else if (text[i] === '}') {
      depth -= 1;
      if (depth === 0) return i;
    }
  }
  return -1;
}

/**
 * The ICU subset the catalogues use (the completeness gate compares the same forms): `{name}`, `{n, plural, =0 {…} one {…} other {…}}` with `#` for the number, and
 * `{x, select, a {…} other {…}}`. Anything it cannot read is left as written, never dropped.
 */
export function format(text: string, values: Record<string, string | number> = {}): string {
  let out = '';
  let i = 0;
  while (i < text.length) {
    const ch = text[i] as string;
    if (ch !== '{') {
      out += ch;
      i += 1;
      continue;
    }
    const end = closing(text, i);
    if (end < 0) return out + text.slice(i);
    const inner = text.slice(i + 1, end);
    const head = /^(\w+)\s*(?:,\s*(plural|select)\s*,\s*([\s\S]*))?$/.exec(inner);
    if (!head) {
      out += text.slice(i, end + 1);
    } else if (head[2] === undefined) {
      const name = head[1] as string;
      out += name in values ? String(values[name]) : text.slice(i, end + 1);
    } else {
      const name = head[1] as string;
      const raw = values[name];
      const forms = new Map<string, string>();
      const body = head[3] as string;
      let j = 0;
      while (j < body.length) {
        const m = /^\s*(=?\w+)\s*\{/.exec(body.slice(j));
        if (!m) break;
        const open = j + m[0].length - 1;
        const close = closing(body, open);
        if (close < 0) break;
        forms.set(m[1] as string, body.slice(open + 1, close));
        j = close + 1;
      }
      let chosen: string | undefined;
      if (head[2] === 'plural') {
        const n = typeof raw === 'number' ? raw : Number(raw);
        chosen = forms.get(`=${n}`) ?? forms.get(pluralCategory(n)) ?? forms.get('other');
        out += chosen === undefined ? text.slice(i, end + 1) : format(chosen.replace(/#/g, String(n)), values);
      } else {
        chosen = forms.get(String(raw)) ?? forms.get('other');
        out += chosen === undefined ? text.slice(i, end + 1) : format(chosen, values);
      }
    }
    i = end + 1;
  }
  return out;
}

/**
 * Looks a text up. A key missing in the chosen language falls back to English, never to the key. Placeholders, plural and select forms are filled by `format`.
 */
export function translate(language: Language, key: MessageKey, values: Record<string, string | number> = {}): string {
  const text = catalogues[language]?.[key] ?? catalogues.en?.[key] ?? '';
  return format(text, values);
}

/** Right-to-left languages mirror the layout. */
export const isRtl = (language: Language): boolean => language === 'ur';

/** Whether a text exists for this key (server error codes are shown only when the app has a text for them). */
export function hasMessage(key: string): key is MessageKey {
  const en = catalogues.en;
  return en !== undefined && Object.prototype.hasOwnProperty.call(en, key);
}

const LOCALE: Record<Language, string> = { en: 'en-PK', ur: 'ur-PK' };

/** Numbers, dates and times through one place (MUX-07): the phone's `Intl`, in the person's language. Money is never a `number`: it goes through `formatMoney` (S1.68d). */
export function formatNumber(language: Language, value: number): string {
  return new Intl.NumberFormat(LOCALE[language]).format(value);
}

/**
 * An exact decimal amount (`"50000.0000"`, as the server sends money, S1.68d) in the person's language, never through a floating-point value: the whole part is grouped by the phone's
 * `Intl` (exact up to 15 digits, longer parts are shown as written), the fraction keeps every digit it has with at least two. The currency code goes first. Unreadable text is returned as written.
 */
export function formatMoney(language: Language, amount: string, currency: string | null = null): string {
  const m = /^(-?)(\d+)(?:\.(\d+))?$/.exec(amount.trim());
  if (!m) return amount;
  const nf = new Intl.NumberFormat(LOCALE[language], { useGrouping: true, maximumFractionDigits: 0 });
  const whole = (m[2] as string).replace(/^0+(?=\d)/, '');
  const grouped = whole.length <= 15 ? nf.format(Number(whole)) : whole;
  let fraction = (m[3] ?? '').replace(/0+$/, '');
  if (fraction.length < 2) fraction = fraction.padEnd(2, '0');
  const digit = (d: string) => nf.format(Number(d));
  const separator = new Intl.NumberFormat(LOCALE[language], { minimumFractionDigits: 1 }).formatToParts(1.5).find((p) => p.type === 'decimal')?.value ?? '.';
  const text = `${m[1] === '-' && /[1-9]/.test(whole + fraction) ? '-' : ''}${grouped}${separator}${[...fraction].map(digit).join('')}`;
  return currency ? `${currency} ${text}` : text;
}

export function formatDateTime(language: Language, value: Date, timeZone: string): string {
  return new Intl.DateTimeFormat(LOCALE[language], { dateStyle: 'medium', timeStyle: 'short', timeZone }).format(value);
}

/** A time of day (S1.68a: punches, first in, last out) in the company's time zone. */
export function formatTime(language: Language, value: Date, timeZone: string): string {
  return new Intl.DateTimeFormat(LOCALE[language], { timeStyle: 'short', timeZone }).format(value);
}

/** A business date (`yyyy-MM-dd`, no time zone of its own) as the person reads it; `weekday` adds the day's name. Unreadable text is returned as written. */
export function formatDay(language: Language, isoDate: string, weekday = false): string {
  const m = /^(\d{4})-(\d{2})-(\d{2})$/.exec(isoDate);
  if (!m) return isoDate;
  const value = new Date(Date.UTC(Number(m[1]), Number(m[2]) - 1, Number(m[3])));
  return new Intl.DateTimeFormat(LOCALE[language], weekday ? { dateStyle: 'full', timeZone: 'UTC' } : { dateStyle: 'medium', timeZone: 'UTC' }).format(value);
}

/** A month (`yyyy-MM`) as a title. */
export function formatMonth(language: Language, month: string): string {
  const m = /^(\d{4})-(\d{2})$/.exec(month);
  if (!m) return month;
  return new Intl.DateTimeFormat(LOCALE[language], { year: 'numeric', month: 'long', timeZone: 'UTC' }).format(new Date(Date.UTC(Number(m[1]), Number(m[2]) - 1, 1)));
}
