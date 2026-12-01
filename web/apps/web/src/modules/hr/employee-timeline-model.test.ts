// Slice S1.21b, FR-HRM-EMP-11 and FR-XM-05: old and new values on the timeline, future events marked, a replaced event never lends its values.
import { describe, expect, it } from 'vitest';
import type { TimelineEvent } from '../../api/employees';
import { kindsOf, timelineRows } from './employee-timeline-model';

const ev = (id: string, kind: string, effectiveDate: string, assignment: Record<string, unknown> | null, extra: Partial<TimelineEvent> = {}): TimelineEvent => ({
  id, kind, reasonCode: 'x', effectiveDate, status: 'effective', createdAt: effectiveDate + 'T08:00:00Z', changes: assignment ? { assignment } : null, ...extra,
});

describe('FR-HRM-EMP-11 timeline model', () => {
  const events = [
    ev('c', 'promotion', '2027-03-01', { title: 'Lead' }, { status: 'approved' }),
    ev('b', 'promotion', '2026-06-01', { title: 'Senior', grade_id: 'g2' }),
    ev('a', 'hire', '2025-01-01', { title: 'Junior', grade_id: 'g1', org_unit_id: 'u1' }),
  ];

  it('shows the old value each event replaced and keeps the server order', () => {
    const rows = timelineRows(events, '2026-12-01');
    expect(rows.map((r) => r.event.id)).toEqual(['c', 'b', 'a']);
    expect(rows[1]?.fields).toContainEqual({ section: 'assignment', field: 'title', oldValue: 'Junior', newValue: 'Senior' });
    expect(rows[2]?.fields.find((f) => f.field === 'title')?.oldValue).toBeNull();
    expect(rows[0]?.fields).toEqual([{ section: 'assignment', field: 'title', oldValue: 'Senior', newValue: 'Lead' }]);
  });

  it('marks events after today as future', () => {
    const rows = timelineRows(events, '2026-12-01');
    expect(rows.map((r) => r.future)).toEqual([true, false, false]);
  });

  it('FR-XM-05: a replaced event does not lend its values to later events and is not counted', () => {
    const list = [
      ev('fix', 'data_correction', '2026-06-01', { title: 'Senior Analyst' }, { correctsEventId: 'b', createdAt: '2026-06-02T08:00:00Z' }),
      ev('b', 'promotion', '2026-06-01', { title: 'Senior' }, { replacedBy: 'fix' }),
      ev('a', 'hire', '2025-01-01', { title: 'Junior' }),
    ];
    const rows = timelineRows(list, '2026-12-01');
    expect(rows.find((r) => r.event.id === 'b')?.counts).toBe(false);
    expect(rows.find((r) => r.event.id === 'fix')?.fields[0]).toMatchObject({ oldValue: 'Junior', newValue: 'Senior Analyst' });
  });

  it('lists the kinds present', () => { expect(kindsOf(events)).toEqual(['hire', 'promotion']); });
});
