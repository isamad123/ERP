// The form screens (slice S1.48b; FR-HRM-PRF-03, FR-HRM-ONB-12, GHR-02, GHR-06, FR-XM-32): the list of my reviews and of HR's forms, the builder (blocks, publishing, the new version, the preview
// as each role), the response (what the role sees, mandatory refusals beside the block, save, send, locked) and the texts in both languages.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import en from '@erp/i18n/messages/forms.en.json';
import ur from '@erp/i18n/messages/forms.ur.json';
import HR_FORM from '../../../../../../tests/WebAnswers/probation-form.json';
import { json, problem, sent, serve, shell, show } from '../hrm/leave-test-kit';
import FormsScreen from './forms';
import { answerText, clean, compact, keepTyped, labelIn, missing, move, newBlock, sameAnswer } from './forms-model';

const SCHEMA = {
  scales: [{ code: 'five', name: { en: 'Five points' }, min: 1, max: 5 }],
  blocks: [
    { id: 'self_notes', kind: 'long_text', label: { en: 'Your notes' }, mandatory: true },
    { id: 'c_quality', kind: 'competency', label: { en: 'Quality of work' }, scale: 'five', weight: 3, mandatory: true },
  ],
};
const DETAIL = (versions: object[]) => ({ id: 'f1', companyId: 'c', code: 'PROB', nameI18n: { en: 'Probation review' }, purpose: 'probation_review', isActive: true, activeVersionId: null, rowVersion: 2, versions });
const DRAFT = { id: 'v1', version: 1, status: 'draft', schema: SCHEMA, rowVersion: 3 };
const ACTIVE = { id: 'v1', version: 1, status: 'active', schema: SCHEMA, rowVersion: 4 };
const VIEW = (blocks: object[], roles = ['manager']) => ({ id: 'v1', formId: 'f1', code: 'PROB', nameI18n: { en: 'Probation review' }, purpose: 'probation_review', version: 1, status: 'active', roles, scales: SCHEMA.scales, blocks });
const RESPONSE = (o: Record<string, unknown> = {}) => ({
  id: 'r1', status: 'draft', formVersionId: 'v1', subjectEmploymentId: 'e1', respondentEmploymentId: 'e2', contextType: 'probation', contextId: 'x', submittedAt: null, rowVersion: 5, canEdit: true, answers: {},
  form: VIEW([{ id: 'c_quality', kind: 'competency', label: { en: 'Quality of work' }, scale: 'five', weight: 3, mandatory: true }]), ...o,
});
const HR = ['hrm.form_definitions.design', 'hrm.form_responses.respond'];

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('FR-HRM-PRF-03 the list', () => {
  it('shows a person their reviews and HR also the forms with a way to make one', async () => {
    serve((method, url) => {
      if (url.includes('/form-responses/mine')) return json({ items: [{ id: 'r1', status: 'draft', contextType: 'probation', submittedAt: null }, { id: 'r2', status: 'locked', contextType: 'review', submittedAt: '2026-11-20T08:00:00Z' }] });
      if (url.includes('/form-definitions')) return json({ items: [{ id: 'f1', companyId: 'c', code: 'PROB', nameI18n: { en: 'Probation review' }, purpose: 'probation_review', isActive: true, activeVersionId: null, rowVersion: 1 }] });
      if (url.endsWith('/api/hrm/forms') && method === 'POST') return json({ id: 'f9' }, 201);
      return json({});
    });
    show(<FormsScreen />, shell(HR));
    const mine = await screen.findByRole('region', { name: 'My reviews' });
    expect(await within(mine).findByText('Probation review')).toBeTruthy();
    expect(within(mine).getByText('Signed off')).toBeTruthy();
    const all = await screen.findByRole('region', { name: 'All forms' });
    expect(await within(all).findByText('PROB')).toBeTruthy();
    await userEvent.type(screen.getByRole('textbox', { name: /^Code/ }), 'APP1');
    await userEvent.type(screen.getByRole('textbox', { name: /Name in English/ }), 'Annual appraisal');
    await userEvent.click(screen.getByRole('button', { name: /Purpose/ }));
    await userEvent.click(await screen.findByRole('option', { name: 'Appraisal' }));
    await userEvent.click(screen.getByRole('button', { name: 'Make form' }));
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'POST' && c.url.endsWith('/api/hrm/forms'))).toBe(true));
    expect(sent.find((c) => c.url.endsWith('/api/hrm/forms'))!.body).toMatchObject({ code: 'APP1', purpose: 'appraisal', nameI18n: { en: 'Annual appraisal' } });
  });

  it('gives an employee only their reviews and no forms part, and a person without rights the denied state', async () => {
    serve((_m, url) => (url.includes('/form-responses/mine') ? json({ items: [] }) : json({})));
    show(<FormsScreen />, shell(['hrm.form_responses.respond']));
    expect(await screen.findByText('You have no reviews to fill in or read yet.')).toBeTruthy();
    expect(screen.queryByRole('region', { name: 'All forms' })).toBeNull();
    cleanup();
    show(<FormsScreen />, shell([]));
    expect(await screen.findByText('You may not see forms.')).toBeTruthy();
  });
});

describe('FR-HRM-PRF-03 the builder', () => {
  it('saves and publishes a draft with the blocks in order, and shows the server message beside a broken block', async () => {
    serve((method, url) => {
      if (url.endsWith('/api/hrm/forms/f1/detail')) return json(DETAIL([DRAFT]));
      if (url.endsWith('/schema') && method === 'PUT') return json({ id: 'v1', rowVersion: 4 });
      if (url.endsWith('/publish')) return json({ id: 'v1', version: 1 });
      return json({});
    });
    show(<FormsScreen />, shell(HR), '/builder/f1');
    expect(await screen.findByRole('heading', { name: 'Blocks' })).toBeTruthy();
    expect(screen.getAllByRole('group', { name: /Competency 2/ })).toHaveLength(1);
    await userEvent.click(screen.getAllByRole('button', { name: 'Move up' }).at(-1)!);
    await userEvent.click(screen.getByRole('button', { name: 'Save and publish' }));
    await vi.waitFor(() => expect(sent.some((c) => c.url.endsWith('/publish'))).toBe(true));
    const put = sent.find((c) => c.method === 'PUT')!;
    expect(put.body).toMatchObject({ rowVersion: 3 });
    const blocks = (put.body as { schema: { blocks: { id: string }[] } }).schema.blocks.map((b) => b.id);
    expect(blocks).toEqual(['c_quality', 'self_notes']);
  });

  it('shows a published version read only, offers the next version, and starts it', async () => {
    serve((method, url) => {
      if (url.endsWith('/api/hrm/forms/f1/detail')) return json(DETAIL([ACTIVE]));
      if (url.endsWith('/api/hrm/forms/f1/versions') && method === 'POST') return json({ id: 'v2', version: 2 }, 201);
      return json({});
    });
    show(<FormsScreen />, shell(HR), '/builder/f1');
    expect(await screen.findByText(/This version is published and cannot be changed/)).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Save and publish' })).toBeNull();
    await userEvent.click(screen.getByRole('button', { name: 'Start a new version' }));
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'POST' && c.url.endsWith('/versions'))).toBe(true));
  });

  it('previews the form as each role, asking the server for that role', async () => {
    serve((_m, url) => {
      if (url.endsWith('/api/hrm/forms/f1/detail')) return json(DETAIL([ACTIVE]));
      if (url.includes('/preview?roles=employee')) return json(VIEW([{ id: 'self_notes', kind: 'long_text', label: { en: 'Your notes' }, mandatory: true }], ['employee']));
      return json({});
    });
    show(<FormsScreen />, shell(HR), '/builder/f1');
    await screen.findByRole('heading', { name: 'Preview' });
    await userEvent.click(screen.getByRole('button', { name: 'Employee' }));
    expect(await screen.findByRole('textbox', { name: /Your notes/ })).toBeTruthy();
    expect(screen.queryByRole('combobox', { name: /Quality of work/ })).toBeNull();
    expect(sent.some((c) => c.url.includes('/preview?roles=employee'))).toBe(true);
  });

  it('says no to a person who may not design forms', async () => {
    serve(() => json({}));
    show(<FormsScreen />, shell(['hrm.form_responses.respond']), '/builder/f1');
    expect(await screen.findByText('You may not see forms.')).toBeTruthy();
    expect(sent).toHaveLength(0);
  });
});

describe('FR-HRM-ONB-12 the response', () => {
  it('saves answers and sends them for sign-off', async () => {
    serve((method, url) => {
      if (url.endsWith('/detail')) return json(RESPONSE());
      if (url.endsWith('/answers') && method === 'PUT') return json({ id: 'r1', status: 'draft', rowVersion: 6 });
      if (url.endsWith('/submit')) return json({ id: 'r1', status: 'submitted' }, 202);
      return json({});
    });
    show(<FormsScreen />, shell(HR), '/responses/r1');
    await userEvent.click(await screen.findByRole('button', { name: /Quality of work/ }));
    await userEvent.click(await screen.findByRole('option', { name: '4' }));
    await userEvent.click(screen.getByRole('button', { name: 'Send for sign-off' }));
    await vi.waitFor(() => expect(sent.some((c) => c.url.endsWith('/submit'))).toBe(true));
    expect(sent.find((c) => c.method === 'PUT')!.body).toMatchObject({ answers: { c_quality: { rating: 4 } }, rowVersion: 5 });
  });

  it('marks a refused mandatory answer beside its block with the server text', async () => {
    serve((method, url) => {
      if (url.endsWith('/detail')) return json(RESPONSE());
      if (url.endsWith('/answers') && method === 'PUT') return problem('errors.data.invalid_request', 400, { c_quality: ['errors.hrm.form.answer_mandatory'] });
      return json({});
    });
    show(<FormsScreen />, shell(HR), '/responses/r1');
    await userEvent.click(await screen.findByRole('button', { name: 'Save draft' }));
    expect(await screen.findByText('Some answers need attention. They are marked below.')).toBeTruthy();
  });

  it('shows a locked response read only with the score, and a waiting one with its note', async () => {
    serve((_m, url) => (url.endsWith('/detail') ? json(RESPONSE({ status: 'locked', canEdit: false, score: 4.25, answers: { c_quality: { rating: 4 } } })) : json({})));
    show(<FormsScreen />, shell(HR), '/responses/r1');
    expect(await screen.findByText('This review is signed off and cannot be changed.')).toBeTruthy();
    expect(screen.getByText('Score: 4.25')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Send for sign-off' })).toBeNull();
    cleanup();
    serve((_m, url) => (url.endsWith('/detail') ? json(RESPONSE({ status: 'submitted', canEdit: false })) : json({})));
    show(<FormsScreen />, shell(HR), '/responses/r1');
    expect(await screen.findByText(/waits for the line manager's sign-off/)).toBeTruthy();
  });

  it('S1.71c FR-HRM-ONB-05: a sent exit form speaks of HR, never of a line manager, and shows no empty form', async () => {
    serve((_m, url) => (url.endsWith('/detail') ? json(RESPONSE({ status: 'submitted', canEdit: false, contextType: 'exit', form: VIEW([], ['employee']) })) : json({})));
    show(<FormsScreen />, shell(['hrm.form_responses.respond']), '/responses/r1');
    expect(await screen.findByText(/Only authorised HR people read the answers/)).toBeTruthy();
    expect(screen.getByText('Sent to HR')).toBeTruthy();
    expect(screen.queryByText('Waiting for sign-off')).toBeNull();
    expect(screen.queryByText(/line manager/)).toBeNull();
    expect(screen.queryByText('There is no section of this form for you to see.')).toBeNull();
    cleanup();
    serve((_m, url) => (url.endsWith('/detail') ? json(RESPONSE({ contextType: 'exit' })) : json({})));
    show(<FormsScreen />, shell(['hrm.form_responses.respond']), '/responses/r1');
    expect(await screen.findByRole('button', { name: 'Send to HR' })).toBeTruthy();
  });

  it('shows no score when the server left it out, and says so when no section is for this role', async () => {
    serve((_m, url) => (url.endsWith('/detail') ? json(RESPONSE({ status: 'locked', canEdit: false, form: VIEW([], ['employee']) })) : json({})));
    show(<FormsScreen />, shell(['hrm.form_responses.respond']), '/responses/r1');
    expect(await screen.findByText('There is no section of this form for you to see.')).toBeTruthy();
    expect(screen.queryByText(/^Score:/)).toBeNull();
  });

  it('says a review is not available when the server finds none for this person', async () => {
    serve((_m, url) => (url.endsWith('/detail') ? problem('errors.data.not_found', 404) : json({})));
    show(<FormsScreen />, shell(['hrm.form_responses.respond']), '/responses/r1');
    expect(await screen.findByText('This review is not available to you.')).toBeTruthy();
  });
});

describe('the helpers and the texts', () => {
  it('moves blocks, names a new block uniquely and leaves empty parts out of what is saved', () => {
    expect(move([1, 2, 3], 2, 0)).toEqual([3, 1, 2]);
    expect(move([1, 2, 3], 0, -1)).toEqual([1, 2, 3]);
    const a = newBlock([], 'section');
    const b = newBlock([a], 'section');
    expect(b.id).not.toBe(a.id);
    expect(newBlock([], 'choice').options).toHaveLength(2);
    const cleaned = clean({ scales: [], blocks: [{ id: 'q', kind: 'text', label: { en: 'Q', ur: ' ' }, help: { en: '' } }] });
    expect(cleaned.blocks[0]).toEqual({ id: 'q', kind: 'text', label: { en: 'Q' }, mandatory: false });
    expect(labelIn({ en: 'A' }, 'ur')).toBe('A');
    expect(labelIn({ en: 'A', ur: 'ب' }, 'ur')).toBe('ب');
  });

  it('has every text in both languages, the Urdu in Arabic script', () => {
    expect(Object.keys(ur).sort()).toEqual(Object.keys(en).sort());
    expect(Object.values(ur).every((v) => /\p{Script=Arabic}/u.test(v))).toBe(true);
  });
});

describe('G30 FR-HRM-ONB-12 the form of a probation review', () => {
  const MANAGER = ['hrm.form_responses.respond'];
  const draft = (o: Record<string, unknown> = {}) => RESPONSE({ probationId: 'p1', employeeNo: 'E-7', mine: false, hrQuestions: [], ...o });

  it('is saved and goes on to the outcome only when every required question has an answer, and has no sending of its own', async () => {
    serve((method, url) => (url.endsWith('/answers') && method === 'PUT' ? json({ id: 'r1', status: 'draft', rowVersion: 6 }) : url.endsWith('/detail') ? json(draft()) : json({})));
    show(<FormsScreen />, shell(MANAGER), '/responses/r1');
    await userEvent.click(await screen.findByRole('button', { name: 'Save and go to the outcome' }));
    expect(await screen.findByText('Some answers need attention. They are marked below.')).toBeTruthy();
    expect(sent.some((c) => c.method !== 'GET')).toBe(false);
    expect(screen.queryByRole('button', { name: 'Send for sign-off' })).toBeNull();
    expect(screen.getByText('E-7')).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: /Quality of work/ }));
    await userEvent.click(await screen.findByRole('option', { name: '4' }));
    await userEvent.click(screen.getByRole('button', { name: 'Save and go to the outcome' }));
    await vi.waitFor(() => expect(sent.filter((c) => c.method === 'PUT')).toHaveLength(1));
    expect(sent.some((c) => c.url.endsWith('/submit'))).toBe(false);
  });

  it('lets HR answer the questions of HR alone while the proposal waits, with the real answer of the server', async () => {
    serve((method, url) => (url.endsWith('/answers') && method === 'PUT' ? json({ id: HR_FORM.id, status: 'submitted', rowVersion: 9 }) : url.endsWith('/detail') ? json(HR_FORM) : json({})));
    show(<FormsScreen />, shell(HR), `/responses/${HR_FORM.id}`);
    expect(await screen.findByText(/The manager's part is signed/)).toBeTruthy();
    const quality = screen.getByRole('button', { name: /Quality of work/ }) as HTMLButtonElement;
    expect(quality.disabled).toBe(true);
    expect((screen.getByRole('textbox', { name: 'Your recommendation' }) as HTMLTextAreaElement).value).toBe('TEST-MANAGER-WORD');
    await userEvent.click(screen.getByRole('button', { name: /Papers complete/ }));
    await userEvent.click(await screen.findByRole('option', { name: 'Yes' }));
    await userEvent.type(screen.getByRole('textbox', { name: 'Note of HR' }), 'seen');
    expect(screen.queryByRole('button', { name: 'Save draft' })).toBeNull();
    await userEvent.click(screen.getByRole('button', { name: "Save HR's answers" }));
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'PUT')).toBe(true));
    expect(sent.find((c) => c.method === 'PUT')!.body).toEqual({ answers: { papers: true, hr_note: 'seen' }, rowVersion: HR_FORM.rowVersion });
  });

  it('shows the manager a sent form as part of the proposal, read only', async () => {
    serve((_m, url) => (url.endsWith('/detail') ? json(draft({ status: 'submitted', canEdit: false })) : json({})));
    show(<FormsScreen />, shell(MANAGER), '/responses/r1');
    expect(await screen.findByText("This form went with the proposed outcome and waits for HR's sign-off.")).toBeTruthy();
    expect(screen.queryByRole('button', { name: /Save/ })).toBeNull();
  });

  it("R-3703 gives HR only HR's questions in a form somebody else writes, and a form of its own after a clear yes", async () => {
    const others = { ...HR_FORM, status: 'draft', canEdit: false, mayBeginAnew: true };
    serve((method, url) => (method === 'POST' ? json({ responseId: 'r77', started: true }, 201) : url.endsWith('/detail') ? json(others) : json({})));
    show(<FormsScreen />, shell([...HR, 'hrm.probation_records.propose']), `/responses/${HR_FORM.id}`);
    expect(await screen.findByText(/Somebody else writes this form.*You can answer HR's open questions/)).toBeTruthy();
    expect((screen.getByRole('button', { name: /Quality of work/ }) as HTMLButtonElement).disabled).toBe(true);
    expect((screen.getByRole('button', { name: /Papers complete/ }) as HTMLButtonElement).disabled).toBe(false);
    expect(screen.queryByRole('button', { name: 'Save and go to the outcome' })).toBeNull();
    await userEvent.click(screen.getByRole('button', { name: 'Begin a form of my own' }));
    expect(await screen.findByText(/is removed with everything written in it/)).toBeTruthy();
    expect(sent.some((c) => c.method === 'POST')).toBe(false);
    await userEvent.click(screen.getByRole('button', { name: 'Remove it and begin my own' }));
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'POST' && c.url.endsWith(`/api/hrm/probations/${HR_FORM.probationId}/review-form?anew=true`))).toBe(true));
  });

  it('names the required questions of a role that are open, and keeps a comment typed before its mark', () => {
    const blocks = [
      { id: 's', kind: 'section' as const, label: { en: 'S' }, mandatory: true }, { id: 'a', kind: 'competency' as const, label: { en: 'A' }, mandatory: true, access: ['manager' as const] },
      { id: 'b', kind: 'yes_no' as const, label: { en: 'B' }, mandatory: true, access: ['hr' as const] }, { id: 'c', kind: 'yes_no' as const, label: { en: 'C' }, mandatory: true },
    ];
    expect(missing(blocks, { a: { rating: null, comment: 'words' }, c: false }, 'manager')).toEqual(['a']);
    expect(missing(blocks, {}, 'manager')).toEqual(['a', 'c']);
    expect(compact({ a: { rating: null, comment: 'words' }, b: { rating: null, comment: ' ' } })).toEqual({ a: { rating: null, comment: 'words' } });
  });
});

describe('R-3706 what is typed is never lost', () => {
  const BLOCKS = [
    { id: 'c_quality', kind: 'competency', label: { en: 'Quality of work' }, scale: 'five', weight: 3 }, { id: 'words', kind: 'text', label: { en: 'In your words' } }, { id: 'left', kind: 'text', label: { en: 'Left alone' } },
  ];
  const held = (answers: Record<string, unknown>, rowVersion: number) => json(RESPONSE({ answers, rowVersion, form: VIEW(BLOCKS) }));
  const field = (name: string) => screen.getByRole('textbox', { name }) as HTMLInputElement;
  const puts = () => sent.filter((c) => c.method === 'PUT').map((c) => c.body);

  it('keeps what is typed between the press on Save and the new reading', async () => {
    let answers: Record<string, unknown> = {};
    let release: () => void = () => undefined;
    const gate = new Promise<void>((done) => { release = done; });
    serve((method, url) => (method === 'PUT' ? json({ id: 'r1', status: 'draft', rowVersion: 5 + puts().length }) : url.endsWith('/detail') ? held(answers, 5 + puts().length) : json({})));
    const fetching = globalThis.fetch;
    vi.stubGlobal('fetch', async (url: string, init?: RequestInit) => {
      const answer = await fetching(url, init);
      if (init?.method === 'PUT') { answers = (JSON.parse(String(init.body)) as { answers: Record<string, unknown> }).answers; await gate; }
      return answer;
    });
    show(<FormsScreen />, shell(['hrm.form_responses.respond']), '/responses/r1');
    await userEvent.type(await screen.findByRole('textbox', { name: 'In your words' }), 'one');
    await userEvent.click(screen.getByRole('button', { name: 'Save draft' }));
    await userEvent.type(field('In your words'), ' two');
    release();
    await vi.waitFor(() => expect(sent.filter((c) => c.url.endsWith('/detail')).length).toBeGreaterThan(1));
    await screen.findByText('Your answers were saved.');
    expect(field('In your words').value).toBe('one two');
    await userEvent.click(screen.getByRole('button', { name: 'Save draft' }));
    await vi.waitFor(() => expect(puts()).toHaveLength(2));
    expect(puts()[1]).toEqual({ answers: { words: 'one two' }, rowVersion: 6 });
  });

  it('after somebody else changed the form says what they wrote, keeps what was typed and saves with the second press', async () => {
    let theirs = false;
    serve((method, url) => {
      if (method === 'PUT') { if (theirs) return json({ id: 'r1', status: 'draft', rowVersion: 9 }); theirs = true; return problem('errors.data.concurrency_conflict'); }
      return url.endsWith('/detail') ? held(theirs ? { words: 'theirs', c_quality: { comment: 'by them', rating: 2 }, left: 'new' } : { words: 'before', left: 'old' }, theirs ? 8 : 5) : json({});
    });
    show(<FormsScreen />, shell(['hrm.form_responses.respond']), '/responses/r1');
    const words = await screen.findByRole('textbox', { name: 'In your words' });
    await userEvent.clear(words);
    await userEvent.type(words, 'mine');
    await userEvent.click(screen.getByRole('button', { name: 'Save draft' }));
    expect(await screen.findByText(/What you typed is still here; look at it and save again/)).toBeTruthy();
    const told = (await screen.findByText('Somebody else changed this meanwhile. It now says:')).closest('[role]') as HTMLElement;
    expect(within(told).getAllByRole('listitem').map((l) => l.textContent)).toEqual(['In your words: theirs', 'Left alone: new', 'Quality of work: 2 · by them']);
    expect([field('In your words').value, field('Left alone').value]).toEqual(['mine', 'new']);
    await userEvent.click(screen.getByRole('button', { name: 'Save draft' }));
    await vi.waitFor(() => expect(puts()).toHaveLength(2));
    expect(puts()[1]).toEqual({ answers: { words: 'mine', left: 'new', c_quality: { rating: 2, comment: 'by them' } }, rowVersion: 8 });
    await vi.waitFor(() => expect(screen.queryByText('Somebody else changed this meanwhile. It now says:')).toBeNull());
  });

  it('compares answers by what they say and tells them in words', () => {
    expect(sameAnswer({ rating: 2, comment: 'a' }, { comment: 'a', rating: 2 })).toBe(true);
    expect([sameAnswer({ rating: null, comment: ' ' }, undefined), sameAnswer('', null), sameAnswer(false, null), sameAnswer(['a'], ['b'])]).toEqual([true, true, false, false]);
    expect(keepTyped({ a: 'typed', b: 'old' }, { a: 'was', b: 'old' }, { a: 'theirs', b: 'new', c: 1 })).toEqual({ a: 'typed', b: 'new', c: 1 });
    const block = { id: 'x', kind: 'choice' as const, label: {}, options: [{ code: 'a', label: { en: 'First' } }, { code: 'b', label: { en: 'Second' } }] };
    const words = { yes: 'Yes', no: 'No' };
    expect([answerText(block, 'a', 'en', words), answerText({ ...block, kind: 'multi_choice' }, ['a', 'b'], 'en', words), answerText(block, false, 'en', words), answerText({ ...block, kind: 'number' }, 3, 'en', words), answerText(block, null, 'en', words)])
      .toEqual(['First', 'First, Second', 'No', '3', '']);
  });
});

describe('R-3708 a form a policy names', () => {
  it('is not retired, and the page names the policy', async () => {
    serve((method, url) => (method === 'POST' ? new Response(JSON.stringify({ title: 'errors.hrm.form.in_use', status: 409, policies: ['PROB-STD'] }), { status: 409, headers: { 'Content-Type': 'application/problem+json' } })
      : url.endsWith('/detail') ? json(DETAIL([ACTIVE])) : json({})));
    show(<FormsScreen />, shell(HR), '/builder/f1');
    await userEvent.click(await screen.findByRole('button', { name: 'Retire this form' }));
    expect(await screen.findByText('PROB-STD')).toBeTruthy();
  });
});

describe('G30 FR-HRM-ONB-05 the exit form', () => {
  const LEAVER = ['hrm.form_responses.respond'];

  it('can be sent again after a refused open question: the second try names the version the first one saved', async () => {
    let tries = 0;
    serve((method, url) => {
      if (url.endsWith('/answers') && method === 'PUT') return json({ id: 'r1', status: 'draft', rowVersion: 6 + tries });
      if (url.endsWith('/submit')) { tries += 1; return tries === 1 ? problem('errors.data.invalid_request', 400, { c_quality: ['errors.hrm.form.answer_mandatory'] }) : json({ id: 'r1', status: 'submitted' }); }
      return url.endsWith('/detail') ? json(RESPONSE({ contextType: 'exit', mine: true })) : json({});
    });
    show(<FormsScreen />, shell(LEAVER), '/responses/r1');
    await userEvent.click(await screen.findByRole('button', { name: 'Send to HR' }));
    expect(await screen.findByText('Some answers need attention. They are marked below.')).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: /Quality of work/ }));
    await userEvent.click(await screen.findByRole('option', { name: '4' }));
    await userEvent.click(screen.getByRole('button', { name: 'Send to HR' }));
    await vi.waitFor(() => expect(tries).toBe(2));
    expect(sent.filter((c) => c.method === 'PUT').map((c) => (c.body as { rowVersion: number }).rowVersion)).toEqual([5, 6]);
  });

  it('leads back to the tasks after sending, and says "not known" when the server gave no clear answer', async () => {
    serve((_m, url) => (url.endsWith('/detail') ? json(RESPONSE({ contextType: 'exit', mine: true, status: 'submitted', canEdit: false, form: VIEW([], ['employee']) })) : json({})));
    show(<FormsScreen />, shell(LEAVER), '/responses/r1');
    expect(await screen.findByText('Go back to your tasks and mark this one done.')).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Back to my tasks' })).toBeTruthy();
    cleanup();
    serve((method, url) => (method === 'PUT' ? new Response('gateway', { status: 502 }) : url.endsWith('/detail') ? json(RESPONSE({ contextType: 'exit', mine: true })) : json({})));
    show(<FormsScreen />, shell(LEAVER), '/responses/r1');
    await userEvent.click(await screen.findByRole('button', { name: 'Send to HR' }));
    expect(await screen.findByText(/it is not known whether this was done/)).toBeTruthy();
  });

  it('tells HR whose form it is', async () => {
    serve((_m, url) => (url.includes('/form-responses/mine') ? json({ items: [{ id: 'r1', status: 'submitted', contextType: 'exit', submittedAt: '2026-12-20T08:00:00Z', employeeNo: 'E-42', mine: false }] }) : json({ items: [] })));
    show(<FormsScreen />, shell(LEAVER));
    expect(await screen.findByText('E-42')).toBeTruthy();
  });
});
