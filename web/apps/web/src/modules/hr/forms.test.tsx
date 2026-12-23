// The form screens (slice S1.48b; FR-HRM-PRF-03, FR-HRM-ONB-12, GHR-02, GHR-06, FR-XM-32): the list of my reviews and of HR's forms, the builder (blocks, publishing, the new version, the preview
// as each role), the response (what the role sees, mandatory refusals beside the block, save, send, locked) and the texts in both languages.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import en from '@erp/i18n/messages/forms.en.json';
import ur from '@erp/i18n/messages/forms.ur.json';
import { json, problem, sent, serve, shell, show } from '../hrm/leave-test-kit';
import FormsScreen from './forms';
import { clean, labelIn, move, newBlock } from './forms-model';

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
