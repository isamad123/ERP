import { EvidenceShelf, countEvidence, eventLocationView, evidencePreparer, isSignature, locationResultCode, plotTaskMap, rasterizeSignature, taskLocationBody } from './taskEvidence.ts';
import { checkpointRequest, queuedView, startRequest, submitGaps, submitRequest, taskReasonCode } from './tasks.ts';
import type { OutboxItem } from './outbox.ts';
import type { KeyValueStore } from './types.ts';

function memory(): KeyValueStore & { map: Map<string, string> } {
  const map = new Map<string, string>();
  return { map, get: async (k) => map.get(k) ?? null, set: async (k, v) => { map.set(k, v); }, remove: async (k) => { map.delete(k); } };
}

const TASK = '0193e1a0-0000-7000-8000-000000000001';
const item = (over: Partial<OutboxItem> = {}): OutboxItem => ({
  key: 'k1', command: 'hrm.task.submit', method: 'POST', path: `/api/hrm/tasks/${TASK}/submit`, body: {}, capturedAt: '2026-12-16T08:00:00.000Z', evidence: [], state: 'captured', attempts: 0,
  failures: 0, nextAttemptAt: null, reason: null, conflict: null, receivedAt: null, clockFlagged: false, skewSeconds: null, resultRef: null, replacesKey: null, ...over,
});

describe('task location events on the phone (S1.70b item 9; FR-HRM-MOB-91, TFA-37 to -43)', () => {
  it('TFA-39: a fix is sent with its accuracy and the mock signal; no fix says why; a reason travels with it', () => {
    expect(taskLocationBody({ latitude: 24.86123456, longitude: 67.00987654, accuracyM: 8.04, mock: true })).toEqual({ status: 'ok', latitude: 24.861235, longitude: 67.009877, accuracyM: 8, mockLocation: true });
    expect(taskLocationBody('services_disabled')).toEqual({ status: 'services_disabled', mockLocation: false });
    expect(taskLocationBody('permission_denied', ' The gate moved ')).toEqual({ status: 'unavailable', mockLocation: false, reason: 'The gate moved' });
  });

  it('TFA-35, -38: an action takes the position only when given one, drops it from the phone\'s copy after the answer, and keeps the verdict', () => {
    const plain = startRequest(TASK);
    expect(plain.body).toEqual({});
    expect(plain.redactOnSettle).toBeUndefined();
    const located = checkpointRequest(TASK, 'c1', 'Done', undefined, { location: taskLocationBody({ latitude: 1, longitude: 2, accuracyM: 5, mock: false }) });
    expect(located.body).toMatchObject({ note: 'Done', location: { status: 'ok' } });
    expect(located.redactOnSettle).toEqual(['location']);
    expect(located.keepFromAnswer).toEqual(['location']);
  });

  it('TFA-43, OFF-08: before the answer an event is "captured on this device, not yet validated"; after it, the server\'s verdict and distance, never a position', () => {
    const waiting = eventLocationView(item({ body: { location: { status: 'ok', latitude: 1, longitude: 2 } } }));
    expect(waiting).toMatchObject({ state: 'waiting', sent: 'position' });
    expect(eventLocationView(item({ state: 'accepted', body: {}, detail: { location: { result: 'outside', flagged: true, distanceM: 150 } } }))).toEqual({ state: 'checked', sent: null, result: 'outside', flagged: true, distanceM: 150 });
    expect(eventLocationView(item({ state: 'rejected', detail: { result: 'outside', distanceM: 300 } }))).toMatchObject({ state: 'checked', result: 'outside', distanceM: 300 });
    expect(eventLocationView(item())).toMatchObject({ state: 'none' });
    expect(locationResultCode('mock_suspected')).toBe('mock_suspected');
    expect(locationResultCode('22.5')).toBe('other');
    expect(queuedView(item({ evidence: ['a', 'b'], body: { location: { status: 'unavailable' } } }))).toMatchObject({ evidence: 2, location: { state: 'waiting', sent: 'unavailable' } });
  });

  it('MUX-08: the refusals of evidence and notices have plain words', () => {
    expect(taskReasonCode('errors.hrm.location.notice_not_acknowledged')).toBe('notice');
    expect(taskReasonCode('errors.sync.upload.too_large')).toBe('evidence_too_large');
    expect(taskReasonCode('errors.client.evidence_missing')).toBe('evidence_missing');
    expect(taskReasonCode('errors.document.invalid')).toBe('evidence_file_invalid');
  });
});

describe('the evidence shelf (S1.70b items 7, 8, 11, 12; FR-HRM-OFF-13, MOB-93)', () => {
  const photo = (ref: string, over: object = {}) => ({ ref, ownerType: 'hrm.tasks', ownerId: TASK, kind: 'photo' as const, name: `${ref}.jpg`, contentType: 'image/jpeg', takenAt: '2026-12-16T08:00:00Z', checkpointId: null, ...over });

  it('OFF-13: a file waits in the store until the upload is confirmed, then its bytes leave the phone; an accepted action drops it; a draft stays', async () => {
    const kv = memory();
    const shelf = new EvidenceShelf(kv);
    expect(await shelf.add(photo('p1'), new Uint8Array([1, 2, 3]))).toBe(true);
    expect(await shelf.add(photo('p2'), new Uint8Array([4]))).toBe(true);
    expect(await shelf.bytes('p1')).toEqual(new Uint8Array([1, 2, 3]));
    await shelf.uploaded('p1', 'file-1');
    expect(await shelf.bytes('p1')).toBeNull();
    expect((await shelf.of(TASK)).find((i) => i.ref === 'p1')).toMatchObject({ fileId: 'file-1', size: 3 });
    expect((await shelf.drafts(TASK, [item({ evidence: ['p1'] })])).map((i) => i.ref)).toEqual(['p2']);
    expect(await shelf.prune([item({ evidence: ['p1'], state: 'accepted' })])).toBe(1);
    expect((await shelf.of(TASK)).map((i) => i.ref)).toEqual(['p2']);
    // A refused action gives its files back as drafts (the person sends again, or removes them).
    expect((await shelf.drafts(TASK, [item({ evidence: ['p2'], state: 'rejected' })])).map((i) => i.ref)).toEqual(['p2']);
    await shelf.remove('p2');
    expect(await shelf.all()).toEqual([]);
    expect(kv.map.size).toBe(1); // only the empty index
  });

  it('a task keeps at most 20 files waiting; sign-out or wipe clears everything with the store', async () => {
    const kv = memory();
    const shelf = new EvidenceShelf(kv);
    for (let i = 0; i < 20; i += 1) expect(await shelf.add(photo(`p${i}`), new Uint8Array([i]))).toBe(true);
    expect(await shelf.add(photo('one-more'), new Uint8Array([1]))).toBe(false);
    await shelf.clear();
    expect(kv.map.size).toBe(0);
  });

  it('counts the evidence the phone knows of: waiting files and the cleaned pictures and documents the server holds', () => {
    expect(countEvidence([{ ...photo('a'), size: 1, fileId: null }, { ...photo('s', { kind: 'signature' }), size: 1, fileId: null }],
      [{ documentType: 'task_photo', contentType: 'image/png' }, { documentType: 'task_photo', contentType: 'application/pdf' }, { documentType: 'task_document', contentType: 'application/pdf' }]))
      .toEqual({ photos: 2, documents: 1, signature: true });
  });

  it('TFA-19, -29: the submission gaps count the evidence and ask the recipient\'s name with a signature; the body carries the name, never a file list', () => {
    const task = { checkpoints: [], evidenceRules: { photos: 2, documents: 0, signature: true, summaryRequired: false, workMinutesRequired: false } };
    expect(submitGaps(task, {})).toEqual(['photos', 'signature']);
    expect(submitGaps(task, {}, [], { photos: 2, documents: 0, signature: true })).toEqual(['recipient_name']);
    expect(submitGaps(task, { recipientName: 'Ali' }, [], { photos: 2, documents: 0, signature: true })).toEqual([]);
    const request = submitRequest(TASK, { recipientName: ' Ali Raza ', summary: 'ok' }, { evidence: ['p1', 's1'] });
    expect(request.body).toEqual({ summary: 'ok', recipientName: 'Ali Raza' });
    expect(request.evidence).toEqual(['p1', 's1']);
  });

  it('OFF-13: the preparer uploads what is still on the phone (once, by its own name), drops the bytes, and names the signature\'s file; a lost file refuses the action', async () => {
    const shelf = new EvidenceShelf(memory());
    await shelf.add(photo('p1'), new Uint8Array([1]));
    await shelf.add(photo('s1', { kind: 'signature', name: 'signature.jpg' }), new Uint8Array([2]));
    const uploads: { name: string; documentType: string; isSensitive: boolean }[] = [];
    const prepare = evidencePreparer(shelf, async (name, request, recorded) => { uploads.push({ name, documentType: request.documentType, isSensitive: request.isSensitive }); await recorded(`file-${uploads.length}`); return `file-${uploads.length}`; });
    const body = await prepare(item({ body: { summary: 'ok' }, evidence: ['p1', 's1'] }));
    expect(body).toEqual({ summary: 'ok', signatureFileId: 'file-2' });
    expect(uploads).toEqual([{ name: 'task.p1', documentType: 'task_photo', isSensitive: true }, { name: 'task.s1', documentType: 'task_signature', isSensitive: true }]);
    expect(await shelf.bytes('p1')).toBeNull();
    // Run again (an app killed after the uploads): nothing is uploaded twice.
    await prepare(item({ body: { summary: 'ok' }, evidence: ['p1', 's1'] }));
    expect(uploads).toHaveLength(2);
    await expect(prepare(item({ evidence: ['gone'] }))).rejects.toMatchObject({ code: 'errors.client.evidence_missing' });
  });
});

describe('the signature and the task map (S1.70b items 8 and 10)', () => {
  it('a signature is black strokes on white pixels; a tap is not a signature', () => {
    const pixels = rasterizeSignature([[{ x: 1, y: 5 }, { x: 8, y: 5 }]], 10, 10, 2);
    const at = (x: number, y: number) => pixels[(y * 10 + x) * 4];
    expect(at(4, 5)).toBe(0);
    expect(at(4, 0)).toBe(255);
    expect(pixels[(5 * 10 + 4) * 4 + 3]).toBe(255); // opaque
    expect(isSignature([[{ x: 1, y: 1 }]])).toBe(false);
    expect(isSignature([[{ x: 1, y: 1 }, { x: 2, y: 2 }, { x: 3, y: 3 }], [{ x: 4, y: 4 }, { x: 5, y: 5 }]])).toBe(true);
  });

  it('MOB-92: the assigned circle sits in the middle, north is up and east is right, and everything fits', () => {
    const centre = { latitude: 24.86, longitude: 67.01, radiusM: 100 };
    const north = { latitude: 24.86 + 200 / 111_195, longitude: 67.01 };
    const east = { latitude: 24.86, longitude: 67.01 + 100 / (111_195 * Math.cos((24.86 * Math.PI) / 180)) };
    const plot = plotTaskMap(centre, [north, east], 200);
    expect(plot.place).toMatchObject({ x: 100, y: 100 });
    expect(plot.points[0]?.y).toBeLessThan(100);
    expect(plot.points[0]?.x).toBeCloseTo(100, 3);
    expect(plot.points[1]?.x).toBeGreaterThan(100);
    for (const p of plot.points) { expect(p.x).toBeGreaterThanOrEqual(0); expect(p.x).toBeLessThanOrEqual(200); expect(p.y).toBeGreaterThanOrEqual(0); expect(p.y).toBeLessThanOrEqual(200); }
    expect(plot.place?.r ?? 0).toBeCloseTo(100 / plot.metresPerPixel, 5);
    expect(plotTaskMap(null, [], 200)).toEqual({ place: null, points: [], metresPerPixel: 1 });
  });
});

describe('the signature picture (S1.70b item 8)', () => {
  it('is a valid one-bit PNG whose pixels are the drawn strokes (decoded with Node\'s own zlib)', async () => {
    const { inflateSync } = await import('node:zlib');
    const { signaturePng } = await import('./taskEvidence.ts');
    const png = signaturePng([[{ x: 0, y: 1 }, { x: 15, y: 1 }]], 16, 4, 2);
    expect([...png.subarray(0, 8)]).toEqual([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]);
    const view = new DataView(png.buffer, png.byteOffset);
    expect(view.getUint32(16)).toBe(16);
    expect(view.getUint32(20)).toBe(4);
    const idatLength = view.getUint32(33);
    const raw = inflateSync(png.subarray(41, 41 + idatLength)); // throws on a bad Adler-32 or block
    expect(raw.length).toBe(4 * 3);
    expect([...raw.subarray(3, 6)]).toEqual([0, 0, 0]); // row 1: filter 0, then sixteen black pixels
    expect([...raw.subarray(9, 12)]).toEqual([0, 0xff, 0xff]); // row 3: white
  });
});

describe('the review fixes of part b (S1.70b review M1, L2, L3)', () => {
  const photo = (ref: string, kind: 'photo' | 'signature' = 'photo') => ({ ref, ownerType: 'hrm.tasks', ownerId: TASK, kind, name: `${ref}.jpg`, contentType: 'image/jpeg', takenAt: '2026-12-16T08:00:00Z', checkpointId: null });

  it('M1: a task that no longer takes files (403) sends the action without them and without a file id, the files stay as drafts; a refused file still refuses the action', async () => {
    const { ApiError } = await import('./errors.ts');
    const shelf = new EvidenceShelf(memory());
    await shelf.add(photo('p1'), new Uint8Array([1]));
    await shelf.add(photo('s1', 'signature'), new Uint8Array([2]));
    const forbidden = evidencePreparer(shelf, async () => { throw new ApiError(403, 'errors.document.forbidden'); });
    expect(await forbidden(item({ body: { comment: 'nearly done', signatureFileId: 'old' }, evidence: ['p1', 's1'] }))).toEqual({ comment: 'nearly done' });
    expect(await shelf.bytes('p1')).not.toBeNull();
    const tooLarge = evidencePreparer(shelf, async () => { throw new ApiError(400, 'errors.sync.upload.too_large'); });
    await expect(tooLarge(item({ evidence: ['p1'] }))).rejects.toMatchObject({ code: 'errors.sync.upload.too_large' });
    const typeRefused = evidencePreparer(shelf, async () => { throw new ApiError(403, 'errors.document.type_not_allowed'); });
    await expect(typeRefused(item({ evidence: ['p1'] }))).rejects.toMatchObject({ code: 'errors.document.type_not_allowed' });
  });

  it('S1.76a R-1970: a customer that is shut says nothing about the task: the action is never sent without its files because of it', async () => {
    const { ApiError } = await import('./errors.ts');
    const shelf = new EvidenceShelf(memory());
    await shelf.add(photo('s1', 'signature'), new Uint8Array([2]));
    for (const [status, code] of [[403, 'errors.tenant.locked'], [403, 'errors.licence.locked'], [403, 'errors.tenant.read_only'], [404, 'errors.tenant.not_found'],
      [403, 'errors.iam.device.blocked'], [403, 'errors.iam.device.not_licensed'], [426, 'errors.iam.device.update_required']] as const) {
      const shut = evidencePreparer(shelf, async () => { throw new ApiError(status, code); });
      await expect(shut(item({ evidence: ['s1'] }))).rejects.toMatchObject({ code });
    }
    expect(await shelf.bytes('s1')).not.toBeNull();
    expect(await evidencePreparer(shelf, async () => 'file-1')(item({ evidence: ['s1'] }))).toEqual({ signatureFileId: 'file-1' });
  });

  it('S1.76a R-1978: a plain 403 or 404 without the server\'s own words (a firewall that lets no files through) never sends the action without its files: it waits with them', async () => {
    const { ApiError } = await import('./errors.ts');
    const shelf = new EvidenceShelf(memory());
    await shelf.add(photo('p1'), new Uint8Array([1]));
    for (const status of [403, 404]) {
      const firewall = evidencePreparer(shelf, async () => { throw new ApiError(status, `errors.http.${status}`); });
      await expect(firewall(item({ evidence: ['p1'] }))).rejects.toMatchObject({ status: 503, code: 'errors.tenant.unavailable' }); // the outbox tries again after a 503
    }
    expect(await shelf.bytes('p1')).not.toBeNull();
    const gone = evidencePreparer(shelf, async () => { throw new ApiError(404, 'errors.document.not_found'); }); // the server's own word about the task
    expect(await gone(item({ body: { comment: 'x' }, evidence: ['p1'] }))).toEqual({ comment: 'x' });
  });

  it('L3: the file id is recorded before the uploader forgets the upload, so a second run never uploads again', async () => {
    const shelf = new EvidenceShelf(memory());
    await shelf.add(photo('p1'), new Uint8Array([1]));
    let uploads = 0;
    const killed = evidencePreparer(shelf, async (_name, _request, recorded) => { uploads += 1; await recorded('file-1'); throw new Error('killed before the uploader forgot its state'); });
    await expect(killed(item({ evidence: ['p1'] }))).rejects.toThrow('killed');
    await evidencePreparer(shelf, async () => { uploads += 1; return 'file-2'; })(item({ evidence: ['p1'] }));
    expect(uploads).toBe(1);
    expect((await shelf.all())[0]?.fileId).toBe('file-1');
  });

  it('L2: an upload\'s note and the next photograph written at the same time both stay', async () => {
    const shelf = new EvidenceShelf(memory());
    await shelf.add(photo('p1'), new Uint8Array([1]));
    await Promise.all([shelf.uploaded('p1', 'file-1'), shelf.add(photo('p2'), new Uint8Array(1000).fill(2)), shelf.add(photo('p3'), new Uint8Array([3]))]);
    const all = await shelf.all();
    expect(all.map((i) => i.ref).sort()).toEqual(['p1', 'p2', 'p3']);
    expect(all.find((i) => i.ref === 'p1')?.fileId).toBe('file-1');
  });
});
