import { createHash } from 'node:crypto';
import { ApiClient, ApiError, OfflineError, Uploader } from './index.ts';
import type { HttpRequest, HttpResponse } from './index.ts';

const encoder = new TextEncoder();
const json = (status: number, body: unknown): HttpResponse => ({ status, headers: {}, body: encoder.encode(JSON.stringify(body)) });
const sha256 = async (b: Uint8Array) => createHash('sha256').update(b).digest('hex');

/** A server that keeps uploads as the real one does: one per key, pieces, an end. `lose` drops the answer of the next matching request after the server acted. */
function server() {
  const uploads = new Map<string, { status: string; pieces: Set<number>; count: number }>();
  const byKey = new Map<string, string>();
  const bodies = new Map<string, unknown>();
  const requests: HttpRequest[] = [];
  let lose: ((r: HttpRequest) => boolean) | null = null;
  const act = (r: HttpRequest): HttpResponse => {
    if (r.path === '/api/sync/uploads') {
      const key = r.headers['idempotency-key'] as string;
      let id = byKey.get(key);
      if (id && bodies.get(key) !== r.body) return json(422, { title: 'errors.sync.idempotency_key_reused' }); // no receipt, as the real server
      bodies.set(key, r.body);
      if (!id) {
        id = `u${uploads.size + 1}`;
        byKey.set(key, id);
        uploads.set(id, { status: 'open', pieces: new Set(), count: Math.ceil((JSON.parse(r.body as string) as { size: number }).size / 4) });
      }
      return json(201, { key, outcome: 'accepted', resultRef: id });
    }
    const [, id = '', rest] = /^\/api\/sync\/uploads\/([^/]+)(?:\/(.*))?$/.exec(r.path) ?? [];
    const u = uploads.get(id);
    if (!u) return json(404, { title: 'errors.document.not_found' });
    if (!rest) return json(200, { status: u.status, missing: u.status === 'open' ? Array.from({ length: u.count }, (_, i) => i).filter((i) => !u.pieces.has(i)) : [] });
    if (u.status === 'complete') return json(200, { fileId: `file-${id}` });
    if (u.status !== 'open') return json(409, { title: 'errors.sync.upload.closed' });
    if (rest === 'complete') { u.status = 'complete'; return json(200, { fileId: `file-${id}` }); }
    u.pieces.add(Number(rest.split('/')[1]));
    return json(200, {});
  };
  const api = new ApiClient({
    transport: async (r) => {
      requests.push(r);
      const answer = act(r);
      if (lose?.(r)) { lose = null; throw new Error('connection lost'); }
      return answer;
    },
    clock: { now: () => new Date('2026-12-23T08:00:00Z') },
    tokens: { read: async () => ({ accessToken: 'a', refreshToken: 'r', sessionId: 's' }), write: async () => undefined, clear: async () => undefined },
    device: { installId: 'i', platform: 'android', appVersion: '1.1.0', osVersion: '14', model: 'T' },
    sha256,
  });
  const kept = new Map<string, string>();
  const kv = { get: async (k: string) => kept.get(k) ?? null, set: async (k: string, v: string) => { kept.set(k, v); }, remove: async (k: string) => { kept.delete(k); } };
  let n = 0;
  return { uploads, requests, kept, uploader: () => new Uploader(api, kv, sha256, 4, () => `upload-key-${++n}`), loseAnswerOf: (match: (r: HttpRequest) => boolean) => { lose = match; } };
}

const request = (text = 'twelve bytes') => ({ ownerType: 'hrm.tasks', ownerId: 't', fileName: 'p.jpg', isSensitive: true, bytes: encoder.encode(text) });

describe('chunked upload over a bad network (FR-HRM-OFF-13, OFF-16, FR-KRN-SYN-07)', () => {
  it('S1.76a R-1791: a lost answer to the open is asked for again with the same key: one upload on the server', async () => {
    const s = server();
    s.loseAnswerOf((r) => r.path === '/api/sync/uploads');
    await expect(s.uploader().run('p', request())).rejects.toBeInstanceOf(OfflineError);
    const done = await s.uploader().run('p', request());
    expect(done.fileId).toBe('file-u1');
    expect(s.uploads.size).toBe(1);
    expect(s.kept.size).toBe(0);
  });

  it('S1.76a R-1790: an upload the server ended while the phone was away is started again from the first piece', async () => {
    const s = server();
    s.loseAnswerOf((r) => r.path.endsWith('/chunks/1'));
    await expect(s.uploader().run('p', request())).rejects.toBeInstanceOf(OfflineError);
    s.uploads.get('u1')!.status = 'expired';
    expect(await s.uploader().run('p', request())).toMatchObject({ fileId: 'file-u2', sent: 3 });
  });

  it('S1.76a R-1790: one that runs out between two pieces, and one the server forgot, are started again too', async () => {
    const s = server();
    s.loseAnswerOf((r) => r.path.endsWith('/chunks/0'));
    await expect(s.uploader().run('p', request())).rejects.toBeInstanceOf(OfflineError);
    s.uploads.delete('u1');
    expect((await s.uploader().run('p', request())).fileId).toBe('file-u1');
    const t = server();
    const seen = t.requests;
    const run = t.uploader().run('p', request(), (sent) => { if (sent === 1 && t.uploads.size === 1) t.uploads.get('u1')!.status = 'expired'; });
    expect((await run).fileId).toBe('file-u2');
    expect(seen.filter((r) => r.path === '/api/sync/uploads')).toHaveLength(2);
  });

  it('a server that ends every upload is reported, not asked for ever', async () => {
    const s = server();
    const run = s.uploader().run('p', request(), () => { for (const u of s.uploads.values()) u.status = 'expired'; });
    await expect(run).rejects.toMatchObject({ code: 'errors.sync.upload.closed' });
    expect(s.uploads.size).toBe(2);
  });

  it('another file under the same name is another upload', async () => {
    const s = server();
    s.loseAnswerOf((r) => r.path.endsWith('/chunks/0'));
    await expect(s.uploader().run('p', request())).rejects.toBeInstanceOf(OfflineError);
    expect(await s.uploader().run('p', request('other bytes!'))).toMatchObject({ fileId: 'file-u2', sent: 3 });
  });

  it('S1.76a (review L2): a key the server refuses as reused (the same bytes under another file name) is replaced in the same run, not asked with for ever', async () => {
    const s = server();
    s.loseAnswerOf((r) => r.path === '/api/sync/uploads');
    await expect(s.uploader().run('p', request())).rejects.toBeInstanceOf(OfflineError);
    expect(await s.uploader().run('p', { ...request(), fileName: 'again.jpg' })).toMatchObject({ fileId: 'file-u2', sent: 3 });
    expect(s.requests.filter((r) => r.path === '/api/sync/uploads').map((r) => r.headers['idempotency-key'])).toEqual(['upload-key-1', 'upload-key-1', 'upload-key-2']);
    expect(s.kept.size).toBe(0);
  });

  it('a refused open is the end of its key: the next run asks with a new one', async () => {
    const kept = new Map<string, string>();
    const keys: string[] = [];
    const api = { command: async (_m: string, _p: string, _b: unknown, o: { idempotencyKey: string }) => { keys.push(o.idempotencyKey); throw new ApiError(429, 'errors.sync.upload.too_many_open', { receipt: { key: o.idempotencyKey, outcome: 'rejected' } }); } };
    const kv = { get: async (k: string) => kept.get(k) ?? null, set: async (k: string, v: string) => { kept.set(k, v); }, remove: async (k: string) => { kept.delete(k); } };
    const uploader = new Uploader(api as unknown as ApiClient, kv, sha256, 4, () => `key-${keys.length}`);
    await expect(uploader.run('p', request())).rejects.toMatchObject({ code: 'errors.sync.upload.too_many_open' });
    await expect(uploader.run('p', request())).rejects.toMatchObject({ code: 'errors.sync.upload.too_many_open' });
    expect(keys).toEqual(['key-0', 'key-1']);
  });
});
