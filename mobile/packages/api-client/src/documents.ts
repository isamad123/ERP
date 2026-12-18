// The documents and letters of the app's client layer (slice S1.68c Build items 16 and 17; FR-HRM-MOB-70 to -73, DOC-01 to -05, GHR-02, OFF-01, MSEC-10; R-1117 to R-1119).
// It holds NO business rule: it reads the vault and the issued letters the S1.24 endpoints give a person, hands a requested or new document in, asks for a letter, and keeps or
// fetches a file's bytes. Who may see which document (the type's field class, "HR only"), which letters a person sees and whether a file may be opened are the server's answers.
// What the phone may keep or hand on is the company's setting and the type's class, both read from the server (R-1115, R-1118).
import type { ApiClient } from './client.ts';
import type { KeyValueStore } from './types.ts';
import type { Tone } from './attendance.ts';
import type { Uploader } from './uploads.ts';
import { fromBase64, toBase64 } from './base64.ts';

const ROOT = '/api/hrm';
export const VAULT_OWNER_TYPE = 'hrm.employee_documents';
export const LETTER_OWNER_TYPE = 'hrm.employee_letters';

const str = (v: unknown): string | null => (typeof v === 'string' && v.length > 0 ? v : null);
const num = (v: unknown): number | null => (typeof v === 'number' && Number.isFinite(v) ? v : null);
const obj = (v: unknown): Record<string, unknown> => (typeof v === 'object' && v !== null && !Array.isArray(v) ? (v as Record<string, unknown>) : {});
const list = (v: unknown): Record<string, unknown>[] => (Array.isArray(v) ? v.filter((x): x is Record<string, unknown> => typeof x === 'object' && x !== null) : []);
const i18n = (v: unknown): Record<string, string> => Object.fromEntries(Object.entries(obj(v)).filter((e): e is [string, string] => typeof e[1] === 'string'));

// ------------------------------------------------------------------ the vault (item 16)
export type VaultStatus = 'requested' | 'submitted' | 'verified' | 'rejected' | 'expired';

export interface VaultEntry {
  id: string;
  documentType: string;
  typeLabel: Record<string, string>;
  category: string;
  /** `personal` or `restricted`: a sensitive class (its files are in the access log, are never kept on the phone and never handed to another app). */
  fieldClass: string;
  status: VaultStatus;
  title: string | null;
  issueDate: string | null;
  expiryDate: string | null;
  requestedDueDate: string | null;
  requestNote: string | null;
  rejectedReason: string | null;
  fileId: string | null;
  overdue: boolean;
  expiresInDays: number | null;
  rowVersion: number;
}

const STATUSES: readonly string[] = ['requested', 'submitted', 'verified', 'rejected', 'expired'];

export function readVaultEntries(raw: unknown): VaultEntry[] {
  return list(obj(raw).items).map((e) => ({
    id: str(e.id) ?? '', documentType: str(e.documentType) ?? '', typeLabel: i18n(e.typeLabel), category: str(e.category) ?? '', fieldClass: str(e.fieldClass) ?? 'personal',
    status: (STATUSES.includes(e.status as string) ? e.status : 'submitted') as VaultStatus, title: str(e.title), issueDate: str(e.issueDate), expiryDate: str(e.expiryDate),
    requestedDueDate: str(e.requestedDueDate), requestNote: str(e.requestNote), rejectedReason: str(e.rejectedReason), fileId: str(e.fileId), overdue: e.overdue === true,
    expiresInDays: num(e.expiresInDays), rowVersion: num(e.rowVersion) ?? 0,
  }));
}

/** The person's own entries (`mine`): requests HR made of them, what they handed in, what was verified or sent back. */
export async function fetchMyDocuments(api: ApiClient): Promise<VaultEntry[]> {
  return readVaultEntries((await api.json('GET', `${ROOT}/documents?mine=true&pageSize=200`)).body);
}

export interface DocumentType {
  code: string;
  label: Record<string, string>;
  category: string;
  expires: boolean;
  fieldClass: string;
  hrOnly: boolean;
}

export function readDocumentTypes(raw: unknown): DocumentType[] {
  return list(obj(raw).items).filter((t) => t.isActive !== false).map((t) => ({
    code: str(t.code) ?? '', label: i18n(t.label), category: str(t.category) ?? '', expires: t.expires === true, fieldClass: str(t.fieldClass) ?? 'personal', hrOnly: t.hrOnly === true,
  }));
}

/** The types a person may hand in (the server leaves out nothing here: an "HR only" type is refused when the person tries, so it is not offered). */
export async function fetchDocumentTypes(api: ApiClient): Promise<DocumentType[]> {
  return readDocumentTypes((await api.json('GET', `${ROOT}/document-types`)).body).filter((t) => !t.hrOnly);
}

export interface DocumentInput {
  documentType: string;
  title: string;
  issueDate: string | null;
  expiryDate: string | null;
}

export function documentGaps(input: DocumentInput, type: DocumentType | null): string[] {
  const gaps: string[] = [];
  if (!input.documentType) gaps.push('documentType');
  if (type?.expires && !input.expiryDate) gaps.push('expiryDate');
  return gaps;
}

const optional = (v: string | null) => (v && v.trim() ? v.trim() : undefined);

/** A new entry of the person's own (no `employmentId`: the server uses their own). The file is uploaded to it next, then it is handed in. */
export async function createDocument(api: ApiClient, input: DocumentInput): Promise<VaultEntry> {
  const body = (await api.json('POST', `${ROOT}/documents`, { documentType: input.documentType, title: optional(input.title), issueDate: optional(input.issueDate), expiryDate: optional(input.expiryDate) })).body;
  return readVaultEntries({ items: [body] })[0] as VaultEntry;
}

/** Hands an entry in (it needs its file; the server says what is missing). */
export async function submitDocument(api: ApiClient, entry: Pick<VaultEntry, 'id' | 'rowVersion'>, input: Pick<DocumentInput, 'title' | 'issueDate' | 'expiryDate'>): Promise<VaultEntry> {
  const body = (await api.json('POST', `${ROOT}/documents/${encodeURIComponent(entry.id)}/submit`, { rowVersion: entry.rowVersion, title: optional(input.title), issueDate: optional(input.issueDate), expiryDate: optional(input.expiryDate) })).body;
  return readVaultEntries({ items: [body] })[0] as VaultEntry;
}

/** The chip of an entry: its word and tone (text and a mark, never colour alone, MUX-05). */
export function documentChip(entry: Pick<VaultEntry, 'status' | 'overdue' | 'expiresInDays'>): { code: string; tone: Tone } {
  switch (entry.status) {
    case 'requested':
      return entry.overdue ? { code: 'overdue', tone: 'bad' } : { code: 'requested', tone: 'wait' };
    case 'submitted':
      return { code: 'submitted', tone: 'wait' };
    case 'verified':
      return entry.expiresInDays !== null && entry.expiresInDays <= 30 ? { code: 'expiring', tone: 'wait' } : { code: 'verified', tone: 'ok' };
    case 'rejected':
      return { code: 'rejected', tone: 'bad' };
    case 'expired':
      return { code: 'expired', tone: 'bad' };
    default:
      return { code: 'other', tone: 'info' };
  }
}

/** Entries that wait for the person to act: a request nobody answered, and one sent back. */
export function needsAction(entry: Pick<VaultEntry, 'status'>): boolean {
  return entry.status === 'requested' || entry.status === 'rejected';
}

// ------------------------------------------------------------------ letters (item 16)
export type LetterStatus = 'draft' | 'pending_approval' | 'approved' | 'issued' | 'acknowledged' | 'cancelled';

export interface LetterEntry {
  id: string;
  letterType: string;
  typeLabel: Record<string, string>;
  letterNo: string | null;
  status: string;
  language: string | null;
  containsSalary: boolean;
  issuedAt: string | null;
  acknowledgedAt: string | null;
  rowVersion: number;
}

export function readLetters(raw: unknown): LetterEntry[] {
  return list(obj(raw).items).map((l) => ({
    id: str(l.id) ?? '', letterType: str(l.letterType) ?? '', typeLabel: i18n(l.typeLabel), letterNo: str(l.letterNo), status: str(l.status) ?? '', language: str(l.language), containsSalary: l.containsSalary === true,
    issuedAt: str(l.issuedAt), acknowledgedAt: str(l.acknowledgedAt), rowVersion: num(l.rowVersion) ?? 0,
  }));
}

export async function fetchMyLetters(api: ApiClient): Promise<LetterEntry[]> {
  return readLetters((await api.json('GET', `${ROOT}/letters?mine=true&pageSize=200`)).body);
}

export interface LetterType {
  code: string;
  label: Record<string, string>;
  needsApproval: boolean;
  selfService: boolean;
}

/** The letter types a person may ask for themself (`selfService`). */
export async function fetchLetterTypes(api: ApiClient): Promise<LetterType[]> {
  const body = (await api.json('GET', `${ROOT}/letter-types`)).body;
  return list(obj(body).items).filter((t) => t.isActive !== false && t.selfService === true).map((t) => ({ code: str(t.code) ?? '', label: i18n(t.label), needsApproval: t.needsApproval === true, selfService: true }));
}

/** Asks for a letter or certificate of a self-service type; it waits for approval where the type needs it, or is issued at once. */
export async function requestLetter(api: ApiClient, letterType: string, language: string): Promise<LetterEntry> {
  const body = (await api.json('POST', `${ROOT}/letters/requests`, { letterType, language })).body;
  return readLetters({ items: [body] })[0] as LetterEntry;
}

export async function acknowledgeLetter(api: ApiClient, letter: Pick<LetterEntry, 'id' | 'rowVersion'>): Promise<void> {
  await api.json('POST', `${ROOT}/letters/${encodeURIComponent(letter.id)}/acknowledge`, { rowVersion: letter.rowVersion });
}

export function letterChip(status: string): { code: string; tone: Tone } {
  switch (status) {
    case 'issued':
      return { code: 'issued', tone: 'ok' };
    case 'acknowledged':
      return { code: 'acknowledged', tone: 'ok' };
    case 'pending_approval':
    case 'approved':
    case 'draft':
      return { code: 'pending', tone: 'wait' };
    case 'cancelled':
      return { code: 'cancelled', tone: 'info' };
    default:
      return { code: 'other', tone: 'info' };
  }
}

/** A letter the person can open: issued or acknowledged (a draft or a waiting one is not theirs to read yet). */
export function letterIsReadable(status: string): boolean {
  return status === 'issued' || status === 'acknowledged';
}

// ------------------------------------------------------------------ files
export interface FileInfo {
  id: string;
  fileName: string;
  contentType: string | null;
  size: number | null;
  /** The record's kind of file (S1.70b: a task's `task_photo`, `task_document`, `task_signature`). */
  documentType: string | null;
}

/** The current files of a record (the owner decides who may list them). */
export async function listFiles(api: ApiClient, ownerType: string, ownerId: string): Promise<FileInfo[]> {
  const body = (await api.json('GET', `/api/doc/attachments?ownerType=${encodeURIComponent(ownerType)}&ownerId=${encodeURIComponent(ownerId)}`)).body;
  const rows = Array.isArray(body) ? body : list(obj(body).items);
  return list(rows).map((f) => ({ id: str(f.id) ?? '', fileName: str(f.fileName) ?? str(f.name) ?? '', contentType: str(f.contentType), size: num(f.sizeBytes) ?? num(f.size), documentType: str(f.documentType) }));
}

export interface LoadedFile {
  bytes: Uint8Array;
  contentType: string | null;
}

/** A file's bytes. The server writes the access log for a sensitive file; the answer is what the person may open. */
export async function downloadFile(api: ApiClient, id: string): Promise<LoadedFile> {
  const answer = await api.download(`/api/doc/attachments/${encodeURIComponent(id)}/content`);
  return { bytes: answer.body, contentType: answer.headers['content-type']?.split(';')[0]?.trim() ?? null };
}

/** The PDF of an issued letter: its stored file, or the server's rendering when none is stored yet. */
export async function downloadLetter(api: ApiClient, id: string): Promise<LoadedFile> {
  const files = await listFiles(api, LETTER_OWNER_TYPE, id);
  if (files[0]) return downloadFile(api, files[0].id);
  const answer = await api.download(`${ROOT}/letters/${encodeURIComponent(id)}/preview`);
  return { bytes: answer.body, contentType: answer.headers['content-type']?.split(';')[0]?.trim() ?? 'application/pdf' };
}

/** Sends a picked or taken file to a record's files (resumable; the owner of the record decides who may add, and the scanner who may keep it). */
export async function uploadProof(uploader: Uploader, ownerType: string, ownerId: string, file: { name: string; bytes: Uint8Array }, sensitive: boolean): Promise<string> {
  const done = await uploader.run(`proof.${ownerType}.${ownerId}.${file.name}`, { ownerType, ownerId, fileName: file.name, isSensitive: sensitive, bytes: file.bytes });
  if (!done.fileId) throw new Error('the upload gave no file');
  return done.fileId;
}

// ------------------------------------------------------------------ what the phone may keep or hand on (R-1115, R-1118)
export type FileKind = 'pdf' | 'jpeg' | 'png' | 'other';

export function fileKind(contentType: string | null, fileName: string): FileKind {
  const type = (contentType ?? '').toLowerCase();
  const name = fileName.toLowerCase();
  if (type === 'application/pdf' || name.endsWith('.pdf')) return 'pdf';
  if (type === 'image/jpeg' || name.endsWith('.jpg') || name.endsWith('.jpeg')) return 'jpeg';
  if (type === 'image/png' || name.endsWith('.png')) return 'png';
  return 'other';
}

/** Sensitive classes need the secure window while open and are never kept or handed on (MOB-70 to -72). */
export const isSensitiveClass = (fieldClass: string): boolean => fieldClass === 'personal' || fieldClass === 'restricted';

/** Whether the phone may keep a file on the device: the company allows it AND the document's class is not sensitive. A letter that holds a salary is sensitive too. */
export function mayKeep(policy: { documentsCacheAllowed: boolean }, subject: { fieldClass: string; containsSalary?: boolean }): boolean {
  return policy.documentsCacheAllowed && !isSensitiveClass(subject.fieldClass) && subject.containsSalary !== true;
}

/** Whether the file may be saved or shared with another app: only the types the company listed, and never a sensitive class. */
export function mayHandOn(policy: { downloadAllowedTypes: string[] }, subject: { fieldClass: string; containsSalary?: boolean }, kind: FileKind): boolean {
  return kind !== 'other' && policy.downloadAllowedTypes.includes(kind) && !isSensitiveClass(subject.fieldClass) && subject.containsSalary !== true;
}

export interface KeptFile {
  id: string;
  kind: 'document' | 'letter';
  title: string;
  fileName: string;
  contentType: string | null;
  savedAt: string;
}

/** Most files and most bytes the phone keeps for "keep on this device" (R-1118): a small shelf, not a copy of the vault. */
export const KEPT_MAX_FILES = 10;
export const KEPT_MAX_BYTES = 2_000_000;

/**
 * Files the person marked "keep on this device" (MOB-72, OFF-01): in the encrypted store only, never anywhere else. The caller checks `mayKeep` first; the store also refuses what is
 * too big and the eleventh file. Everything is erased with the store at sign-out, revoke and wipe, and `clear` removes it explicitly when the company stops allowing it.
 */
export class KeptFiles {
  static readonly indexKey = 'hrm.kept.index';

  constructor(private readonly kv: KeyValueStore) {}

  async list(): Promise<KeptFile[]> {
    try {
      const raw = JSON.parse((await this.kv.get(KeptFiles.indexKey)) ?? '[]') as unknown;
      return list(raw).flatMap((k) => (str(k.id) && (k.kind === 'document' || k.kind === 'letter') ? [{ id: str(k.id) as string, kind: k.kind as 'document' | 'letter', title: str(k.title) ?? '', fileName: str(k.fileName) ?? '', contentType: str(k.contentType), savedAt: str(k.savedAt) ?? '' }] : []))
        .sort((a, b) => b.savedAt.localeCompare(a.savedAt));
    } catch {
      return [];
    }
  }

  async has(id: string): Promise<boolean> {
    return (await this.list()).some((k) => k.id === id);
  }

  /** `kept`, or why not: `too_big`, `full`, `unavailable`. */
  async keep(meta: KeptFile, bytes: Uint8Array): Promise<'kept' | 'too_big' | 'full'> {
    if (bytes.length > KEPT_MAX_BYTES) return 'too_big';
    const others = (await this.list()).filter((k) => k.id !== meta.id);
    if (others.length >= KEPT_MAX_FILES) return 'full';
    await this.kv.set(`hrm.kept.${meta.id}`, toBase64(bytes));
    await this.kv.set(KeptFiles.indexKey, JSON.stringify([meta, ...others]));
    return 'kept';
  }

  async read(id: string): Promise<{ meta: KeptFile; bytes: Uint8Array } | null> {
    const meta = (await this.list()).find((k) => k.id === id);
    const text = meta ? await this.kv.get(`hrm.kept.${id}`) : null;
    const bytes = text ? fromBase64(text) : null;
    return meta && bytes ? { meta, bytes } : null;
  }

  async remove(id: string): Promise<void> {
    const rest = (await this.list()).filter((k) => k.id !== id);
    await this.kv.remove(`hrm.kept.${id}`);
    if (rest.length === 0) await this.kv.remove(KeptFiles.indexKey);
    else await this.kv.set(KeptFiles.indexKey, JSON.stringify(rest));
  }

  async clear(): Promise<void> {
    for (const k of await this.list()) await this.kv.remove(`hrm.kept.${k.id}`);
    await this.kv.remove(KeptFiles.indexKey);
  }
}

// ------------------------------------------------------------------ plain-language codes (MUX-08)
/** The text key of a refusal of the documents functions, under `dc.reason.*`: the last part of the server's code; unknown codes show the generic text, never the raw code. */
export function documentReasonCode(code: string | null): string {
  if (!code) return 'generic';
  const known: Record<string, string> = {
    'errors.client.offline': 'offline',
    'errors.iam.device.blocked': 'device_blocked',
    'errors.iam.device.not_trusted': 'device_not_trusted',
    'errors.access.forbidden': 'forbidden',
    'errors.data.required': 'required',
    'errors.sync.upload.too_large': 'too_large',
    'errors.sync.upload.too_many_open': 'too_many_open',
    'errors.sync.upload.checksum_mismatch': 'damaged',
  };
  if (known[code]) return known[code] as string;
  const own = /^errors\.hrm\.(?:documents?|vault|letters?)\.([a-z_]+)$/.exec(code);
  if (own) return own[1] as string;
  const file = /^errors\.(?:documents|files|attachments)\.([a-z_]+)$/.exec(code);
  return file ? (file[1] as string) : 'generic';
}
