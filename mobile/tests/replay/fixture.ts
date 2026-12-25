// The frozen calls of a mobile release (slice S1.76a Build item 3): one file per contract scenario, holding what the phone sent, step by step, and the form of each answer. Whatever differs
// between two runs (ids, tokens, dates, keys) is written as a reference to the step it came from, so the same calls can be made to another customer on another day:
//   {{env.login}}        a value of the run (login, password, code, host, installId, record)
//   {{s3.resultRef}}     a field of step 3's answer (or of the test's reply, for an `ask`); {{#s3.rowVersion}} keeps it a number; {{s0.yesterday|7}} its first 7 characters
//   {{s0.today+2d}}      a date so many days away; {{s0.serverNow+1500}} and {{now-60000}} an instant so many milliseconds away
//   {{key.1}}            an idempotency key, the same wherever the number is the same
import type { Shape } from './shape.ts';

export interface Ask {
  ask: Record<string, unknown>;
}

export interface Call {
  /** `console` is the vendor's lookup host. */
  host?: 'console';
  method: string;
  path: string;
  headers: Record<string, string>;
  /** JSON, or a file's bytes as `{ "gzip": base64 }`. */
  body?: unknown;
  answer: { status: number; headers: Record<string, string>; body?: Shape };
}

export type Step = Ask | Call;

export interface Fixture {
  scenario: string;
  /** `Api-Version` the calls name. */
  apiVersion: string;
  steps: Step[];
}

export const isAsk = (s: Step): s is Ask => 'ask' in s;

/** The request headers that belong to the contract. */
export const SENT = ['api-version', 'authorization', 'content-type', 'accept', 'accept-encoding', 'idempotency-key', 'x-captured-at', 'x-device-time', 'if-match', 'if-none-match', 'x-chunk-sha256'];

/** The answer headers the app reads: their value, or only that they are there. */
export function answerHeaders(headers: Record<string, string>): Record<string, string> {
  const out: Record<string, string> = {};
  if (headers['api-version']) out['api-version'] = headers['api-version'];
  if (headers['api-supported-versions']) out['api-supported-versions'] = '*';
  if (headers['content-type']) out['content-type'] = (headers['content-type'].split(';')[0] as string).trim();
  if (headers['idempotent-replayed']) out['idempotent-replayed'] = headers['idempotent-replayed'];
  for (const name of ['x-received-at', 'retry-after', 'etag']) if (headers[name]) out[name] = '*';
  return out;
}

const INSTANT = /^(\d{4}-\d{2}-\d{2})T\d{2}:\d{2}:\d{2}(\.\d+)?Z$/;
const DATE = /^\d{4}-\d{2}-\d{2}$/;
const DAY = 86_400_000;
const UUID = /[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}/gi;
/** A made-up id a scenario asks for because nobody has it: the same in every run. */
const isMadeUp = (uuid: string) => /-7000-8000-0{6}/.test(uuid);
/** How far from an instant the test named a time may lie and still be told from it (the phone's clock is set to the test's). */
const NEAR = 5 * 60_000;

/** Turns the values of a run into references. Sources are added in the order they appear; the first place a value was seen names it. */
export class Referrer {
  private readonly refs = new Map<string, string>();
  private readonly dates: [number, string][] = [];
  private readonly answeredDates: [number, string][] = [];
  private readonly instants: [number, string][] = [];
  private readonly numbers: { field: string; value: number; ref: string }[] = [];
  private readonly keys = new Map<string, number>();

  /** `told`: the test's own reply. Days and times are told from those; the server's answers name days only where the test named none. */
  source(name: string, value: unknown, told = false, field = ''): void {
    if (Array.isArray(value)) value.forEach((v, i) => this.source(`${name}.${i}`, v, told, field));
    else if (typeof value === 'object' && value !== null) for (const [k, v] of Object.entries(value)) this.source(name ? `${name}.${k}` : k, v, told, k);
    else if (typeof value === 'number') this.numbers.unshift({ field, value, ref: name });
    else if (typeof value === 'string') {
      if (DATE.test(value)) (told ? this.dates : this.answeredDates).push([Date.parse(value), name]);
      else if (told && !Number.isNaN(Date.parse(value)) && /^\d{4}-\d{2}-\d{2}T/.test(value)) this.instants.push([Date.parse(value), name]);
      if (value.length >= 8 && !this.refs.has(value) && !/^[a-z_.]+$|^[a-z]+\/[a-z0-9.+-]+$/.test(value)) this.refs.set(value, name);
    }
  }

  key(value: string): string {
    if (!this.keys.has(value)) this.keys.set(value, this.keys.size + 1);
    return `{{key.${this.keys.get(value)}}}`;
  }

  /** A text that was sent, at the machine time `now`. */
  text(value: string, now: number): string {
    if (INSTANT.test(value)) return this.instant(Date.parse(value), now);
    if (DATE.test(value)) return this.date(value, now);
    const whole = this.refs.get(value);
    if (whole) return `{{${whole}}}`;
    let out = value;
    for (const [known, ref] of [...this.refs].sort((a, b) => b[0].length - a[0].length)) {
      for (const form of new Set([known, encodeURIComponent(known)])) if (out.includes(form)) out = out.split(form).join(form === known ? `{{${ref}}}` : `{{%${ref}}}`);
    }
    out = out.replace(UUID, (u) => (isMadeUp(u) ? u : this.key(u)));
    return out.replace(/(?<![\w{.|-])\d{4}-\d{2}-\d{2}(?![\w-])/g, (d) => this.date(d, now)).replace(/(?<![\w{.|-])\d{4}-\d{2}(?![\w-])/g, (m) => {
      const found = [...this.refs].find(([v]) => v.startsWith(`${m}-`));
      return found ? `{{${found[1]}|7}}` : m;
    });
  }

  value(value: unknown, now: number, field = ''): unknown {
    if (typeof value === 'string') return this.text(value, now);
    if (typeof value === 'number') {
      const same = this.numbers.find((n) => n.value === value && (n.field === field || !Number.isInteger(value)));
      return same ? `{{#${same.ref}}}` : value;
    }
    if (Array.isArray(value)) return value.map((v) => this.value(v, now, field));
    if (typeof value === 'object' && value !== null) return Object.fromEntries(Object.entries(value).map(([k, v]) => [k, this.value(v, now, k)]));
    return value;
  }

  private instant(at: number, now: number): string {
    const near = this.instants.filter(([v]) => Math.abs(at - v) <= NEAR).sort((a, b) => Math.abs(at - a[0]) - Math.abs(at - b[0]))[0];
    const [base, name] = near ?? [now, 'now'];
    const by = Math.round((at - base) / 1000) * 1000;
    return `{{${name}${by < 0 ? '-' : '+'}${Math.abs(by)}}}`;
  }

  private date(value: string, now: number): string {
    if (this.dates.length === 0 && value === new Date(now).toISOString().slice(0, 10)) return '{{now|10}}';
    const at = Date.parse(value);
    const near = (this.dates.length > 0 ? this.dates : this.answeredDates).reduce<[number, string] | null>((best, d) => (!best || Math.abs(at - d[0]) < Math.abs(at - best[0]) ? d : best), null);
    if (!near) return value;
    const days = (at - near[0]) / DAY;
    return days === 0 ? `{{${near[1]}}}` : `{{${near[1]}${days < 0 ? '-' : '+'}${Math.abs(days)}d}}`;
  }
}

/** Puts the values of the current run in the place of the references. */
export function resolve(value: unknown, sources: Record<string, unknown>, now: number, newKey: () => string): unknown {
  const keys = (sources.key ??= {}) as Record<string, string>;
  const one = (expression: string): unknown => {
    const [, ref = '', shift, days, cut] = /^([\w.]+?)(?:([+-]\d+)(d)?)?(?:\|(\d+))?$/.exec(expression) ?? [];
    if (ref.startsWith('key.')) return (keys[ref.slice(4)] ??= newKey());
    const found = ref === 'now' ? new Date(now).toISOString() : ref.split('.').reduce<unknown>((v, part) => (v as Record<string, unknown> | undefined)?.[part], sources);
    if (found === undefined || found === null) throw new Error(`the frozen call needs {{${expression}}}, which this server's answers do not hold`);
    if (cut) return String(found).slice(0, Number(cut));
    if (shift === undefined) return found;
    const moved = new Date(Date.parse(String(found)) + Number(shift) * (days ? DAY : 1)).toISOString();
    return days ? moved.slice(0, 10) : moved;
  };
  if (typeof value === 'string') {
    const raw = /^\{\{#([^}]+)\}\}$/.exec(value);
    if (raw) return one(raw[1] as string);
    return value.replace(/\{\{(%?)([^}]+)\}\}/g, (_all, encoded: string, e: string) => (encoded ? encodeURIComponent(String(one(e))) : String(one(e))));
  }
  if (Array.isArray(value)) return value.map((v) => resolve(v, sources, now, newKey));
  if (typeof value === 'object' && value !== null) return Object.fromEntries(Object.entries(value).map(([k, v]) => [k, resolve(v, sources, now, newKey)]));
  return value;
}

/** Something of the day or of one customer that no step explains: such a call could not be made again tomorrow. */
export function unexplained(fixture: Fixture): string[] {
  const found: string[] = [];
  const look = (v: unknown, at: string): void => {
    if (typeof v === 'string') {
      const rest = v.replace(/\{\{[^}]*\}\}/g, '');
      const odd = /[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}|\d{4}-\d{2}(-\d{2})?(?!\d)|Bearer [\w-]+\./i.exec(rest);
      if (odd && !isMadeUp(odd[0])) found.push(`${at}: ${odd[0]}`);
    } else if (typeof v === 'object' && v !== null) for (const [k, x] of Object.entries(v)) if (k !== 'gzip') look(x, `${at}.${k}`);
  };
  fixture.steps.forEach((s, i) => (isAsk(s) ? look(s.ask, `step ${i} ask`) : look({ path: s.path, headers: s.headers, body: s.body }, `step ${i} ${s.method}`)));
  return found;
}
