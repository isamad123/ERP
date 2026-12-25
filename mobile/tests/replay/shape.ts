// The frozen form of an answer (slice S1.76a Build item 3; FR-HRM-API-01, API-12, ROA-02): which fields it has, of which kind, and the words the app decides by. Two recordings of the same call are
// merged into one form, so only what does not vary from day to day is frozen; a newer server's answer is then held against it. Pure: unit tests in shape.test.ts.
//
// The form is JSON: "uuid", "instant", "date", "text", "number", "boolean" and "any" (seen as null, or varying) name a kind; "=word" is a fixed word; an object lists its fields, `name?` one that
// is not always there; an array holds the form of its items ([] when none was seen).
export type Shape = string | { [field: string]: Shape } | Shape[];

const KINDS: [string, RegExp][] = [
  ['uuid', /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i],
  ['instant', /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}(:\d{2}(\.\d+)?)?(Z|[+-]\d{2}:\d{2})$/],
  ['date', /^\d{4}-\d{2}-\d{2}$/],
];
/** The fields whose words the app branches on (docs/runbooks/mobile-api.md): their value is part of the contract, not only their kind. */
const WORDS = new Set(['title', 'outcome', 'errorCode', 'conflictRule', 'status', 'closureReason', 'result', 'exceptionKind', 'review', 'command', 'limit', 'deviceTrust']);
const isWord = (v: string) => /^[a-z][a-z0-9_]*(\.[a-z0-9_]+)*$/.test(v) && v.length <= 100;
const isObject = (v: unknown): v is Record<string, unknown> => typeof v === 'object' && v !== null && !Array.isArray(v);
const bare = (field: string) => field.replace(/\?$/, '');

/** The form of one answer. Inside a list no word is fixed: which items it holds is the day's business. */
export function shapeOf(value: unknown, field = '', inList = false): Shape {
  if (value === null || value === undefined) return 'any';
  if (Array.isArray(value)) return value.length === 0 ? [] : [value.map((v) => shapeOf(v, field, true)).reduce((a, b) => merge(a, b))];
  if (isObject(value)) return Object.fromEntries(Object.entries(value).map(([k, v]) => [k, shapeOf(v, k, inList)]));
  if (typeof value === 'number') return 'number';
  if (typeof value === 'boolean') return 'boolean';
  const text = String(value);
  if (!inList && WORDS.has(field) && isWord(text)) return `=${text}`;
  return KINDS.find(([, rule]) => rule.test(text))?.[0] ?? 'text';
}

/** What two answers to the same call have in common. */
export function merge(a: Shape, b: Shape): Shape {
  if (JSON.stringify(a) === JSON.stringify(b)) return a;
  if (Array.isArray(a) && Array.isArray(b)) {
    // Empty once, filled once: the items' form is known, that there are any is not promised.
    const [x, y] = [a[0], b[0]];
    return x === undefined || y === undefined ? ['any'] : [merge(x, y)];
  }
  if (isObject(a) && isObject(b)) {
    const out: Record<string, Shape> = {};
    const names = new Set([...Object.keys(a), ...Object.keys(b)].map(bare));
    const of = (s: Record<string, Shape>, name: string) => s[name] ?? s[`${name}?`];
    for (const name of names) {
      const [x, y] = [of(a as Record<string, Shape>, name), of(b as Record<string, Shape>, name)];
      const always = name in a && name in b;
      out[always ? name : `${name}?`] = x !== undefined && y !== undefined ? merge(x, y) : ((x ?? y) as Shape);
    }
    return out;
  }
  if (typeof a === 'string' && typeof b === 'string' && a !== 'any' && b !== 'any') {
    const text = (s: string) => s.startsWith('=') || s === 'text' || KINDS.some(([k]) => k === s);
    if (text(a) && text(b)) return 'text';
  }
  return 'any';
}

/** How the answer breaks the frozen form: each problem names the place. New fields are fine; a missing one, another kind, or another word is not. */
export function breaks(frozen: Shape, answer: unknown, at = '$'): string[] {
  if (frozen === 'any') return [];
  if (Array.isArray(frozen)) {
    if (!Array.isArray(answer)) return [`${at}: a list before, now ${kind(answer)}`];
    const item = frozen[0];
    if (item === undefined || item === 'any') return [];
    if (answer.length === 0) return [`${at}: held items before, now empty`];
    return answer.flatMap((v, i) => breaks(item, v, `${at}[${i}]`));
  }
  if (isObject(frozen)) {
    if (!isObject(answer)) return [`${at}: an object before, now ${kind(answer)}`];
    return Object.entries(frozen).flatMap(([name, form]) => {
      const key = bare(name);
      if (!(key in answer)) return name.endsWith('?') ? [] : [`${at}.${key}: gone`];
      return breaks(form as Shape, answer[key], `${at}.${key}`);
    });
  }
  if (frozen.startsWith('=')) return answer === frozen.slice(1) ? [] : [`${at}: "${frozen.slice(1)}" before, now ${JSON.stringify(answer)}`];
  const now = kind(answer);
  return now === frozen || (frozen === 'text' && typeof answer === 'string') ? [] : [`${at}: ${frozen} before, now ${now}`];
}

function kind(value: unknown): string {
  if (value === undefined) return 'nothing';
  if (value === null) return 'null';
  if (Array.isArray(value)) return 'a list';
  if (isObject(value)) return 'an object';
  if (typeof value !== 'string') return typeof value;
  return KINDS.find(([, rule]) => rule.test(value))?.[0] ?? 'text';
}
