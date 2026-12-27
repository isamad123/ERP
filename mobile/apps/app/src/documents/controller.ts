// The documents controller of the app (slice S1.68c Build items 16 and 17; FR-HRM-MOB-70 to -73, DOC-01 to -05, GHR-02, OFF-01; R-1117, R-1118). It reads the vault and the letters the S1.24 endpoints
// give a person, opens a file in memory for the in-app viewer, keeps a non-sensitive file on the device only where the company allows it, hands a file to another app only where the company and
// the document's class allow it, hands a requested or new document in, and asks for a letter. It decides nothing the server decides: who may see which document, which letters exist and whether a
// file may be opened are the server's answers. Anything that needs the server needs a connection; only a file the person marked "keep on this device" opens without one.
import {
  KeptFiles, OfflineError, acknowledgeLetter, createDocument, downloadFile, downloadLetter, documentGaps, fetchDocumentTypes, fetchLetterTypes, fetchMyDocuments, fetchMyLetters, fetchProfileSummary,
  fileKind, isSensitiveClass, letterIsReadable, mayHandOn, mayKeep, requestLetter, submitDocument, VAULT_OWNER_TYPE,
} from '@erp/mobile-api-client';
import type {
  ApiClient, DocumentInput, DocumentType, FileKind, KeyValueStore, KeptFile, LetterEntry, LetterType, LoadedFile, VaultEntry,
} from '@erp/mobile-api-client';
import type { FilePort, PickedFile } from '../files/port';
import { refusalCode } from '../leave/controller';
import type { Loaded } from '../leave/controller';
import { prove } from '../work/proof';
import type { ProofOutcome } from '../work/proof';

export interface DocumentsDeps {
  api(): ApiClient | null;
  store(): KeyValueStore | null;
  clock: { now(): Date };
  files: FilePort;
  language(): string;
}

export interface Shelf {
  entries: VaultEntry[];
  letters: LetterEntry[];
  types: DocumentType[];
  letterTypes: LetterType[];
  policy: { documentsCacheAllowed: boolean; downloadAllowedTypes: string[] };
  kept: KeptFile[];
}

/** What a viewer needs: the bytes, how to draw them, and whether the window must be secure while it is open. */
export interface Opened {
  bytes: Uint8Array;
  kind: FileKind;
  fileName: string;
  contentType: string | null;
  secure: boolean;
  fromDevice: boolean;
}

export type SubjectRef = { source: 'document'; entry: VaultEntry } | { source: 'letter'; letter: LetterEntry };

const subjectInfo = (s: SubjectRef) => (s.source === 'document'
  ? { id: s.entry.id, fieldClass: s.entry.fieldClass, containsSalary: false, title: s.entry.title ?? s.entry.documentType }
  : { id: s.letter.id, fieldClass: s.letter.containsSalary ? 'restricted' : 'public', containsSalary: s.letter.containsSalary, title: s.letter.letterNo ?? s.letter.letterType });

export class DocumentsController {
  constructor(private readonly d: DocumentsDeps) {}

  private kept(): KeptFiles | null {
    const store = this.d.store();
    return store ? new KeptFiles(store) : null;
  }

  private async read<T>(call: (api: ApiClient) => Promise<T>): Promise<Loaded<T>> {
    const api = this.d.api();
    if (!api) return { kind: 'offline' };
    try {
      return { kind: 'server', value: await call(api) };
    } catch (error) {
      return error instanceof OfflineError ? { kind: 'offline' } : { kind: 'error', code: refusalCode(error) };
    }
  }

  /** The person's documents and letters, what they may ask for, the company's phone settings and the files kept on the device. */
  async shelf(): Promise<Loaded<Shelf>> {
    const loaded = await this.read(async (api) => {
      const soft = <T>(call: Promise<T>, fallback: T): Promise<T> => call.catch((e: unknown) => {
        if (e instanceof OfflineError) throw e;
        return fallback;
      });
      const [entries, letters, types, letterTypes, summary] = await Promise.all([
        soft(fetchMyDocuments(api), [] as VaultEntry[]), soft(fetchMyLetters(api), [] as LetterEntry[]), soft(fetchDocumentTypes(api), [] as DocumentType[]),
        soft(fetchLetterTypes(api), [] as LetterType[]), soft(fetchProfileSummary(api), null),
      ]);
      return { entries, letters, types, letterTypes, policy: { documentsCacheAllowed: summary?.mobile.documentsCacheAllowed ?? false, downloadAllowedTypes: summary?.mobile.downloadAllowedTypes ?? [] } };
    });
    const kept = this.kept();
    if (loaded.kind === 'server') {
      // The company stopped allowing it: what was kept goes now, not at the next sign-out.
      if (!loaded.value.policy.documentsCacheAllowed) await kept?.clear();
      return { kind: 'server', value: { ...loaded.value, kept: (await kept?.list()) ?? [] } };
    }
    return loaded;
  }

  /** What is kept on the device (readable offline). Only what the company allowed when it was kept. */
  async keptOnDevice(): Promise<KeptFile[]> {
    return (await this.kept()?.list()) ?? [];
  }

  // ---------------------------------------------------------------- opening a file (item 16)
  /** Opens a document or letter: the kept copy first (no connection needed), else the server's file. A sensitive class opens in a secure window. */
  async open(subject: SubjectRef): Promise<Loaded<Opened>> {
    const info = subjectInfo(subject);
    const secure = isSensitiveClass(info.fieldClass) || info.containsSalary;
    const kept = await this.kept()?.read(info.id);
    if (kept) {
      return { kind: 'server', value: { bytes: kept.bytes, kind: fileKind(kept.meta.contentType, kept.meta.fileName), fileName: kept.meta.fileName, contentType: kept.meta.contentType, secure, fromDevice: true } };
    }
    if (subject.source === 'document' && !subject.entry.fileId) return { kind: 'error', code: 'errors.hrm.documents.no_file' };
    if (subject.source === 'letter' && !letterIsReadable(subject.letter.status)) return { kind: 'error', code: 'errors.hrm.letters.not_issued' };
    return this.read(async (api) => {
      const file: LoadedFile = subject.source === 'document' ? await downloadFile(api, subject.entry.fileId as string) : await downloadLetter(api, subject.letter.id);
      const name = subject.source === 'document' ? `${info.title}` : `${info.title}.pdf`;
      return { bytes: file.bytes, kind: fileKind(file.contentType, name), fileName: name, contentType: file.contentType, secure, fromDevice: false };
    });
  }

  /** The fresh proof a letter that states the salary asks for on a phone (S1.76b, R-2318). */
  prove(proof: { password?: string; code?: string }): Promise<ProofOutcome> {
    return prove(this.d.api(), proof);
  }

  // ---------------------------------------------------------------- keep on this device and hand on (item 16, R-1118)
  /** Whether "keep on this device" is offered for this subject: the company allows it and the class is not sensitive. */
  mayKeep(policy: Shelf['policy'], subject: SubjectRef): boolean {
    const i = subjectInfo(subject);
    return mayKeep(policy, { fieldClass: i.fieldClass, containsSalary: i.containsSalary });
  }

  mayHandOn(policy: Shelf['policy'], subject: SubjectRef, kind: FileKind): boolean {
    const i = subjectInfo(subject);
    return mayHandOn(policy, { fieldClass: i.fieldClass, containsSalary: i.containsSalary }, kind);
  }

  async keep(policy: Shelf['policy'], subject: SubjectRef, opened: Opened): Promise<'kept' | 'not_allowed' | 'too_big' | 'full' | 'unavailable'> {
    if (!this.mayKeep(policy, subject)) return 'not_allowed';
    const store = this.kept();
    if (!store) return 'unavailable';
    const i = subjectInfo(subject);
    return store.keep({ id: i.id, kind: subject.source, title: i.title, fileName: opened.fileName, contentType: opened.contentType, savedAt: this.d.clock.now().toISOString() }, opened.bytes);
  }

  async unkeep(id: string): Promise<void> {
    await this.kept()?.remove(id);
  }

  /** Hands the opened file to another app, only where `mayHandOn` says so (checked again here: a screen cannot bypass it). */
  async handOn(policy: Shelf['policy'], subject: SubjectRef, opened: Opened): Promise<'shared' | 'not_allowed' | 'failed'> {
    if (!this.mayHandOn(policy, subject, opened.kind)) return 'not_allowed';
    const file: PickedFile = { name: opened.fileName, contentType: opened.contentType, bytes: opened.bytes };
    return this.d.files.share(file);
  }

  // ---------------------------------------------------------------- handing a document in (item 16)
  /** Makes a new entry of the person's own; its file is added next (the proof block), then it is handed in. */
  async startDocument(input: DocumentInput, type: DocumentType | null): Promise<{ kind: 'started'; entry: VaultEntry } | { kind: 'gaps'; gaps: string[] } | { kind: 'offline' } | { kind: 'refused'; code: string }> {
    const gaps = documentGaps(input, type);
    if (gaps.length > 0) return { kind: 'gaps', gaps };
    const api = this.d.api();
    if (!api) return { kind: 'offline' };
    try {
      return { kind: 'started', entry: await createDocument(api, input) };
    } catch (error) {
      return error instanceof OfflineError ? { kind: 'offline' } : { kind: 'refused', code: refusalCode(error) };
    }
  }

  async handIn(entry: VaultEntry, input: DocumentInput, type: DocumentType | null): Promise<{ kind: 'done'; entry: VaultEntry } | { kind: 'gaps'; gaps: string[] } | { kind: 'offline' } | { kind: 'refused'; code: string }> {
    const gaps = documentGaps(input, type);
    if (gaps.length > 0) return { kind: 'gaps', gaps };
    const api = this.d.api();
    if (!api) return { kind: 'offline' };
    try {
      return { kind: 'done', entry: await submitDocument(api, entry, input) };
    } catch (error) {
      return error instanceof OfflineError ? { kind: 'offline' } : { kind: 'refused', code: refusalCode(error) };
    }
  }

  // ---------------------------------------------------------------- letters (item 16)
  async askForLetter(letterType: string): Promise<{ kind: 'done'; letter: LetterEntry } | { kind: 'offline' } | { kind: 'refused'; code: string }> {
    const api = this.d.api();
    if (!api) return { kind: 'offline' };
    try {
      return { kind: 'done', letter: await requestLetter(api, letterType, this.d.language()) };
    } catch (error) {
      return error instanceof OfflineError ? { kind: 'offline' } : { kind: 'refused', code: refusalCode(error) };
    }
  }

  async acknowledge(letter: LetterEntry): Promise<{ kind: 'done' } | { kind: 'offline' } | { kind: 'refused'; code: string }> {
    const api = this.d.api();
    if (!api) return { kind: 'offline' };
    try {
      await acknowledgeLetter(api, letter);
      return { kind: 'done' };
    } catch (error) {
      return error instanceof OfflineError ? { kind: 'offline' } : { kind: 'refused', code: refusalCode(error) };
    }
  }

  /** The owner type a proof block uses for a vault entry. */
  get ownerType(): string {
    return VAULT_OWNER_TYPE;
  }
}
