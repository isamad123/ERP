// What a page does with the answer to a change (slice S1.97, R-3080 to R-3090; the rule of R-2810). One place, so that none of it can be forgotten: the words of a refusal; no clear answer is "not known"; the page is
// read again before a second press is possible; a dialog does not go while its change is on the way; and what somebody else changed meanwhile is said beside what was typed.
import { useRef, useState } from 'react';
import { Banner } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { ApiProblem, CANCELLED, unclear } from '../api/client';
import './answer-messages';

/** The texts a page has of its own for a refusal (`<page>.err.<key>`). */
export type OwnTexts = 'inc' | 'ben' | 'fund' | 'tel';

/**
 * The words of an answer that is no yes. A text of the page itself first, but only when there is one (asking for a text that does not exist throws, R-3080); then the reasons of the refused fields; then the server's text
 * for the key; then the plain sentence of the page.
 */
export function useAnswerWords(other: string, own?: OwnTexts): (error: unknown) => string {
  const { t, has, server } = useText();
  const mine = (key: string) => { const text = `${own}.err.${key}`; return own && has(text) ? t(text as MessageKey) : null; };
  return (error) => {
    if (error instanceof ApiProblem && error.key === CANCELLED) return t(CANCELLED);
    if (unclear(error)) return t('ans.unsure');
    const { key, fieldErrors, errors } = error as ApiProblem;
    const fields = [...new Set([...Object.values(fieldErrors).flat(), ...errors])].map((k) => mine(k) ?? server(k)).filter(Boolean);
    return mine(key) ?? (fields.length > 0 ? fields.join(' ') : server(key)) ?? other;
  };
}

/** Whether the page behind may show something that no longer stands: no clear answer, or a refusal about the record itself and not about a field. */
const mayHaveMoved = (error: unknown): boolean => unclear(error)
  || (error instanceof ApiProblem && (error.status === 404 || error.status === 409 || (error.status === 400 && Object.keys(error.fieldErrors).length === 0)));

export interface Change {
  problem: string | null;
  /** From the press until the answer is dealt with, the reading of the page included. A dialog neither closes nor sends again meanwhile. */
  busy: boolean;
  clear: () => void;
  run: <T>(send: () => Promise<T>, done: (answer: T) => unknown) => Promise<void>;
}

/** Sends one change at a time. `reread` reads the page again; the button is free again only when that is through (R-3083). */
export function useChange(words: (error: unknown) => string, reread: () => Promise<unknown>): Change {
  const [problem, setProblem] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const running = useRef(false);
  return {
    problem, busy, clear: () => setProblem(null),
    run: async (send, done) => {
      if (running.current) return;
      running.current = true;
      setProblem(null);
      setBusy(true);
      try {
        let answer;
        try { answer = await send(); } catch (error) {
          setProblem(words(error));
          if (mayHaveMoved(error)) await reread().catch(() => undefined);
          return;
        }
        await done(answer);
      } finally {
        running.current = false;
        setBusy(false);
      }
    },
  };
}

/** Said above what is on show when the last reading failed. */
export function StaleNote({ query }: { query: { isError: boolean } }) {
  const { t } = useText();
  return query.isError ? <Banner tone="warning">{t('ans.stale')}</Banner> : null;
}

/** One value of the record: its name, as it stood when the form was filled, as typed, and as it stands now. */
export type Stood = readonly [label: string, was: string, typed: string, now: string];

/** What somebody else changed while the form was open (R-3086). What was typed stays, and saving puts it in place of theirs; what was not touched stays as they left it (R-3087). */
export function Meanwhile({ values }: { values: readonly Stood[] }) {
  const { t } = useText();
  const moved = values.filter(([, was, typed, now]) => now !== was && now !== typed);
  if (moved.length === 0) return null;
  return (
    <Banner tone="warning" title={t('ans.meanwhile')}>
      <ul>{moved.map(([label, , , now]) => <li key={label}>{label}: <bdi>{now || t('ans.empty')}</bdi></li>)}</ul>
      <p>{t('ans.meanwhile.body')}</p>
    </Banner>
  );
}

/** What is sent for a value: the typed one when it was changed, else what stands now, never what stood when the form was filled (R-3087). */
export const keepOr = <T,>(was: T, typed: T, now: T): T => (typed === was ? now : typed);
