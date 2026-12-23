// Pure rules of the announcement, poll and survey screens (slice S1.72f): the plain text of an announcement and the small HTML the server keeps, dates as moments in the
// person's time zone, and the request bodies of the forms. The server checks everything again.
import { parseAbsolute, parseDate, toZoned } from '@internationalized/date';
import type { Question, RuleConditions } from '../../api/engagement';

const escape = (text: string) => text.replaceAll('&', '&amp;').replaceAll('<', '&lt;').replaceAll('>', '&gt;');

/** Blank lines separate paragraphs, a single line break stays a break. */
export function toBody(text: string): string {
  return text.replaceAll('\r\n', '\n').split(/\n{2,}/).map((block) => block.trim()).filter(Boolean).map((block) => `<p>${escape(block).replaceAll('\n', '<br>')}</p>`).join('');
}

/** The body of a draft as plain text again. `formatted` says that it holds formatting this editor cannot keep. */
export function fromBody(html: string): { text: string; formatted: boolean } {
  const doc = new DOMParser().parseFromString(`<body>${html}</body>`, 'text/html');
  let formatted = false;
  const read = (node: Node): string => {
    if (node.nodeType === 3) return node.textContent ?? '';
    if (node.nodeType !== 1) return '';
    const tag = (node as Element).tagName.toLowerCase();
    const inner = Array.from(node.childNodes).map(read).join('');
    if (tag === 'br') return '\n';
    if (tag === 'p') return `${inner}\n\n`;
    formatted = true;
    if (tag === 'li') return `- ${inner}\n`;
    return tag === 'ul' || tag === 'ol' || tag === 'h3' || tag === 'h4' ? `${inner}\n` : inner;
  };
  const text = Array.from(doc.body.childNodes).map(read).join('').replace(/\n{3,}/g, '\n\n').trim();
  return { text, formatted };
}

/** The moment a chosen day starts, or (`end`) the moment it is over, in the time zone. */
export function dayMoment(day: string | null, timeZone: string, end = false): string | null {
  if (!day) return null;
  const date = end ? parseDate(day).add({ days: 1 }) : parseDate(day);
  return toZoned(date, timeZone).toDate().toISOString();
}

/** The day a moment falls on; a moment that ends a day (`end`) belongs to the day before. */
export function momentDay(at: string | null, timeZone: string, end = false): string | null {
  if (!at) return null;
  const zoned = parseAbsolute(at, timeZone);
  const moment = end ? zoned.subtract({ milliseconds: 1 }) : zoned;
  return `${moment.year}-${String(moment.month).padStart(2, '0')}-${String(moment.day).padStart(2, '0')}`;
}

export interface DraftQuestion { text: string; type: Question['type']; options: string[] }

export const newQuestion = (): DraftQuestion => ({ text: '', type: 'rating', options: ['', ''] });

export const filled = (values: readonly string[]) => values.map((v) => v.trim()).filter(Boolean);
export const choicesOf = (values: readonly string[]) => filled(values).map((text, i) => ({ code: `o${i + 1}`, text }));

export function questionsOf(drafts: readonly DraftQuestion[]): Question[] {
  return drafts.map((q, i) => ({ code: `q${i + 1}`, text: q.text.trim(), type: q.type, ...(q.type === 'choice' ? { options: choicesOf(q.options) } : {}) }));
}

export const draftsReady = (drafts: readonly DraftQuestion[]) => drafts.length > 0 && drafts.every((q) => q.text.trim() !== '' && (q.type !== 'choice' || filled(q.options).length >= 2));

/** `{}` is everybody; a rule is sent only when it has a condition. */
export const audienceOf = (conditions: RuleConditions['conditions']): RuleConditions => (conditions && conditions.length > 0 ? { conditions } : {});

/** The answers of a sheet: every rating and choice question answered, free text optional (the server's rule). */
export function sheetReady(questions: readonly Question[], answers: Readonly<Record<string, number | string>>): boolean {
  return questions.every((q) => q.type === 'text' || answers[q.code] !== undefined);
}

export function sheetBody(questions: readonly Question[], answers: Readonly<Record<string, number | string>>): Record<string, number | string> {
  const body: Record<string, number | string> = {};
  for (const q of questions) {
    const v = answers[q.code];
    if (v !== undefined && !(typeof v === 'string' && v.trim() === '')) body[q.code] = v;
  }
  return body;
}
