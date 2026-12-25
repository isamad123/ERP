// Field task evidence and location events on the phone (slice S1.70b Build items 7 to 12; FR-HRM-MOB-91 to -93, TFA-29, -31, -35, -37 to -43, OFF-05, OFF-13, MSEC-06; R-1430 to R-1449).
// It holds NO business rule (MOB-02): whether a position is inside, whether a submission is complete and whether a file is acceptable are the server's answers. Here are only:
//   - the location a task event sends (`location` of runbook section 11) and the plain words of the server's verdict;
//   - the evidence shelf: photographs, documents and the recipient's signature kept in the encrypted store until the server confirms their upload, then dropped (only a small note of the
//     file's id stays until the action that names it is settled);
//   - the outbox preparer that uploads an action's evidence, resumably, just before the action is sent;
//   - the signature drawn on screen turned into a small PNG (no library);
//   - the plot of the task's assigned place and the person's own recorded points (the task map, finding 6), with no tiles.
// No position is ever logged, kept after the server answered, or written anywhere but the request body that carries it.
import type { ApiClient } from './client.ts';
import { ApiError, notJudged } from './errors.ts';
import type { Fix, NoFix } from './attendance.ts';
import type { OutboxItem, OutboxPreparer } from './outbox.ts';
import type { KeyValueStore } from './types.ts';
import { fromBase64, toBase64 } from './base64.ts';

const str = (v: unknown): string | null => (typeof v === 'string' && v.length > 0 ? v : null);
const num = (v: unknown): number | null => (typeof v === 'number' && Number.isFinite(v) ? v : null);
const obj = (v: unknown): Record<string, unknown> => (typeof v === 'object' && v !== null && !Array.isArray(v) ? (v as Record<string, unknown>) : {});
const round = (n: number, places: number) => Math.round(n * 10 ** places) / 10 ** places;

// ------------------------------------------------------------------ location events (Build item 9)
/** The task events a type may take a position at (S1.67a `TaskEventKinds`). */
export type TaskEvent = 'start' | 'progress' | 'checkpoint' | 'submission';

/** What the phone sends as `location` of a task event: a position when it has one, else why there is none (the server's policy decides what follows). */
export function taskLocationBody(location: Fix | NoFix, reason?: string | null): Record<string, unknown> {
  const fix = typeof location === 'object' ? location : null;
  const body: Record<string, unknown> = { status: fix ? 'ok' : location === 'services_disabled' ? 'services_disabled' : 'unavailable', mockLocation: fix?.mock === true };
  if (fix) {
    body.latitude = round(fix.latitude, 6);
    body.longitude = round(fix.longitude, 6);
    body.accuracyM = round(Math.max(0, fix.accuracyM), 1);
  }
  const why = reason?.trim();
  if (why) body.reason = why.slice(0, 500);
  return body;
}

/**
 * The verdict a person sees for a task event with a location (MUX-08): what the phone sent (before the answer: "captured on this device, not yet validated") and the server's result
 * with the distance outside. Never a position: the phone's copy of the body loses `location` once the server answered (`redactOnSettle`), and the server never answers one.
 */
export interface EventLocationView {
  /** `waiting`: sent with the action and not validated yet; `checked`: the server's verdict is `result`; `none`: the action carried no location. */
  state: 'waiting' | 'checked' | 'none';
  /** What the phone sent while waiting: a position, or why there was none. */
  sent: 'position' | 'unavailable' | 'services_disabled' | null;
  result: string | null;
  flagged: boolean;
  distanceM: number | null;
}

export function eventLocationView(item: Pick<OutboxItem, 'body' | 'detail' | 'state'>): EventLocationView {
  const sent = obj(obj(item.body).location);
  const verdict = obj(obj(item.detail).location);
  const result = str(verdict.result);
  if (result) return { state: 'checked', sent: null, result, flagged: verdict.flagged === true, distanceM: num(verdict.distanceM) };
  const refusal = str(obj(item.detail).result); // a refused event's verdict (`result`, `distanceM` of the problem)
  if (refusal) return { state: 'checked', sent: null, result: refusal, flagged: true, distanceM: num(obj(item.detail).distanceM) };
  const status = str(sent.status);
  if (!status || (item.state !== 'captured' && item.state !== 'uploading')) return { state: 'none', sent: null, result: null, flagged: false, distanceM: null };
  return { state: 'waiting', sent: status === 'ok' ? 'position' : status === 'services_disabled' ? 'services_disabled' : 'unavailable', result: null, flagged: false, distanceM: null };
}

/** The text key (under `tf.loc.*`) of a server verdict: inside, outside with the distance, accuracy insufficient, unavailable, services off, mock suspected, not validated. */
export function locationResultCode(result: string | null): string {
  const known = ['inside', 'outside', 'accuracy_insufficient', 'location_unavailable', 'services_disabled', 'mock_suspected', 'not_validated', 'unrecognized_location'];
  return result && known.includes(result) ? result : 'other';
}

// ------------------------------------------------------------------ the evidence shelf (Build items 7, 8, 11, 12)
export type EvidenceKind = 'photo' | 'document' | 'signature';

/** The document types of a task's files (S1.67a `TaskNames`): the server counts a photograph only as a cleaned JPEG or PNG of `task_photo`. */
export const EVIDENCE_DOCUMENT_TYPES: Record<EvidenceKind, string> = { photo: 'task_photo', document: 'task_document', signature: 'task_signature' };
export const TASK_OWNER_TYPE = 'hrm.tasks';
export const CHECKLIST_OWNER_TYPE = 'hrm.checklist_items';

/** At most this many files wait on the phone for one task (a recommendation, R-1436: the server takes at most 50 of a kind; the phone's store stays small). */
export const SHELF_MAX_PER_TASK = 20;
/** A document picked from the phone (pdf or a picture) weighs at most this much (the S1.68c proof limit, R-1117; the server's attachment limit always applies too). */
export const DOCUMENT_MAX_BYTES = 5_000_000;
export const DOCUMENT_TYPES = ['application/pdf', 'image/jpeg', 'image/png'];

export interface ShelfItem {
  /** The phone's own name of the file (random), the reference an outbox item names in `evidence`. */
  ref: string;
  /** The record the file belongs to: a task (owner type `hrm.tasks`), or a checklist item (`hrm.checklist_items`). */
  ownerType: string;
  ownerId: string;
  kind: EvidenceKind;
  name: string;
  contentType: string;
  size: number;
  takenAt: string;
  /** The checkpoint the person took it at, when they did (shown beside the checkpoint; the server keeps every file on the task). */
  checkpointId: string | null;
  /** The server's file id once the upload completed; the bytes are gone from the phone from then on. */
  fileId: string | null;
}

const INDEX = 'hrm.tasks.ev.index';
const BYTES = 'hrm.tasks.ev.bytes.';

/**
 * The files a person took or picked for their tasks, waiting in the encrypted store (FR-HRM-OFF-13, MOB-93; R-1433): the bytes stay only until the server confirms the upload, the item
 * itself until the action that names it is accepted (or the person removes it before sending). The store is erased at sign-out and wipe with everything else (S1.65c).
 */
export class EvidenceShelf {
  constructor(private readonly kv: KeyValueStore) {}

  /**
   * Every change of the index goes through one queue per store (review S1.70b L2): a background upload recording its file id and the person adding the next photograph never
   * overwrite each other's change.
   */
  private serial<T>(work: () => Promise<T>): Promise<T> {
    const before = queues.get(this.kv) ?? Promise.resolve();
    const run = before.then(work, work);
    queues.set(this.kv, run.then(() => undefined, () => undefined));
    return run;
  }

  async all(): Promise<ShelfItem[]> {
    const raw = await this.kv.get(INDEX);
    if (!raw) return [];
    try {
      const parsed = JSON.parse(raw) as unknown;
      return Array.isArray(parsed) ? parsed.filter((i): i is ShelfItem => typeof i === 'object' && i !== null && typeof (i as ShelfItem).ref === 'string') : [];
    } catch {
      return [];
    }
  }

  private async save(items: ShelfItem[]): Promise<void> {
    await this.kv.set(INDEX, JSON.stringify(items));
  }

  async of(ownerId: string): Promise<ShelfItem[]> {
    return (await this.all()).filter((i) => i.ownerId === ownerId);
  }

  /** Keeps a taken or picked file. Refused (false) when the record already has `SHELF_MAX_PER_TASK` files waiting. */
  async add(item: Omit<ShelfItem, 'fileId' | 'size'>, bytes: Uint8Array): Promise<boolean> {
    if ((await this.all()).filter((i) => i.ownerId === item.ownerId).length >= SHELF_MAX_PER_TASK) return false;
    await this.kv.set(BYTES + item.ref, toBase64(bytes)); // the large write first, outside the index's queue
    return this.serial(async () => {
      const all = await this.all();
      if (all.filter((i) => i.ownerId === item.ownerId).length >= SHELF_MAX_PER_TASK) {
        await this.kv.remove(BYTES + item.ref);
        return false;
      }
      await this.save([...all, { ...item, size: bytes.length, fileId: null }]);
      return true;
    });
  }

  async bytes(ref: string): Promise<Uint8Array | null> {
    const raw = await this.kv.get(BYTES + ref);
    return raw ? fromBase64(raw) : null;
  }

  /** The person removed or retook a file before it was sent: it leaves the phone. A file already on the server stays there (the server decides about it). */
  async remove(ref: string): Promise<void> {
    await this.serial(async () => {
      await this.kv.remove(BYTES + ref);
      await this.save((await this.all()).filter((i) => i.ref !== ref));
    });
  }

  /** The server confirmed the upload: the bytes are deleted from the phone at once (the original is never kept, Build item 7); only the file id stays. */
  async uploaded(ref: string, fileId: string): Promise<void> {
    await this.serial(async () => {
      await this.save((await this.all()).map((i) => (i.ref === ref ? { ...i, fileId } : i)));
      await this.kv.remove(BYTES + ref);
    });
  }

  /**
   * Drops what is settled: a file named by an accepted action, and a file already uploaded that no waiting or refused action names any more. A file no action names yet is the
   * person's draft and stays (an interrupted capture or a restart keeps it).
   */
  async prune(items: readonly Pick<OutboxItem, 'evidence' | 'state'>[]): Promise<number> {
    return this.serial(() => this.pruneNow(items));
  }

  private async pruneNow(items: readonly Pick<OutboxItem, 'evidence' | 'state'>[]): Promise<number> {
    const named = new Map<string, string>();
    for (const i of items) for (const ref of i.evidence) if (named.get(ref) !== 'open') named.set(ref, i.state === 'accepted' || i.state === 'in_review' ? 'done' : 'open');
    const all = await this.all();
    const keep = all.filter((i) => {
      const state = named.get(i.ref);
      if (state === 'done') return false;
      return !(state === undefined && i.fileId !== null);
    });
    for (const gone of all.filter((i) => !keep.includes(i))) await this.kv.remove(BYTES + gone.ref);
    if (keep.length !== all.length) await this.save(keep);
    return all.length - keep.length;
  }

  /** The drafts of a record: files no queued action names yet (what the next action will carry). */
  async drafts(ownerId: string, items: readonly Pick<OutboxItem, 'evidence' | 'state'>[]): Promise<ShelfItem[]> {
    const named = new Set(items.filter((i) => i.state !== 'rejected').flatMap((i) => i.evidence));
    return (await this.of(ownerId)).filter((i) => !named.has(i.ref));
  }

  async clear(): Promise<void> {
    await this.serial(async () => {
      for (const i of await this.all()) await this.kv.remove(BYTES + i.ref);
      await this.kv.remove(INDEX);
    });
  }
}

/** The shelf's write queue of each store (review S1.70b L2). */
const queues = new WeakMap<KeyValueStore, Promise<void>>();

/** What a submission brings in evidence, counted on the phone from the person's waiting files and the files the server already holds for the task (a hint; the server counts again). */
export interface EvidenceCount {
  photos: number;
  documents: number;
  signature: boolean;
}

export function countEvidence(shelf: readonly ShelfItem[], onServer: readonly { documentType: string | null; contentType: string | null }[] = []): EvidenceCount {
  const photoTypes = ['image/jpeg', 'image/png'];
  return {
    photos: shelf.filter((i) => i.kind === 'photo').length + onServer.filter((f) => f.documentType === EVIDENCE_DOCUMENT_TYPES.photo && photoTypes.includes(f.contentType ?? '')).length,
    documents: shelf.filter((i) => i.kind === 'document').length + onServer.filter((f) => f.documentType === EVIDENCE_DOCUMENT_TYPES.document).length,
    signature: shelf.some((i) => i.kind === 'signature'),
  };
}

/**
 * The upload of one file of the shelf: the chunked, resumable upload of S1.61b (the app passes `Uploader.run`); answers the server's file id. `recorded` is called with the file id before
 * the uploader forgets the upload (review S1.70b L3), so a restart in between never uploads the file a second time.
 */
export type EvidenceUpload = (name: string, request: { ownerType: string; ownerId: string; fileName: string; documentType: string; isSensitive: boolean; bytes: Uint8Array },
  recorded: (fileId: string | null) => Promise<void>) => Promise<string | null>;

/**
 * An upload refused because of the record, not the file (review S1.70b M1): the task no longer takes the person's files (cancelled, on hold, taken off them, submitted). The action is then
 * sent without its files, so the server answers it with its own word (`errors.hrm.task.changed`, the person's text kept as a comment); the files stay on the phone as drafts.
 * A customer that is shut or a phone that is blocked says nothing about the task: the action waits with its files (R-1970, R-1977).
 */
const recordRefused = (error: unknown): boolean =>
  error instanceof ApiError && (error.status === 403 || error.status === 404) && !notJudged(error) && !error.code.startsWith('errors.sync.upload.') && !['errors.document.too_large', 'errors.document.invalid',
    'errors.document.type_not_allowed', 'errors.document.empty', 'errors.document.storage_full'].includes(error.code);

/**
 * The outbox preparer of the task commands (R-1434): before an action that names evidence is sent, each of its files still on the phone is uploaded to the task (resuming by the file's
 * own name), its bytes deleted once the server confirms, and the action's body gets the signature's file id. Photographs and documents are not named in the body: the server counts
 * every evidence file the assignees attached to the task (S1.67a), so the files reach it before the action. A file that left the phone without reaching the server refuses the action
 * with `errors.client.evidence_missing` (the person takes it again).
 */
export function evidencePreparer(shelf: EvidenceShelf, upload: EvidenceUpload): OutboxPreparer {
  return async (item) => {
    const items = await shelf.all();
    const body = { ...obj(item.body) };
    let changed = false;
    for (const ref of item.evidence) {
      const entry = items.find((i) => i.ref === ref);
      let fileId = entry?.fileId ?? null;
      if (!entry || fileId === null) {
        const bytes = entry ? await shelf.bytes(ref) : null;
        if (!entry || !bytes) throw new ApiError(400, 'errors.client.evidence_missing');
        try {
          fileId = await upload(`task.${ref}`, {
            ownerType: entry.ownerType, ownerId: entry.ownerId, fileName: entry.name, documentType: EVIDENCE_DOCUMENT_TYPES[entry.kind], isSensitive: true, bytes,
          }, async (id) => { if (id) await shelf.uploaded(ref, id); });
        } catch (error) {
          // A 403 or 404 without the server's own words is no answer about the task: a firewall that lets no files through, or a company without a licence for the app, for whom the upload's
          // address does not exist. The action waits with its files, as after a server failure (R-1978).
          if (error instanceof ApiError && /^errors\.http\.40[34]$/.test(error.code)) throw new ApiError(503, 'errors.tenant.unavailable');
          if (!recordRefused(error)) throw error;
          // The task refuses files now: the action goes without them and the server says why (M1). No file id travels in the body.
          const bare = { ...body };
          delete bare.signatureFileId;
          return bare;
        }
        if (!fileId) throw new ApiError(400, 'errors.client.evidence_missing');
        await shelf.uploaded(ref, fileId);
      }
      if (entry.kind === 'signature' && body.signatureFileId !== fileId) {
        body.signatureFileId = fileId;
        changed = true;
      }
    }
    return changed ? body : undefined;
  };
}

// ------------------------------------------------------------------ the signature (Build item 8)
export interface Point {
  x: number;
  y: number;
}

/**
 * The strokes drawn on the signature pad as RGBA pixels: a white picture of `width` × `height` with black lines `thickness` pixels wide (`signaturePng` encodes it; the server keeps it
 * with the typed name and the capture time, finding 5). Points are in the picture's own pixels. Pure, so the picture is exactly testable.
 */
export function rasterizeSignature(strokes: readonly (readonly Point[])[], width: number, height: number, thickness = 4): Uint8Array {
  const data = new Uint8Array(width * height * 4).fill(255);
  const r = thickness / 2;
  const dot = (cx: number, cy: number) => {
    for (let y = Math.max(0, Math.floor(cy - r)); y <= Math.min(height - 1, Math.ceil(cy + r)); y += 1) {
      for (let x = Math.max(0, Math.floor(cx - r)); x <= Math.min(width - 1, Math.ceil(cx + r)); x += 1) {
        if ((x - cx) ** 2 + (y - cy) ** 2 <= r * r) {
          const at = (y * width + x) * 4;
          data[at] = 0;
          data[at + 1] = 0;
          data[at + 2] = 0;
        }
      }
    }
  };
  for (const stroke of strokes) {
    if (stroke.length === 1 && stroke[0]) dot(stroke[0].x, stroke[0].y);
    for (let i = 1; i < stroke.length; i += 1) {
      const a = stroke[i - 1] as Point;
      const b = stroke[i] as Point;
      const steps = Math.max(1, Math.ceil(Math.hypot(b.x - a.x, b.y - a.y)));
      for (let s = 0; s <= steps; s += 1) dot(a.x + ((b.x - a.x) * s) / steps, a.y + ((b.y - a.y) * s) / steps);
    }
  }
  return data;
}

const CRC_TABLE = (() => {
  const table = new Uint32Array(256);
  for (let n = 0; n < 256; n += 1) {
    let c = n;
    for (let k = 0; k < 8; k += 1) c = c & 1 ? 0xedb88320 ^ (c >>> 1) : c >>> 1;
    table[n] = c >>> 0;
  }
  return table;
})();

function crc32(bytes: Uint8Array): number {
  let c = 0xffffffff;
  for (const b of bytes) c = (CRC_TABLE[(c ^ b) & 0xff] as number) ^ (c >>> 8);
  return (c ^ 0xffffffff) >>> 0;
}

/**
 * The signature as a PNG of one bit per pixel (black on white, `width` × `height`): a small, exact picture made without any library (the deflate data is stored, not compressed, which at one
 * bit per pixel stays near 20 KB). The server keeps it as the task's `task_signature` with the typed name and the capture time (finding 5).
 */
export function signaturePng(strokes: readonly (readonly Point[])[], width: number, height: number, thickness = 4): Uint8Array {
  const rgba = rasterizeSignature(strokes, width, height, thickness);
  const rowBytes = Math.ceil(width / 8);
  const raw = new Uint8Array(height * (rowBytes + 1));
  for (let y = 0; y < height; y += 1) {
    const row = y * (rowBytes + 1); // filter byte 0 (none) then the row
    for (let x = 0; x < width; x += 1) if ((rgba[(y * width + x) * 4] as number) > 127) raw[row + 1 + (x >> 3)] = (raw[row + 1 + (x >> 3)] as number) | (0x80 >> (x & 7));
  }
  // zlib: header, stored blocks of at most 65,535 bytes, Adler-32
  const blocks = Math.max(1, Math.ceil(raw.length / 65_535));
  const zlib = new Uint8Array(2 + raw.length + blocks * 5 + 4);
  zlib[0] = 0x78;
  zlib[1] = 0x01;
  let at = 2;
  for (let i = 0; i < blocks; i += 1) {
    const part = raw.subarray(i * 65_535, Math.min(raw.length, (i + 1) * 65_535));
    zlib[at] = i === blocks - 1 ? 1 : 0;
    zlib[at + 1] = part.length & 0xff;
    zlib[at + 2] = part.length >>> 8;
    zlib[at + 3] = ~part.length & 0xff;
    zlib[at + 4] = (~part.length >>> 8) & 0xff;
    zlib.set(part, at + 5);
    at += 5 + part.length;
  }
  let a = 1;
  let b = 0;
  for (const v of raw) {
    a = (a + v) % 65_521;
    b = (b + a) % 65_521;
  }
  new DataView(zlib.buffer).setUint32(at, ((b << 16) | a) >>> 0);
  const chunk = (type: string, data: Uint8Array): Uint8Array => {
    const out = new Uint8Array(12 + data.length);
    const view = new DataView(out.buffer);
    view.setUint32(0, data.length);
    for (let i = 0; i < 4; i += 1) out[4 + i] = type.charCodeAt(i);
    out.set(data, 8);
    view.setUint32(8 + data.length, crc32(out.subarray(4, 8 + data.length)));
    return out;
  };
  const header = new Uint8Array(13);
  const hv = new DataView(header.buffer);
  hv.setUint32(0, width);
  hv.setUint32(4, height);
  header[8] = 1; // one bit per pixel
  header[9] = 0; // greyscale
  const parts = [new Uint8Array([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]), chunk('IHDR', header), chunk('IDAT', zlib), chunk('IEND', new Uint8Array(0))];
  const png = new Uint8Array(parts.reduce((n, p) => n + p.length, 0));
  let o = 0;
  for (const p of parts) {
    png.set(p, o);
    o += p.length;
  }
  return png;
}

/** A signature worth keeping: at least a few points drawn (an accidental tap is not a signature). */
export const isSignature = (strokes: readonly (readonly Point[])[]): boolean => strokes.reduce((n, s) => n + s.length, 0) >= 5;

// ------------------------------------------------------------------ the task map (Build item 10, finding 6)
export interface MyTaskPoint {
  eventKind: string;
  capturedAt: string;
  syncedLater: boolean;
  result: string;
  distanceM: number | null;
  /** The person's own position while the company keeps it (ATT-79 pattern; the read is in the server's access log). Never kept on the phone. */
  position: { latitude: number; longitude: number; accuracyM: number | null } | null;
}

/** The person's own recorded events of one task (`GET /api/hrm/tasks/{id}/my-locations`, S1.70b): read when they ask, shown, never cached. */
export async function fetchMyTaskPoints(api: ApiClient, taskId: string): Promise<MyTaskPoint[]> {
  const body = obj((await api.json('GET', `/api/hrm/tasks/${encodeURIComponent(taskId)}/my-locations`)).body);
  return (Array.isArray(body.items) ? body.items : []).map(obj).map((i) => {
    const p = obj(i.position);
    const lat = num(p.latitude);
    const lon = num(p.longitude);
    return {
      eventKind: str(i.eventKind) ?? 'other',
      capturedAt: str(i.capturedAt) ?? '',
      syncedLater: i.syncedLater === true,
      result: str(i.result) ?? 'other',
      distanceM: num(i.distanceM),
      position: lat !== null && lon !== null ? { latitude: lat, longitude: lon, accuracyM: num(p.accuracyM) } : null,
    };
  });
}

export interface PlotMark {
  x: number;
  y: number;
}

export interface Plot {
  /** The assigned circle (centre and radius in the plot's pixels), when the task has a point and radius. */
  place: { x: number; y: number; r: number } | null;
  points: PlotMark[];
  /** Metres per pixel, for the scale line. */
  metresPerPixel: number;
}

const EARTH_M = 6_371_008.8;

/**
 * The assigned place and the person's own points drawn on a square of `size` pixels (no tiles: the phone shows no street map, so nothing is fetched from another host and the drawing
 * works without a connection; finding 6's "offline boundary fallback" is the whole map). An equirectangular projection around the centre (the assigned point, else the points'
 * middle), north up and east right, scaled so everything fits with a margin. Pure.
 */
export function plotTaskMap(centre: { latitude: number; longitude: number; radiusM: number | null } | null, points: readonly { latitude: number; longitude: number }[], size: number): Plot {
  const all = [...points, ...(centre ? [centre] : [])];
  if (all.length === 0) return { place: null, points: [], metresPerPixel: 1 };
  const lat0 = centre?.latitude ?? all.reduce((s, p) => s + p.latitude, 0) / all.length;
  const lon0 = centre?.longitude ?? all.reduce((s, p) => s + p.longitude, 0) / all.length;
  const k = Math.cos((lat0 * Math.PI) / 180);
  const metres = (p: { latitude: number; longitude: number }) => ({
    e: ((p.longitude - lon0) * Math.PI * EARTH_M * k) / 180,
    n: ((p.latitude - lat0) * Math.PI * EARTH_M) / 180,
  });
  const m = points.map(metres);
  const reach = Math.max(25, centre?.radiusM ?? 0, ...m.map((p) => Math.max(Math.abs(p.e), Math.abs(p.n))));
  const half = size / 2;
  const scale = (half * 0.85) / reach; // pixels per metre, with a margin
  return {
    place: centre && centre.radiusM !== null ? { x: half, y: half, r: centre.radiusM * scale } : null,
    points: m.map((p) => ({ x: half + p.e * scale, y: half - p.n * scale })),
    metresPerPixel: 1 / scale,
  };
}
