// What the timeline of an employment shows (slice S1.21b Build item 6; FR-HRM-EMP-11, FR-XM-05): the events are the record, so each one lists the job details it set with the value they had before.
// The server sends the new values of an event (snake_case keys); the old value is the one the earlier applied events left, because each event sets only the fields it names. A replaced (corrected) event is
// shown as replaced, never edited, and does not give its values to later events. Pure, so it is unit-tested.
import type { TimelineEvent } from '../../api/employees';

export const APPLIED = ['approved', 'effective'] as const;
export const isApplied = (e: TimelineEvent): boolean => (APPLIED as readonly string[]).includes(e.status) && !e.replacedBy;

export interface ChangedField { section: 'assignment' | 'employment'; field: string; oldValue: unknown; newValue: unknown }
export interface TimelineRow { event: TimelineEvent; fields: ChangedField[]; future: boolean; counts: boolean }

/** Events newest first (as the server sends them) with the fields each changed, old and new. `today` is the company's date in ISO form; later effective dates are marked as future. */
export function timelineRows(events: readonly TimelineEvent[], today: string): TimelineRow[] {
  const ascending = [...events].sort((a, b) => a.effectiveDate.localeCompare(b.effectiveDate) || a.createdAt.localeCompare(b.createdAt));
  const state: Record<string, Record<string, unknown>> = { assignment: {}, employment: {} };
  const rows = new Map<string, TimelineRow>();
  for (const event of ascending) {
    const counts = isApplied(event);
    const fields: ChangedField[] = [];
    for (const section of ['assignment', 'employment'] as const) {
      const set = event.changes?.[section] as Record<string, unknown> | undefined;
      if (!set || typeof set !== 'object') continue;
      for (const [field, value] of Object.entries(set)) {
        if (field === 'clear') continue;
        fields.push({ section, field, oldValue: state[section]?.[field] ?? null, newValue: value });
        if (counts && state[section]) state[section][field] = value;
      }
    }
    rows.set(event.id, { event, fields, future: event.effectiveDate > today, counts });
  }
  return events.map((e) => rows.get(e.id) as TimelineRow);
}

/** The kinds that appear on a timeline, for the filter (the server filters; the list comes from the answer, so a kind with no event is not offered). */
export const kindsOf = (events: readonly TimelineEvent[]): string[] => [...new Set(events.map((e) => e.kind))].sort();

/** Id fields whose value is a record of another table: the screen shows a name for them. */
export const REFERENCE_FIELDS: Record<string, 'unit' | 'branch' | 'employment' | 'payGroup' | 'grade' | 'position' | 'location'> = { org_unit_id: 'unit', branch_id: 'branch', pay_group_id: 'payGroup', manager_employment_id: 'employment', grade_id: 'grade', position_id: 'position', location_id: 'location' };

export function plainValue(value: unknown): string {
  if (value === null || value === undefined) return '';
  if (typeof value === 'boolean') return value ? 'true' : 'false';
  if (typeof value === 'object') return JSON.stringify(value);
  return String(value);
}
