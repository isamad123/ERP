// Pure helpers of the checklist screens (slice S1.25a): the title of a task or template in the reader's language, the template write of an editor's state, and the employee types a rule names.
import type { RuleCondition, TemplateItem, TemplateRow } from '../../api/checklists';
import { ACTION_NEEDS_REF, ROLE_KINDS } from '../../api/checklists';

/** A text in the reader's language, else English, else any. */
export const textIn = (text: Record<string, string> | null | undefined, lang: string): string => (text?.[lang] || text?.en || Object.values(text ?? {})[0] || '');

/** The employee types of the rule's employee_type condition (the only condition the editor changes; others are kept as they are). */
export const typesOf = (rule: TemplateRow['appliesRule'] | undefined): string[] =>
  (rule?.conditions ?? []).filter((c) => c.attribute === 'employee_type' && c.operator === 'in').flatMap((c) => c.values.map(String));

/** The rule with its employee_type condition replaced by the types (no types: the condition is dropped); every other condition is kept. */
export function ruleWithTypes(rule: TemplateRow['appliesRule'] | undefined, types: string[]): { conditions: RuleCondition[] } {
  const others = (rule?.conditions ?? []).filter((c) => !(c.attribute === 'employee_type' && c.operator === 'in'));
  return { conditions: types.length > 0 ? [{ attribute: 'employee_type', operator: 'in', values: types }, ...others] : others };
}

/** The types typed as a list ("permanent, contract"): trimmed, without blanks or repeats. */
export const parseTypes = (text: string): string[] => [...new Set(text.split(/[\s,;]+/).map((x) => x.trim()).filter((x) => x !== ''))];

/** One editor row to the item the server takes: the role only for the kinds that need one; the Urdu title only when written. */
export function itemWrite(row: { id?: string | null; titleEn: string; titleUr: string; ownerKind: string; ownerRoleId: string; dueOffsetDays: number; isClearance: boolean; actionKind?: string; actionRef?: string }): TemplateItem {
  const title: Record<string, string> = { en: row.titleEn.trim() };
  if (row.titleUr.trim() !== '') title.ur = row.titleUr.trim();
  return { ...(row.id ? { id: row.id } : {}), title, ownerKind: row.ownerKind, ownerRoleId: ROLE_KINDS.includes(row.ownerKind) && row.ownerRoleId !== '' ? row.ownerRoleId : null, dueOffsetDays: row.dueOffsetDays, isClearance: row.isClearance,
    // S1.73b: the action of the item (ONB-02, ONB-10); a reference only for the kinds that name a form, a paper type or a policy. No action sent means none (the server clears it).
    ...(row.actionKind ? { actionKind: row.actionKind, actionRef: ACTION_NEEDS_REF.includes(row.actionKind) ? (row.actionRef ?? '').trim() : null } : {}) };
}


/** "3 of 7 done" needs the numbers; whether a checklist has something late. */
export const hasLate = (p: { overdue: number }) => p.overdue > 0;
