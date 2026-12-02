// The pure rules of the training screens (slice S1.50b; FR-HRM-LND-04 to LND-07): the checks a rule form makes before it asks the server (the server checks again), the body that is sent, the status
// chips and the days-left words. Decimals stay strings.
import type { RequirementStatus, RuleBody, TrainingRule, CertState } from '../../api/training';
import { ruleOf, conditionsOf, type ConditionDraft } from './performance-model';

export const REQUIREMENT_FILTERS = ['', 'due', 'overdue', 'completed', 'waived'] as const;
export const CERT_FILTERS = ['', 'valid', 'expiring', 'expired'] as const;
export const REQUIREMENT_CHIP: Record<RequirementStatus, 'pending' | 'rejected' | 'approved' | 'inactive'> = { due: 'pending', overdue: 'rejected', completed: 'approved', waived: 'inactive' };
export const CERT_CHIP: Record<CertState, 'approved' | 'pending' | 'rejected'> = { valid: 'approved', expiring: 'pending', expired: 'rejected' };
export const DATE = /^\d{4}-\d{2}-\d{2}$/;
export const INTEGER = /^\d{1,5}$/;
export const MAX_DUE_DAYS = 3650;

export interface RuleDraft { companyId: string; courseId: string; dueDays: string; recurrence: string; startsOn: string; conditions: ConditionDraft[] }
export type RuleField = 'course' | 'dueDays' | 'recurrence' | 'startsOn';
export type RuleErrors = Partial<Record<RuleField, string>>;

export const emptyRule = (companyId = ''): RuleDraft => ({ companyId, courseId: '', dueDays: '', recurrence: '', startsOn: '', conditions: [] });

export const ruleDraftOf = (r: TrainingRule): RuleDraft => ({
  companyId: r.companyId, courseId: r.courseId, dueDays: String(r.dueWithinDays), recurrence: r.recurrenceMonths === null ? '' : String(r.recurrenceMonths), startsOn: r.startsOn ?? '', conditions: conditionsOf(r.appliesRule),
});

/** Message keys of what is wrong with the rule form; empty when it can be sent. */
export function checkRule(d: RuleDraft, editing: boolean): RuleErrors {
  const errors: RuleErrors = {};
  if (!editing && !d.courseId) errors.course = 'trn.rule.err.course';
  if (!INTEGER.test(d.dueDays.trim()) || Number(d.dueDays) > MAX_DUE_DAYS) errors.dueDays = 'trn.rule.err.dueDays';
  if (d.recurrence.trim() !== '' && (!INTEGER.test(d.recurrence.trim()) || Number(d.recurrence) < 1)) errors.recurrence = 'trn.rule.err.recurrence';
  if (d.startsOn !== '' && !DATE.test(d.startsOn)) errors.startsOn = 'trn.rule.err.startsOn';
  return errors;
}

export function ruleBody(d: RuleDraft, rowVersion?: number): RuleBody {
  return {
    ...(rowVersion === undefined ? { companyId: d.companyId, courseId: d.courseId } : { rowVersion }),
    appliesRule: ruleOf(d.conditions), dueWithinDays: Number(d.dueDays),
    ...(d.recurrence.trim() ? { recurrenceMonths: Number(d.recurrence) } : {}), ...(d.startsOn ? { startsOn: d.startsOn } : {}),
  };
}

/** The reason of a waiver must say something: not empty after trimming. */
export const reasonOk = (reason: string): boolean => reason.trim().length > 0;

/** The refusal keys of the training service that the server's catalogue words (errors.hrm.training.*). */
export const TRAINING_PREFIX = 'errors.hrm.training.';

/** A percent string ("87.5" or null) is kept as typed by the server. */
export const pctText = (value: string | null): string | null => (value === null || value === '' ? null : value.replace(/(\.\d*?)0+$/, '$1').replace(/\.$/, ''));
