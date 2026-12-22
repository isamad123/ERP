// Pure rules of the case screens (slice S1.72e; FR-HRM-ERL-01, -02): what a stored note says, the last day of a deadline, and the case-type draft.
import { describe, expect, it } from 'vitest';
import type { CaseType, Stage } from '../../api/cases';
import { documentable, draftOf, emptyDraft, lastMoment, nextStage, nobodyTakesIn, problemsOf, readNote, templatesOf, withKind, writeOf } from './cases-model';

describe('FR-HRM-ERL-01 S172e what a note of the chain says', () => {
  it('reads the facts of each record kind', () => {
    expect(readNote('proposal', JSON.stringify({ outcome: 'upheld', reasons: 'Two witnesses agree.' }))).toEqual({ text: 'Two witnesses agree.', outcome: 'upheld' });
    expect(readNote('decision', JSON.stringify({ result: 'approved', outcome: 'upheld', comment: null, actingFor: null, deciders: ['u1', 'u2'] }))).toEqual({ text: '', outcome: 'upheld', result: 'approved', deciders: ['u1', 'u2'] });
    expect(readNote('notice', JSON.stringify({ to: 'respondent', from: null, text: 'Explain', replyDueAt: '2026-12-10T19:00:00Z', stage: 'x' }))).toEqual({ text: 'Explain', to: 'respondent', replyDueAt: '2026-12-10T19:00:00Z' });
    expect(readNote('hearing', JSON.stringify({ text: 'Held', heldAt: '2026-12-11T05:00:00Z', place: 'Room 2' }))).toEqual({ text: 'Held', heldAt: '2026-12-11T05:00:00Z', place: 'Room 2' });
    expect(readNote('appeal', JSON.stringify({ text: 'Unfair', against: 'warning' }))).toEqual({ text: 'Unfair', against: 'warning' });
    expect(readNote('addendum', JSON.stringify({ legalHold: 'lifted', reason: 'Court closed' }))).toEqual({ text: 'Court closed', legalHold: 'lifted' });
    expect(readNote('addendum', JSON.stringify({ actionId: 'a1', action: 'warning', status: 'dismissed', kind: null, ref: null, note: 'Not needed' })))
      .toEqual({ text: 'Not needed', action: { id: 'a1', action: 'warning', status: 'dismissed', note: 'Not needed' } });
  });

  it('shows a person’s own words as typed, whatever they look like', () => {
    expect(readNote('note', '{ not json').text).toBe('{ not json');
    expect(readNote('note', '{"a":1}')).toEqual({ text: '{"a":1}' });
    expect(readNote('note', '{"legalHold":"lifted","reason":"x","extra":1}')).toEqual({ text: '{"legalHold":"lifted","reason":"x","extra":1}' });
    // Review part e M2: an entry of the system's shape with a value the system never writes is shown as typed, so it can neither break the page nor pose as an entry.
    for (const [kind, words] of [
      ['note', { legalHold: 'secret words of the case', reason: 'x' }], ['addendum', { legalHold: 'toString', reason: 'x' }], ['addendum', { actionId: 'a', action: 'promotion', status: 'started' }],
      ['addendum', { actionId: 'a', action: 'warning', status: 'done' }], ['decision', { result: 'maybe', comment: 'x' }], ['notice', { to: 'press', text: 'x' }], ['reply', { from: 7, text: 'x' }],
    ] as const) expect(readNote(kind, JSON.stringify(words))).toEqual({ text: JSON.stringify(words) });
    expect(readNote('note', '["x"]').text).toBe('["x"]');
    expect(readNote('note', null)).toEqual({ text: null });
  });

  it('offers a document only where the server makes one', () => {
    expect(documentable('decision', { text: '', result: 'rejected' }, false)).toBe(false);
    expect(documentable('decision', { text: '', result: 'approved' }, false)).toBe(true);
    expect(documentable('notice', { text: '', to: 'reporter' }, false)).toBe(false);
    expect(documentable('notice', { text: '', to: 'respondent' }, true)).toBe(false);
    expect(documentable('note', { text: '' }, false)).toBe(false);
  });
});

const stage = (code: string, more: Partial<Stage> = {}): Stage => ({ code, name: { en: code, ur: code }, deadlineDays: null, deadlineBasis: null, decision: false, appeal: false, ...more });
const type: CaseType = {
  id: 't1', companyId: 'c1', code: 'conduct', versionNo: 1, name: { en: 'Conduct', ur: 'طرزِ عمل' }, kind: 'disciplinary', confidentiality: 'restricted',
  stages: [stage('show_cause', { deadlineDays: 7, deadlineBasis: 'working' }), stage('decision', { decision: true }), stage('appeal', { appeal: true })],
  outcomes: [{ code: 'warning', name: { en: 'Warning', ur: 'تنبیہ' }, action: 'warning' }], routing: { intake: ['u1'], committee: [], lineManagerSees: false, secondStep: true },
  templates: { show_cause: ['case_show_cause', 'case_hearing_notice'], decision: ['case_show_cause'] }, employeeMayRaise: false, anonymousAllowed: false, status: 'active', rowVersion: 3,
};

describe('FR-HRM-ERL-02 S172e stages, deadlines and the type draft', () => {
  it('names the last day of a deadline, not the moment after it', () => {
    expect(lastMoment('2026-12-10T19:00:00Z').toISOString()).toBe('2026-12-10T18:59:59.999Z'); // midnight in Karachi: the 10th is the last day
  });

  it('finds the next stage and every template once', () => {
    expect(nextStage(type.stages, 'show_cause')?.code).toBe('decision');
    expect(nextStage(type.stages, 'appeal')).toBeUndefined();
    expect(templatesOf(type.templates)).toEqual(['case_show_cause', 'case_hearing_notice']);
  });

  it('sends back exactly the type it read', () => {
    const draft = draftOf(type, (id) => ({ id, label: id, available: true }));
    expect(problemsOf(draft)).toEqual([]);
    expect(writeOf(draft, 'c1', 3)).toEqual({
      companyId: 'c1', code: type.code, name: type.name, kind: type.kind, confidentiality: type.confidentiality, stages: type.stages, outcomes: type.outcomes, routing: type.routing,
      templates: type.templates, employeeMayRaise: false, anonymousAllowed: false, rowVersion: 3,
    });
  });

  it('assumes nothing: an empty draft names every missing part and a deadline needs its days and its basis', () => {
    expect(problemsOf(emptyDraft())).toEqual(['code', 'name', 'kind', 'confidentiality', 'stages', 'outcomes']);
    const draft = draftOf(type, (id) => ({ id, label: id, available: true }));
    const first = draft.stages[0]!;
    expect(problemsOf({ ...draft, stages: [{ ...first, basis: '' }, ...draft.stages.slice(1)] })).toEqual(['deadline']);
    expect(problemsOf({ ...draft, stages: [{ ...first, days: '' }, ...draft.stages.slice(1)] })).toEqual(['deadline']);
    expect(problemsOf({ ...draft, stages: [{ ...first, appeal: true }, ...draft.stages.slice(1)] })).toEqual(['appeal']);
    expect(problemsOf({ ...draft, stages: [first, { ...first, key: 9 }] })).toEqual(['stages']);
    expect(problemsOf({ ...draft, stages: [{ ...first, templates: 'Bad Code!' }] })).toEqual(['templates']);
  });

  it('keeps harassment sensitive, and warns when nobody would take a case in', () => {
    const open = { ...draftOf(type, (id) => ({ id, label: id, available: true })), kind: 'complaint', confidentiality: 'standard', lineManagerSees: true, employeeMayRaise: true, anonymousAllowed: true };
    expect(withKind(open, 'harassment')).toMatchObject({ confidentiality: 'sensitive', lineManagerSees: false, employeeMayRaise: true, anonymousAllowed: true });
    expect(withKind(open, 'disciplinary')).toMatchObject({ employeeMayRaise: false, anonymousAllowed: false });
    expect(withKind(open, 'grievance')).toMatchObject({ employeeMayRaise: true, anonymousAllowed: false });
    expect(nobodyTakesIn(open)).toBe(false);
    expect(nobodyTakesIn({ ...open, intake: [] })).toBe(true);
    expect(nobodyTakesIn({ ...open, intake: [{ id: 'u1', label: 'Left', available: false }] })).toBe(true);
    expect(nobodyTakesIn({ ...open, intake: [], employeeMayRaise: false, anonymousAllowed: false })).toBe(false);
  });
});
