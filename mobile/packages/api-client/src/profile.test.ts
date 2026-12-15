import {
  ApiClient, ChangeDrafts, changeBody, changeChip, changeGaps, fetchBankAccounts, fetchProfile, fromBase64, photoProblems, profileReasonCode, readChangeRules, readImageSize, readProfileSummary, revealBankAccount,
  sendChange, toBase64, uploadPhoto,
} from './index.ts';
import type { ClientEnvironment, HttpRequest, HttpResponse, KeyValueStore } from './index.ts';

const encoder = new TextEncoder();
const json = (status: number, body: unknown): HttpResponse => ({ status, headers: {}, body: encoder.encode(JSON.stringify(body)) });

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

const summaryBody = {
  employmentId: 'e1',
  job: { title: 'Officer', validFrom: '2025-01-01', isActing: false, position: { code: 'P1', title: 'Accounts Officer' }, grade: { code: 'G3', name: { en: 'Grade 3' } }, orgUnit: { code: 'FIN', name: { en: 'Finance', ur: 'مالیات' } }, branch: null, location: { code: 'HQ', name: { en: 'Head office' } }, manager: { employmentId: 'm1', employeeNo: 'E-9', name: 'Sara Ali' } },
  qualifications: [{ id: 'q1', kind: 'education', title: 'BSc', institution: 'U', startDate: null, endDate: null, expiryDate: null, gradeOrLevel: null }],
  photo: { fileId: null, mode: 'approval', waiting: true, personId: 'p1' },
  mobile: { documentsCacheAllowed: false, downloadAllowedTypes: ['pdf'], bankRevealSeconds: 20 },
};

describe('base64', () => {
  it('round-trips bytes of every length and refuses what is not base64', () => {
    for (const n of [0, 1, 2, 3, 4, 5, 255]) {
      const bytes = Uint8Array.from({ length: n }, (_, i) => (i * 37 + 11) % 256);
      expect([...(fromBase64(toBase64(bytes)) as Uint8Array)]).toEqual([...bytes]);
    }
    expect(toBase64(encoder.encode('Man'))).toBe('TWFu');
    expect(fromBase64('TWE')).toEqual(encoder.encode('Ma'));
    expect(fromBase64('not base64!')).toBeNull();
  });
});

describe('the profile (items 12, 13)', () => {
  it('reads the summary: the job with its names, the photo mode and the phone settings', () => {
    const s = readProfileSummary(summaryBody);
    expect(s.job?.orgUnit?.name.ur).toBe('مالیات');
    expect(s.job?.manager?.name).toBe('Sara Ali');
    expect(s.job?.branch).toBeNull();
    expect(s.photo).toEqual({ fileId: null, mode: 'approval', waiting: true, personId: 'p1' });
    expect(s.mobile).toEqual({ documentsCacheAllowed: false, downloadAllowedTypes: ['pdf'], bankRevealSeconds: 20 });
    expect(readProfileSummary({}).mobile.bankRevealSeconds).toBe(15);
    expect(readProfileSummary({}).photo.mode).toBe('approval');
  });

  it('fetches both reads at once and shows the identifiers only as the server masked them', async () => {
    const { api, sent } = rig([
      json(200, { employmentId: 'e1', employeeNo: 'E-1', status: 'active', person: { firstName: 'Ayesha' }, contacts: [{ id: 'c1', kind: 'mobile', value: '0300', isPrimary: true }], identifiers: [{ id: 'i1', kind: 'cnic', last4: '4567' }], addresses: [], relations: [] }),
      json(200, summaryBody),
    ]);
    const { profile, summary } = await fetchProfile(api);
    expect(sent.map((r) => r.path).sort()).toEqual(['/api/hrm/me/profile', '/api/hrm/me/profile/summary']);
    expect(profile.identifiers[0]).toMatchObject({ last4: '4567' });
    expect(summary.employmentId).toBe('e1');
  });

  it('reads the own accounts masked and asks the reveal endpoint for the full value', async () => {
    const { api, sent } = rig([
      json(200, { items: [{ id: 'a1', paymentMode: 'bank_transfer', accountTitle: 'Ayesha', iban: 'PK**********9876', accountNumber: null }] }),
      json(200, { id: 'a1', iban: 'PK36MEZN0000000000009876', accountNumber: null }),
      json(403, { title: 'errors.iam.step_up.required' }),
    ]);
    expect((await fetchBankAccounts(api))[0]).toMatchObject({ id: 'a1', iban: 'PK**********9876' });
    expect((await revealBankAccount(api, 'a1')).iban).toBe('PK36MEZN0000000000009876');
    expect(sent[1]?.path).toBe('/api/hrm/me/bank-accounts/a1/reveal');
    await expect(revealBankAccount(api, 'a1')).rejects.toMatchObject({ code: 'errors.iam.step_up.required' });
    expect(profileReasonCode('errors.iam.step_up.required')).toBe('step_up');
  });
});

describe('change requests (item 14)', () => {
  it('reads the rules, maps statuses to chips and the server codes to plain words', () => {
    const rules = readChangeRules({ kinds: [{ kind: 'contact', mode: 'direct' }, { kind: 'address', mode: 'approval' }, { kind: 'dependent', mode: 'x' }], contactKinds: ['mobile'], addressKinds: ['current'], relations: [{ code: 'child', name: { en: 'Child' } }], maritalStatuses: [] });
    expect(rules.kinds.map((k) => k.mode)).toEqual(['direct', 'approval', 'not_allowed']);
    expect(changeChip({ status: 'applied', returned: false })).toEqual({ code: 'applied', tone: 'ok' });
    expect(changeChip({ status: 'submitted', returned: true })).toEqual({ code: 'returned', tone: 'wait' });
    expect(changeChip({ status: 'rejected', returned: false }).tone).toBe('bad');
    expect(profileReasonCode('errors.hrm.ssp.kind_not_allowed')).toBe('kind_not_allowed');
    expect(profileReasonCode('errors.hrm.address.same_start')).toBe('same_start');
    expect(profileReasonCode('errors.something.odd')).toBe('generic');
  });

  it('checks only what is missing and sends trimmed values', async () => {
    expect(changeGaps({ kind: 'contact', entityId: null, proposed: { kind: 'mobile', value: '  ' } })).toEqual(['value']);
    expect(changeGaps({ kind: 'dependent', entityId: null, proposed: { relation: 'child' } })).toEqual(['fullName']);
    expect(changeGaps({ kind: 'address', entityId: null, proposed: { kind: 'current', address: { line1: ' ', city: '' } } })).toEqual(['address']);
    expect(changeGaps({ kind: 'marital_status', entityId: null, proposed: { maritalStatus: 'married' } })).toEqual([]);
    expect(changeGaps({ kind: 'photo', entityId: null, proposed: {} })).toEqual(['fileId']);
    const body = changeBody({ kind: 'address', entityId: null, proposed: { kind: 'current', address: { line1: ' 12 Garden Road ', city: '' } } });
    expect(body.proposed).toEqual({ kind: 'current', address: { line1: '12 Garden Road' } });
    const { api, sent } = rig([json(202, { id: 'c9', kind: 'address', status: 'submitted', instanceId: 'w1' })]);
    expect(await sendChange(api, { kind: 'address', entityId: null, proposed: { kind: 'current', address: { line1: 'x' } } })).toEqual({ id: 'c9', status: 'submitted', instanceId: 'w1' });
    expect(sent[0]?.path).toBe('/api/hrm/me/change-requests');
  });

  it('keeps drafts of form values only, never a photo, and erases them on request', async () => {
    const kv = memory();
    const drafts = new ChangeDrafts(kv);
    await drafts.save({ id: 'd1', kind: 'contact', entityId: null, proposed: { kind: 'mobile', value: '0300' }, savedAt: '2026-12-15T06:00:00Z' });
    await drafts.save({ id: 'd2', kind: 'photo', entityId: null, proposed: { fileId: 'f' }, savedAt: '2026-12-15T06:01:00Z' });
    expect((await drafts.list()).map((d) => d.id)).toEqual(['d1']);
    await drafts.remove('d1');
    expect(kv.data.size).toBe(0);
  });
});

describe('the photo (item 15)', () => {
  const png = (w: number, h: number) => {
    const b = new Uint8Array(40);
    b.set([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]);
    b.set([w >> 24, (w >> 16) & 255, (w >> 8) & 255, w & 255, h >> 24, (h >> 16) & 255, (h >> 8) & 255, h & 255], 16);
    return b;
  };
  const jpeg = (w: number, h: number, size: number) => {
    const b = new Uint8Array(size);
    b.set([0xff, 0xd8, 0xff, 0xc0, 0x00, 0x11, 0x08, h >> 8, h & 255, w >> 8, w & 255]);
    return b;
  };

  it('reads the size from the header and judges only size, resolution and flatness', () => {
    expect(readImageSize(png(640, 480))).toEqual({ kind: 'png', width: 640, height: 480 });
    expect(readImageSize(jpeg(1000, 800, 500))).toEqual({ kind: 'jpeg', width: 1000, height: 800 });
    expect(readImageSize(encoder.encode('hello'))).toBeNull();
    expect(photoProblems(encoder.encode('%PDF-1.7 not a picture'))).toEqual(['not_image']);
    expect(photoProblems(png(100, 100))).toEqual(['too_small']);
    expect(photoProblems(png(640, 480))).toEqual([]);
    expect(photoProblems(jpeg(1000, 1000, 5_000))).toEqual(['looks_flat']);
    expect(photoProblems(jpeg(1000, 1000, 150_000))).toEqual([]);
    expect(photoProblems(jpeg(3000, 3000, 2_500_000))).toEqual(['too_large']);
  });

  it('uploads to the person\'s own record and returns the file id', async () => {
    const calls: unknown[] = [];
    const uploader = { run: async (name: string, request: unknown) => { calls.push([name, request]); return { uploadId: 'u', fileId: 'f1', sent: 1 }; } };
    expect(await uploadPhoto(uploader as never, 'p1', png(640, 480), 'me.png')).toBe('f1');
    expect(calls[0]).toMatchObject(['photo.p1', { ownerType: 'hrm.person_photos', ownerId: 'p1', isSensitive: false }]);
    await expect(uploadPhoto({ run: async () => ({ uploadId: 'u', fileId: null, sent: 1 }) } as never, 'p1', png(640, 480), 'me.png')).rejects.toThrow();
  });
});
