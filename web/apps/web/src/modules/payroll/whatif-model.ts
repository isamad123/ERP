// The what-if form's pure rules (slice S1.75a item 1; FR-HRM-PAY-36): a draft of one change, the change the server takes, the checks made before asking, and the plain-language measures
// of a simulation. The server works everything out; nothing is calculated here.
import type { MessageKey } from '@erp/i18n';
import type { WhatIfChange } from '../../api/whatif';

/** The kinds the screen offers (the server also takes a proposed compensation and a component version). */
export type ScreenKind = 'raise' | 'policy_version' | 'headcount';
export const SCREEN_KINDS: ScreenKind[] = ['raise', 'policy_version', 'headcount'];

export const MOST_CHANGES = 10;
export const MOST_PERCENT = 1000;
export const MOST_ADDED = 1000;

export interface Draft { key: number; kind: ScreenKind; percent: string; from: string; versionId: string; remove: string[]; template: string; count: string }

export const emptyDraft = (key: number, kind: ScreenKind = 'raise'): Draft => ({ key, kind, percent: '', from: '', versionId: '', remove: [], template: '', count: '' });

/** A decimal typed by a person ("5", "-2.5"): null when it is not one. */
export function parsePercent(text: string): number | null {
  const trimmed = text.trim();
  return /^-?\d+(\.\d{1,4})?$/.test(trimmed) ? Number(trimmed) : null;
}

/** The whole number of people typed, null when it is not one. */
export function parseCount(text: string): number | null {
  const trimmed = text.trim();
  return /^\d+$/.test(trimmed) ? Number(trimmed) : null;
}

/** The text key of what is wrong with a draft, null when it can be sent. */
export function problem(d: Draft): MessageKey | null {
  switch (d.kind) {
    case 'raise': {
      const p = parsePercent(d.percent);
      if (p === null) return 'wif.error.percent';
      return p < -100 || p > MOST_PERCENT ? 'wif.error.percentRange' : null;
    }
    case 'policy_version':
      return d.versionId === '' ? 'wif.error.version' : null;
    case 'headcount': {
      const count = d.count.trim() === '' ? 0 : parseCount(d.count);
      if (count === null || count > MOST_ADDED) return 'wif.error.count';
      if (count > 0 && d.template === '') return 'wif.error.template';
      return count === 0 && d.remove.length === 0 ? 'wif.error.headcount' : null;
    }
    default:
      return 'wif.error.kind';
  }
}

/** The change the server takes for a valid draft. */
export function toChange(d: Draft): WhatIfChange {
  switch (d.kind) {
    case 'raise':
      return { kind: 'raise', percent: parsePercent(d.percent) ?? 0, ...(d.from === '' ? {} : { from: d.from }) };
    case 'policy_version':
      return { kind: 'policy_version', versionId: d.versionId };
    default: {
      const count = d.count.trim() === '' ? 0 : (parseCount(d.count) ?? 0);
      return { kind: 'headcount', ...(d.remove.length > 0 ? { remove: d.remove } : {}), ...(count > 0 ? { templateEmploymentId: d.template, count } : {}) };
    }
  }
}

/** Whether a simulation may be asked: a run, at least one change, every change valid, no more than the server takes. */
export const canAsk = (run: string, drafts: Draft[]): boolean => run !== '' && drafts.length > 0 && drafts.length <= MOST_CHANGES && drafts.every((d) => problem(d) === null);

/** A difference as a direction word key, for people who do not read signs well: more, less or none. */
export const direction = (difference: string): 'up' | 'down' | 'same' => {
  const n = Number(difference);
  return n > 0 ? 'up' : n < 0 ? 'down' : 'same';
};
