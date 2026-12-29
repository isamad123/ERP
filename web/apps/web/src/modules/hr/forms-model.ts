// Pure helpers of the form screens (slice S1.48b): names in the reader's language, a new block of each kind, moving blocks, and the answer of a block as the screen holds it.
import type { MessageKey } from '@erp/i18n';
import type { Answers, AnswerValue, BlockKind, FormBlock, FormSchema, Labels, Role } from '../../api/forms';

export const KINDS: readonly BlockKind[] = ['section', 'text', 'long_text', 'choice', 'multi_choice', 'yes_no', 'number', 'rating', 'competency'];

/** The text in the reader's language, else English, else any language that has one. */
export function labelIn(labels: Labels | undefined, locale: string): string {
  if (!labels) return '';
  return labels[locale] ?? labels.en ?? Object.values(labels).find((v) => v.length > 0) ?? '';
}

/** A short id that no other block of the form has. */
export function newBlockId(blocks: readonly FormBlock[], kind: BlockKind): string {
  const taken = new Set(blocks.map((b) => b.id));
  for (let n = blocks.length + 1; ; n++) {
    const id = `${kind}_${n}`;
    if (!taken.has(id)) return id;
  }
}

export function newBlock(blocks: readonly FormBlock[], kind: BlockKind, scaleCode?: string): FormBlock {
  const base: FormBlock = { id: newBlockId(blocks, kind), kind, label: { en: '' }, mandatory: false };
  if (kind === 'section') return { ...base, access: ['employee', 'manager', 'hr'] };
  if (kind === 'choice' || kind === 'multi_choice') return { ...base, options: [{ code: 'a', label: { en: '' } }, { code: 'b', label: { en: '' } }] };
  if (kind === 'rating') return { ...base, scale: scaleCode ?? null };
  if (kind === 'competency') return { ...base, scale: scaleCode ?? null, weight: 1 };
  return base;
}

export function move<T>(items: readonly T[], from: number, to: number): T[] {
  if (to < 0 || to >= items.length || from === to) return [...items];
  const copy = [...items];
  const [item] = copy.splice(from, 1);
  copy.splice(to, 0, item as T);
  return copy;
}

/** The schema as the server stores it: empty optional members left out, labels without empty languages. */
export function clean(schema: FormSchema): FormSchema {
  const labels = (l: Labels | undefined): Labels => Object.fromEntries(Object.entries(l ?? {}).filter(([, v]) => v.trim().length > 0));
  return {
    scales: schema.scales.map((s) => ({ ...s, name: labels(s.name) })),
    blocks: schema.blocks.map((b) => {
      const out: FormBlock = { id: b.id, kind: b.kind, label: labels(b.label), mandatory: b.mandatory === true };
      if (b.help && Object.keys(labels(b.help)).length > 0) out.help = labels(b.help);
      if (b.kind === 'section') out.access = b.access && b.access.length > 0 ? b.access : ['employee', 'manager', 'hr'];
      if (b.kind === 'rating' || b.kind === 'competency') out.scale = b.scale ?? null;
      if (b.kind === 'competency' && b.weight !== undefined && b.weight !== null && String(b.weight) !== '') out.weight = Number(b.weight);
      if (b.kind === 'number') {
        if (b.min !== undefined && b.min !== null && String(b.min) !== '') out.min = Number(b.min);
        if (b.max !== undefined && b.max !== null && String(b.max) !== '') out.max = Number(b.max);
      }
      if (b.kind === 'choice' || b.kind === 'multi_choice') out.options = (b.options ?? []).map((o) => ({ code: o.code, label: labels(o.label) }));
      return out;
    }),
  };
}

/** The competency answer as the screen edits it. */
export function competency(value: AnswerValue | undefined): { rating: number | null; comment: string } {
  if (value && typeof value === 'object' && !Array.isArray(value)) return { rating: typeof value.rating === 'number' ? value.rating : null, comment: value.comment ?? '' };
  return { rating: null, comment: '' };
}

/** Answers without empty entries, as the server wants them. */
export function compact(answers: Answers): Answers {
  return Object.fromEntries(Object.entries(answers).filter(([, v]) => {
    if (v === null || v === undefined || v === '') return false;
    if (Array.isArray(v)) return v.length > 0;
    if (typeof v === 'object') return (v.rating !== null && v.rating !== undefined) || !!v.comment?.trim(); // a comment typed before the mark is kept
    return true;
  }));
}

/** The required questions of a role without an answer (G30: a probation review is complete before its outcome is proposed; the server checks again). */
export const missing = (blocks: readonly FormBlock[], answers: Answers, role: Role): string[] => blocks
  .filter((b) => b.kind !== 'section' && b.mandatory && (b.access ?? [role]).includes(role))
  .filter((b) => { const v = compact({ [b.id]: answers[b.id] ?? null })[b.id]; return v === undefined || (b.kind === 'competency' && competency(v).rating === null); })
  .map((b) => b.id);

/** The text key of a response's status: a leaver's exit form has no sign-off, so a sent one was "sent to HR" and waits for nobody (S1.71c). */
export const responseStatusKey = (contextType: string, status: string): MessageKey =>
  (contextType === 'exit' && status === 'submitted' ? 'form.response.status.sent' : `form.response.status.${status}`) as MessageKey;
