import { ApiClient, OfflineStore } from '@erp/mobile-api-client';
import type { ClientEnvironment, HttpRequest, HttpResponse, LetterEntry, VaultEntry } from '@erp/mobile-api-client';
import { sqlitePort } from '../../../../tests/support/sqlPort';
import type { FilePort } from '../files/port';
import { DocumentsController } from './controller';
import type { Shelf, SubjectRef } from './controller';

const encoder = new TextEncoder();
const decoder = new TextDecoder();
const json = (status: number, body: unknown): HttpResponse => ({ status, headers: {}, body: encoder.encode(JSON.stringify(body)) });
const bytes = (status: number, text: string, type: string): HttpResponse => ({ status, headers: { 'content-type': type }, body: encoder.encode(text) });

function rig(answers: Record<string, (body: unknown, request: HttpRequest) => HttpResponse> = {}) {
  const sent: HttpRequest[] = [];
  const state = { offline: false };
  const env: ClientEnvironment = {
    transport: async (request) => {
      if (state.offline) throw new Error('network');
      sent.push(request);
      const body = request.body ? JSON.parse(typeof request.body === 'string' ? request.body : decoder.decode(request.body)) : null;
      const answer = answers[`${request.method} ${request.path.split('?')[0]}`];
      return answer ? answer(body, request) : json(404, { title: 'errors.http.404' });
    },
    clock: { now: () => new Date('2026-12-15T04:00:00Z') },
    tokens: { read: async () => ({ accessToken: 'a', refreshToken: 'r', sessionId: 's' }), write: async () => undefined, clear: async () => undefined },
    device: { installId: 'i', platform: 'android', appVersion: '1.1.0', osVersion: '14', model: 'T' },
    sha256: async () => 'x',
  };
  const api = new ApiClient(env);
  const store = new OfflineStore(sqlitePort());
  const shared: unknown[] = [];
  const files: FilePort = { pick: async () => ({ kind: 'cancelled' }), capture: async () => ({ kind: 'cancelled' }), share: async (f) => { shared.push(f.name); return 'shared'; } };
  const controller = new DocumentsController({ api: () => api, store: () => store, clock: env.clock, files, language: () => 'en' });
  return { controller, store, sent, state, shared };
}

const entry = (over: Partial<VaultEntry> = {}): VaultEntry => ({
  id: 'd1', documentType: 'degree', typeLabel: { en: 'Degree' }, category: 'education', fieldClass: 'personal', status: 'verified', title: 'BSc', issueDate: null, expiryDate: null, requestedDueDate: null,
  requestNote: null, rejectedReason: null, fileId: 'f1', overdue: false, expiresInDays: null, rowVersion: 1, ...over,
});
const letter = (over: Partial<LetterEntry> = {}): LetterEntry => ({ id: 'l1', letterType: 'experience', typeLabel: { en: 'Experience' }, letterNo: 'L-1', status: 'issued', language: 'en', containsSalary: false, issuedAt: null, acknowledgedAt: null, rowVersion: 1, ...over });
const policyOn: Shelf['policy'] = { documentsCacheAllowed: true, downloadAllowedTypes: ['pdf'] };
const doc = (e: VaultEntry): SubjectRef => ({ source: 'document', entry: e });
const ltr = (l: LetterEntry): SubjectRef => ({ source: 'letter', letter: l });

describe('documents controller (S1.68c; FR-HRM-MOB-70 to -73, GHR-02, OFF-01)', () => {
  it('MOB-70: the shelf is the server\'s lists with the company\'s phone settings; without a connection it says so', async () => {
    const r = rig({
      'GET /api/hrm/documents': () => json(200, { items: [entry()] }),
      'GET /api/hrm/letters': () => json(200, { items: [letter()] }),
      'GET /api/hrm/document-types': () => json(200, { items: [{ code: 'degree', label: { en: 'Degree' }, fieldClass: 'personal', isActive: true }] }),
      'GET /api/hrm/letter-types': () => json(403, { title: 'errors.access.forbidden' }),
      'GET /api/hrm/me/profile/summary': () => json(200, { employmentId: 'e1', mobile: { documentsCacheAllowed: true, downloadAllowedTypes: ['pdf'], bankRevealSeconds: 15 } }),
    });
    const shelf = await r.controller.shelf();
    expect(shelf.kind).toBe('server');
    if (shelf.kind === 'server') {
      expect(shelf.value.entries).toHaveLength(1);
      expect(shelf.value.letterTypes).toEqual([]); // a refusal of a help never stops the shelf
      expect(shelf.value.policy).toEqual(policyOn);
    }
    r.state.offline = true;
    expect((await r.controller.shelf()).kind).toBe('offline');
  });

  it('MOB-72: only a non-sensitive file the company allows is kept; kept files open without a connection, the secure window follows the class, and the company turning it off clears them', async () => {
    const r = rig({ 'GET /api/doc/attachments/f1/content': () => bytes(200, '%PDF-1.7 a letter', 'application/pdf') });
    const open = entry({ fieldClass: 'public', documentType: 'policy' });
    const opened = await r.controller.open(doc(open));
    expect(opened.kind).toBe('server');
    if (opened.kind !== 'server') return;
    expect(opened.value.secure).toBe(false);
    expect(await r.controller.keep({ documentsCacheAllowed: false, downloadAllowedTypes: [] }, doc(open), opened.value)).toBe('not_allowed');
    expect(await r.controller.keep(policyOn, doc(entry()), opened.value)).toBe('not_allowed'); // personal class: never
    expect(await r.controller.keep(policyOn, ltr(letter({ containsSalary: true })), opened.value)).toBe('not_allowed'); // a salary letter: never
    await r.store.open();
    expect(await r.controller.keep(policyOn, doc(open), opened.value)).toBe('kept');
    r.state.offline = true;
    const again = await r.controller.open(doc(open));
    expect(again).toMatchObject({ kind: 'server', value: { fromDevice: true, kind: 'pdf' } });
    expect(await r.controller.keptOnDevice()).toHaveLength(1);
    r.state.offline = false;
    // A protected document opens in the secure window.
    const protectedOne = await r.controller.open(doc(entry()));
    expect(protectedOne).toMatchObject({ kind: 'server', value: { secure: true } });
  });

  it('MOB-71: a file is handed to another app only where the company listed its type and the class is not sensitive; the check is the controller\'s, not the screen\'s', async () => {
    const r = rig();
    const o = { bytes: encoder.encode('%PDF'), kind: 'pdf' as const, fileName: 'a.pdf', contentType: 'application/pdf', secure: false, fromDevice: false };
    const open = entry({ fieldClass: 'public' });
    expect(await r.controller.handOn({ documentsCacheAllowed: false, downloadAllowedTypes: [] }, doc(open), o)).toBe('not_allowed');
    expect(await r.controller.handOn(policyOn, doc(entry()), o)).toBe('not_allowed');
    expect(await r.controller.handOn(policyOn, doc(open), { ...o, kind: 'png' })).toBe('not_allowed');
    expect(await r.controller.handOn(policyOn, doc(open), o)).toBe('shared');
    expect(r.shared).toEqual(['a.pdf']);
  });

  it('MOB-73: a document is handed in after its file: a new entry first, then the file, then the hand-in; the form\'s gaps are said before the server is asked', async () => {
    const r = rig({
      'POST /api/hrm/documents': () => json(201, entry({ id: 'd2', status: 'requested', fileId: null })),
      'POST /api/hrm/documents/d2/submit': () => json(200, entry({ id: 'd2', status: 'submitted', rowVersion: 3 })),
    });
    const degree = { code: 'degree', label: {}, category: '', expires: true, fieldClass: 'personal', hrOnly: false };
    expect(await r.controller.startDocument({ documentType: 'degree', title: '', issueDate: null, expiryDate: null }, degree)).toEqual({ kind: 'gaps', gaps: ['expiryDate'] });
    expect(r.sent).toHaveLength(0);
    const started = await r.controller.startDocument({ documentType: 'degree', title: 'BSc', issueDate: null, expiryDate: '2030-01-01' }, degree);
    expect(started.kind).toBe('started');
    if (started.kind !== 'started') return;
    expect(await r.controller.handIn(started.entry, { documentType: 'degree', title: 'BSc', issueDate: null, expiryDate: '2030-01-01' }, degree)).toMatchObject({ kind: 'done', entry: { status: 'submitted' } });
    r.state.offline = true;
    expect((await r.controller.startDocument({ documentType: 'degree', title: 'x', issueDate: null, expiryDate: '2030-01-01' }, degree)).kind).toBe('offline');
  });

  it('MOB-73 and NTF: a letter is asked for in the person\'s language and acknowledged; a refusal is the server\'s plain word', async () => {
    const r = rig({
      'POST /api/hrm/letters/requests': (b) => ((b as { letterType: string }).letterType === 'offer' ? json(409, { title: 'errors.hrm.letters.not_self_service' }) : json(201, letter({ id: 'l2' }))),
      'POST /api/hrm/letters/l1/acknowledge': () => json(200, {}),
    });
    expect(await r.controller.askForLetter('experience')).toMatchObject({ kind: 'done', letter: { id: 'l2' } });
    expect(JSON.parse(r.sent[0]?.body as string)).toEqual({ letterType: 'experience', language: 'en' });
    expect(await r.controller.askForLetter('offer')).toEqual({ kind: 'refused', code: 'errors.hrm.letters.not_self_service' });
    expect(await r.controller.acknowledge(letter())).toEqual({ kind: 'done' });
    // A letter that is not issued has no file to open.
    expect(await r.controller.open(ltr(letter({ status: 'pending_approval' })))).toMatchObject({ kind: 'error' });
  });
});
