import {
  ApiClient, KEPT_MAX_FILES, KeptFiles, acknowledgeLetter, createDocument, documentChip, documentGaps, documentReasonCode, downloadLetter, fetchLetterTypes, fetchMyDocuments, fetchMyLetters, fileKind, letterChip,
  letterIsReadable, listFiles, mayHandOn, mayKeep, needsAction, readDocumentTypes, requestLetter, submitDocument,
} from './index.ts';
import type { ClientEnvironment, HttpRequest, HttpResponse, KeyValueStore } from './index.ts';

const encoder = new TextEncoder();
const json = (status: number, body: unknown): HttpResponse => ({ status, headers: {}, body: encoder.encode(JSON.stringify(body)) });
const pdf = (): HttpResponse => ({ status: 200, headers: { 'content-type': 'application/pdf; charset=binary' }, body: encoder.encode('%PDF-1.7') });

function rig(answers: HttpResponse[]) {
  const sent: HttpRequest[] = [];
  const env: ClientEnvironment = {
    transport: async (request) => {
      sent.push(request);
      const next = answers.shift();
      if (!next) throw new Error('network');
      return next;
    },
    clock: { now: () => new Date('2026-12-15T06:20:00Z') },
    tokens: { read: async () => ({ accessToken: 'a', refreshToken: 'r', sessionId: 's' }), write: async () => undefined, clear: async () => undefined },
    device: { installId: 'i', platform: 'android', appVersion: '1.1.0', osVersion: '14', model: 'T' },
    sha256: async () => 'x',
  };
  return { sent, api: new ApiClient(env) };
}

function memory(): KeyValueStore & { data: Map<string, string> } {
  const data = new Map<string, string>();
  return { data, get: async (k) => data.get(k) ?? null, set: async (k, v) => { data.set(k, v); }, remove: async (k) => { data.delete(k); } } as KeyValueStore & { data: Map<string, string> };
}

const entry = { id: 'd1', documentType: 'degree', typeLabel: { en: 'Degree' }, category: 'education', fieldClass: 'personal', status: 'requested', requestedDueDate: '2026-12-31', overdue: false, rowVersion: 2 };

describe('documents (item 16)', () => {
  it('reads the person\'s own entries, the types they may hand in and a new entry', async () => {
    const { api, sent } = rig([
      json(200, { items: [entry, { ...entry, id: 'd2', status: 'verified', expiresInDays: 10, fieldClass: 'restricted' }], total: 2 }),
      json(200, { items: [{ code: 'degree', label: { en: 'Degree' }, category: 'education', expires: false, fieldClass: 'personal', hrOnly: false, isActive: true }, { code: 'medical', label: {}, hrOnly: true, isActive: true }] }),
      json(201, { ...entry, id: 'd3', status: 'requested' }),
      json(200, { ...entry, id: 'd3', status: 'submitted', rowVersion: 3 }),
    ]);
    const mine = await fetchMyDocuments(api);
    expect(sent[0]?.path).toBe('/api/hrm/documents?mine=true&pageSize=200');
    expect(mine.map((d) => documentChip(d).code)).toEqual(['requested', 'expiring']);
    expect(needsAction(mine[0] as never)).toBe(true);
    expect(needsAction(mine[1] as never)).toBe(false);
    const { fetchDocumentTypes } = await import('./index.ts');
    expect((await fetchDocumentTypes(api)).map((t) => t.code)).toEqual(['degree']);
    const made = await createDocument(api, { documentType: 'degree', title: 'BSc', issueDate: null, expiryDate: null });
    expect(JSON.parse(sent[2]?.body as string)).toEqual({ documentType: 'degree', title: 'BSc' });
    const sentIn = await submitDocument(api, made, { title: 'BSc', issueDate: null, expiryDate: null });
    expect(sentIn.status).toBe('submitted');
    expect(JSON.parse(sent[3]?.body as string)).toMatchObject({ rowVersion: 2 });
    expect(documentGaps({ documentType: '', title: '', issueDate: null, expiryDate: null }, null)).toEqual(['documentType']);
    expect(documentGaps({ documentType: 'id', title: '', issueDate: null, expiryDate: null }, { code: 'id', label: {}, category: '', expires: true, fieldClass: 'personal', hrOnly: false })).toEqual(['expiryDate']);
    expect(readDocumentTypes({}).length).toBe(0);
  });

  it('keeps only what the company and the class allow, and hands on only the listed types', () => {
    const off = { documentsCacheAllowed: false };
    const on = { documentsCacheAllowed: true };
    expect(mayKeep(off, { fieldClass: 'public' })).toBe(false);
    expect(mayKeep(on, { fieldClass: 'personal' })).toBe(false);
    expect(mayKeep(on, { fieldClass: 'restricted' })).toBe(false);
    expect(mayKeep(on, { fieldClass: 'public', containsSalary: true })).toBe(false);
    expect(mayKeep(on, { fieldClass: 'public' })).toBe(true);
    expect(mayHandOn({ downloadAllowedTypes: [] }, { fieldClass: 'public' }, 'pdf')).toBe(false);
    expect(mayHandOn({ downloadAllowedTypes: ['pdf'] }, { fieldClass: 'public' }, 'pdf')).toBe(true);
    expect(mayHandOn({ downloadAllowedTypes: ['pdf'] }, { fieldClass: 'personal' }, 'pdf')).toBe(false);
    expect(mayHandOn({ downloadAllowedTypes: ['pdf'] }, { fieldClass: 'public' }, 'png')).toBe(false);
    expect(fileKind('application/pdf', 'x')).toBe('pdf');
    expect(fileKind(null, 'photo.JPG')).toBe('jpeg');
    expect(fileKind('text/plain', 'a.txt')).toBe('other');
  });
});

describe('letters (items 16, 17)', () => {
  it('lists the own letters, the self-service types, asks for a letter and acknowledges one', async () => {
    const { api, sent } = rig([
      json(200, { items: [{ id: 'l1', letterType: 'experience', typeLabel: { en: 'Experience' }, letterNo: 'L-1', status: 'issued', containsSalary: false, rowVersion: 3 }, { id: 'l2', letterType: 'x', status: 'pending_approval' }] }),
      json(200, { items: [{ code: 'experience', label: { en: 'Experience' }, selfService: true, needsApproval: false, isActive: true }, { code: 'offer', label: {}, selfService: false, isActive: true }] }),
      json(201, { id: 'l3', letterType: 'experience', status: 'issued', rowVersion: 1 }),
      json(200, {}),
    ]);
    const letters = await fetchMyLetters(api);
    expect(sent[0]?.path).toBe('/api/hrm/letters?mine=true&pageSize=200');
    expect(letters.map((l) => letterIsReadable(l.status))).toEqual([true, false]);
    expect(letterChip('pending_approval').tone).toBe('wait');
    expect((await fetchLetterTypes(api)).map((t) => t.code)).toEqual(['experience']);
    expect((await requestLetter(api, 'experience', 'en')).id).toBe('l3');
    expect(JSON.parse(sent[2]?.body as string)).toEqual({ letterType: 'experience', language: 'en' });
    await acknowledgeLetter(api, { id: 'l1', rowVersion: 3 });
    expect(sent[3]?.path).toBe('/api/hrm/letters/l1/acknowledge');
  });

  it('downloads the stored file of a letter, or the server\'s rendering when none is stored', async () => {
    const stored = rig([json(200, [{ id: 'f1', fileName: 'letter.pdf' }]), pdf()]);
    expect((await downloadLetter(stored.api, 'l1')).contentType).toBe('application/pdf');
    expect(stored.sent[1]?.path).toBe('/api/doc/attachments/f1/content');
    const none = rig([json(200, []), pdf()]);
    await downloadLetter(none.api, 'l1');
    expect(none.sent[1]?.path).toBe('/api/hrm/letters/l1/preview');
    expect((await listFiles(rig([json(200, [{ id: 'f9', fileName: 'a.pdf', sizeBytes: 12 }])]).api, 'hrm.x', 'o')).at(0)).toMatchObject({ id: 'f9', size: 12 });
  });
});

describe('keep on this device (MOB-72)', () => {
  const meta = (id: string) => ({ id, kind: 'document' as const, title: 'T', fileName: 'a.pdf', contentType: 'application/pdf', savedAt: `2026-12-15T06:${id.padStart(2, '0')}:00Z` });

  it('keeps small files in the store, reads them back, refuses too big and a full shelf, and clears', async () => {
    const kv = memory();
    const kept = new KeptFiles(kv);
    expect(await kept.keep(meta('1'), encoder.encode('%PDF-1.7 hello'))).toBe('kept');
    expect((await kept.read('1'))?.bytes).toEqual(encoder.encode('%PDF-1.7 hello'));
    expect(await kept.has('1')).toBe(true);
    expect(await kept.keep(meta('2'), new Uint8Array(2_000_001))).toBe('too_big');
    for (let i = 2; i <= KEPT_MAX_FILES; i++) await kept.keep(meta(String(i)), encoder.encode('x'));
    expect(await kept.keep(meta('99'), encoder.encode('x'))).toBe('full');
    expect(await kept.keep(meta('1'), encoder.encode('replaced'))).toBe('kept'); // a file already kept is replaced, not counted twice
    await kept.remove('1');
    expect(await kept.read('1')).toBeNull();
    await kept.clear();
    expect(kv.data.size).toBe(0);
  });

  it('maps refusals to plain words, never the raw code', () => {
    expect(documentReasonCode('errors.sync.upload.too_large')).toBe('too_large');
    expect(documentReasonCode('errors.hrm.documents.file_not_allowed')).toBe('file_not_allowed');
    expect(documentReasonCode('errors.nobody.knows')).toBe('generic');
  });
});
