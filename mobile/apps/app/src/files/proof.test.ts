import { ApiClient, OfflineError } from '@erp/mobile-api-client';
import type { ClientEnvironment, HttpResponse, Uploader } from '@erp/mobile-api-client';
import type { FilePort, PickResult } from './port';
import { ProofController } from './proof';

const encoder = new TextEncoder();
const json = (status: number, body: unknown): HttpResponse => ({ status, headers: {}, body: encoder.encode(JSON.stringify(body)) });

function rig(pick: PickResult, uploadError: Error | null = null) {
  const state = { offline: false };
  const env: ClientEnvironment = {
    transport: async (request) => {
      if (state.offline) throw new Error('network');
      return request.path.startsWith('/api/doc/attachments') ? json(200, [{ id: 'f1', fileName: 'proof.pdf' }]) : json(404, { title: 'errors.http.404' });
    },
    clock: { now: () => new Date('2026-12-15T04:00:00Z') },
    tokens: { read: async () => ({ accessToken: 'a', refreshToken: 'r', sessionId: 's' }), write: async () => undefined, clear: async () => undefined },
    device: { installId: 'i', platform: 'android', appVersion: '1.1.0', osVersion: '14', model: 'T' },
    sha256: async () => 'x',
  };
  const api = new ApiClient(env);
  const calls: unknown[] = [];
  const uploader = { run: async (name: string, request: unknown) => { if (state.offline) throw new OfflineError(new Error('network')); if (uploadError) throw uploadError; calls.push([name, request]); return { uploadId: 'u', fileId: 'f2', sent: 1 }; } } as unknown as Uploader;
  const files: FilePort = { pick: async () => pick, capture: async () => pick, share: async () => 'shared' };
  return { proof: new ProofController({ api: () => api, files, uploader: () => uploader }), calls, state };
}

const file: PickResult = { kind: 'file', file: { name: 'proof.pdf', contentType: 'application/pdf', bytes: encoder.encode('%PDF-1.7') } };

describe('proof files (S1.68c; R-1020, R-1072; FR-HRM-OFF-13)', () => {
  it('a picked file is uploaded to the record\'s own files and listed; the chosen mark of sensitivity is sent with it', async () => {
    const r = rig(file);
    expect(await r.proof.add('file', 'hrm.leave_requests', 'r1', true)).toEqual({ kind: 'added', name: 'proof.pdf' });
    expect(r.calls[0]).toMatchObject([expect.stringContaining('proof.hrm.leave_requests.r1'), { ownerType: 'hrm.leave_requests', ownerId: 'r1', isSensitive: true }]);
    expect(await r.proof.list('hrm.leave_requests', 'r1')).toMatchObject({ kind: 'server', value: [{ id: 'f1', fileName: 'proof.pdf' }] });
  });

  it('a cancelled pick, a denied camera and a too large picture add nothing; no connection says so; the server\'s refusal is a code the screen turns into words', async () => {
    for (const result of [{ kind: 'cancelled' }, { kind: 'denied' }, { kind: 'too_large' }] as PickResult[]) {
      const r = rig(result);
      expect((await r.proof.add('camera', 'hrm.regularization_requests', 'q1', false)).kind).toBe(result.kind);
      expect(r.calls).toHaveLength(0);
    }
    const off = rig(file);
    off.state.offline = true;
    expect(await off.proof.add('file', 'x', 'y', false)).toEqual({ kind: 'offline' }); // the upload itself found no connection
    expect(await off.proof.list('x', 'y')).toEqual({ kind: 'offline' });
    const refused = rig(file, Object.assign(new Error('x'), {}));
    expect((await refused.proof.add('file', 'x', 'y', false)).kind).toBe('refused');
  });
});
