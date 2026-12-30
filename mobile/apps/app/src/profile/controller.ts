// The profile controller of the app (slice S1.68c Build items 12 to 15; FR-HRM-MOB-60 to -63, EMP-08, OFF-01, FR-XM-32). It runs the reads of the profile and one's own payment accounts, the
// reveal of a full number and the request to change an account after a fresh proof, the change requests with the drafts kept on the phone, and the profile photo (pick or take, check on the device, upload, ask), and reports what
// happened. It decides nothing the server decides: what a person may change, whether it applies at once or waits for HR, and whether a value is acceptable are the server's answers, shown in
// plain words. Sending needs a connection (R-1114); only the form values of a draft are kept on the phone.
import {
  ApiError, ChangeDrafts, OfflineError, changeGaps, fetchBanks, fetchChangeRequests, fetchChangeRules, fetchOwnBank, fetchPhoto, fetchProfile, photoProblems, PHOTO_MAX_BYTES, requestBankChange, revealBankAccount, sendChange,
  uploadPhoto, resendChange, withdrawBankRequest, withdrawChange,
} from '@erp/mobile-api-client';
import type {
  ApiClient, BankName, ChangeDraft, ChangeInput, ChangeRow, ChangeRules, Clock, KeyValueStore, OwnBank, PhotoProblem, ProfileSummary, ProfileView, RevealedAccount, Uploader,
} from '@erp/mobile-api-client';
import type { FilePort, PickedFile } from '../files/port';
import { refusalCode } from '../leave/controller';
import type { Loaded } from '../leave/controller';

export interface ProfileDeps {
  api(): ApiClient | null;
  store(): KeyValueStore | null;
  clock: Clock;
  newId(): string;
  files: FilePort;
  /** An uploader for this session, or null while the shell is not running or the server's piece size is unknown. */
  uploader(): Uploader | null;
}

export interface ProfileData {
  profile: ProfileView;
  summary: ProfileSummary;
  rules: ChangeRules | null;
  changes: ChangeRow[];
}

export type SendOutcome =
  | { kind: 'gaps'; gaps: string[] }
  | { kind: 'busy' }
  | { kind: 'unavailable' }
  /** The server has it: `applied` at once, or waiting for a decision. */
  | { kind: 'sent'; status: string }
  /** No connection: the form values are kept on the phone; nothing was sent. */
  | { kind: 'kept_on_phone'; draft: ChangeDraft }
  | { kind: 'refused'; code: string; field: string | null };

/** Why something that wants a fresh proof was not done. */
export type Unproven =
  /** The server wants a fresh proof (`errors.iam.step_up.required`): the screen asks for the password. */
  | { kind: 'needs_proof' }
  | { kind: 'proof_failed' }
  | { kind: 'offline' }
  | { kind: 'busy' }
  | { kind: 'refused'; code: string };

export type RevealOutcome = { kind: 'revealed'; value: RevealedAccount } | Unproven;

export type PhotoOutcome =
  | { kind: 'ready'; file: PickedFile }
  | { kind: 'cancelled' }
  | { kind: 'denied' }
  | { kind: 'too_large' }
  | { kind: 'failed' }
  | { kind: 'problems'; problems: PhotoProblem[]; file: PickedFile };

/** The first field error of a refused request: which field the server did not accept (a form shows it next to the field). */
function refusedField(error: unknown): string | null {
  if (error instanceof ApiError) {
    const fields = error.extensions.errors;
    if (fields && typeof fields === 'object') return Object.keys(fields as Record<string, unknown>)[0] ?? null;
  }
  return null;
}

/** The server's reason for the first field it did not accept, when it names one. */
function fieldReason(error: unknown): string | null {
  const fields = error instanceof ApiError ? error.extensions.errors : null;
  const first = fields && typeof fields === 'object' ? Object.values(fields as Record<string, unknown>)[0] : null;
  return Array.isArray(first) && typeof first[0] === 'string' ? first[0] : null;
}

export class ProfileController {
  private busy = false;

  constructor(private readonly d: ProfileDeps) {}

  private async read<T>(call: (api: ApiClient) => Promise<T>): Promise<Loaded<T>> {
    const api = this.d.api();
    if (!api) return { kind: 'offline' };
    try {
      return { kind: 'server', value: await call(api) };
    } catch (error) {
      return error instanceof OfflineError ? { kind: 'offline' } : { kind: 'error', code: refusalCode(error) };
    }
  }

  // ---------------------------------------------------------------- reads (items 12 and 14)
  /** The profile, the rules of change and the person's requests. The rules and the requests are a help: when the person may not read them the profile still opens. */
  load(): Promise<Loaded<ProfileData>> {
    return this.read(async (api) => {
      const { profile, summary } = await fetchProfile(api);
      const soft = <T>(call: Promise<T>, fallback: T): Promise<T> => call.catch((e: unknown) => {
        if (e instanceof OfflineError) throw e;
        return fallback;
      });
      const [rules, changes] = await Promise.all([soft<ChangeRules | null>(fetchChangeRules(api), null), soft<ChangeRow[]>(fetchChangeRequests(api), [])]);
      return { profile, summary, rules, changes };
    });
  }

  /** The photo in use. A failure shows the person's initials instead (null), never an error page. */
  async photo(fileId: string | null): Promise<Uint8Array | null> {
    const api = this.d.api();
    if (!api || !fileId) return null;
    try {
      return await fetchPhoto(api, fileId);
    } catch {
      return null;
    }
  }

  // ---------------------------------------------------------------- payment accounts (item 13)
  bank(): Promise<Loaded<OwnBank>> {
    return this.read((api) => fetchOwnBank(api));
  }

  /** The names of the banks; without them (no right, no connection) the form cannot name one. */
  banks(): Promise<Loaded<BankName[]>> {
    return this.read((api) => fetchBanks(api));
  }

  /**
   * Something the server does only after a fresh proof: the first try answers `needs_proof`, the screen asks for the password (or a code), and the second try carries it. The proof is sent
   * to the step-up endpoint once and never kept.
   */
  private async proven<T>(call: (api: ApiClient) => Promise<T>, proof?: { password?: string; code?: string }): Promise<{ kind: 'done'; value: T } | Unproven> {
    if (this.busy) return { kind: 'busy' };
    const api = this.d.api();
    if (!api) return { kind: 'offline' };
    this.busy = true;
    try {
      if (proof) {
        try {
          await api.stepUp(proof);
        } catch (error) {
          if (error instanceof OfflineError) return { kind: 'offline' };
          return error instanceof ApiError && error.status === 400 ? { kind: 'proof_failed' } : { kind: 'refused', code: refusalCode(error) };
        }
      }
      try {
        return { kind: 'done', value: await call(api) };
      } catch (error) {
        if (error instanceof OfflineError) return { kind: 'offline' };
        const sent = fieldReason(error) ?? refusalCode(error);
        const code = sent === 'errors.data.concurrency_conflict' ? 'errors.hrm.bank_account.stale' : sent; // somebody else changed the accounts meanwhile (R-3714)
        return code === 'errors.iam.step_up.required' ? { kind: 'needs_proof' } : { kind: 'refused', code };
      }
    } finally {
      this.busy = false;
    }
  }

  /** The full number of one account, shown for a short time by the screen. Every reveal is written to the access log by the server. */
  async reveal(accountId: string, proof?: { password?: string; code?: string }): Promise<RevealOutcome> {
    const out = await this.proven((api) => revealBankAccount(api, accountId), proof);
    return out.kind === 'done' ? { kind: 'revealed', value: out.value } : out;
  }

  /** Asks for a change of one's own accounts (G4, FR-HRM-MOB-62). It needs a connection, nothing of it is kept on the phone, and it always waits for a second person. */
  askBank(changes: Record<string, unknown>[], proof?: { password?: string; code?: string }) {
    return this.proven((api) => requestBankChange(api, changes), proof);
  }

  withdrawBank(id: string) {
    return this.proven((api) => withdrawBankRequest(api, id));
  }

  // ---------------------------------------------------------------- change requests (item 14)
  private drafts(): ChangeDrafts | null {
    const store = this.d.store();
    return store ? new ChangeDrafts(store) : null;
  }

  async phoneDrafts(): Promise<ChangeDraft[]> {
    return (await this.drafts()?.list()) ?? [];
  }

  async deletePhoneDraft(id: string): Promise<void> {
    await this.drafts()?.remove(id);
  }

  /**
   * Sends a change request. Without a connection the form values are kept on the phone as a draft and nothing is sent (R-1114): the company checks the value and decides whether it applies
   * at once, so sending needs the server. A second tap while one is running does nothing. `phoneDraftId` removes that draft once the server has the request.
   */
  /** Corrects a sent-back change (G14): no draft is kept, a connection is needed. */
  async resend(id: string, rowVersion: number, input: ChangeInput): Promise<SendOutcome> {
    const gaps = changeGaps(input);
    if (gaps.length > 0) return { kind: 'gaps', gaps };
    const api = this.d.api();
    if (!api) return { kind: 'refused', code: 'errors.sync.online_only', field: null };
    if (this.busy) return { kind: 'busy' };
    this.busy = true;
    try {
      const sent = await resendChange(api, id, rowVersion, input);
      return { kind: 'sent', status: sent.status };
    } catch (error) {
      if (error instanceof OfflineError) return { kind: 'refused', code: 'errors.sync.online_only', field: null };
      return { kind: 'refused', code: refusalCode(error), field: refusedField(error) };
    } finally {
      this.busy = false;
    }
  }

  async send(input: ChangeInput, phoneDraftId: string | null = null): Promise<SendOutcome> {
    const gaps = changeGaps(input);
    if (gaps.length > 0) return { kind: 'gaps', gaps };
    if (this.busy) return { kind: 'busy' };
    this.busy = true;
    try {
      const api = this.d.api();
      if (!api) return await this.keep(input, phoneDraftId);
      try {
        const sent = await sendChange(api, input);
        if (phoneDraftId) await this.drafts()?.remove(phoneDraftId);
        return { kind: 'sent', status: sent.status };
      } catch (error) {
        if (error instanceof OfflineError) return await this.keep(input, phoneDraftId);
        return { kind: 'refused', code: refusalCode(error), field: refusedField(error) };
      }
    } finally {
      this.busy = false;
    }
  }

  private async keep(input: ChangeInput, id: string | null): Promise<SendOutcome> {
    const drafts = this.drafts();
    if (!drafts || input.kind === 'photo') return { kind: 'unavailable' };
    const draft: ChangeDraft = { ...input, id: id ?? this.d.newId(), savedAt: this.d.clock.now().toISOString() };
    await drafts.save(draft);
    return { kind: 'kept_on_phone', draft };
  }

  /** Withdraws a waiting or returned change (needs a connection). */
  async withdraw(row: ChangeRow): Promise<{ kind: 'done' } | { kind: 'offline' } | { kind: 'refused'; code: string }> {
    const api = this.d.api();
    if (!api || !row.instanceId) return api ? { kind: 'refused', code: 'errors.hrm.ssp.not_pending' } : { kind: 'offline' };
    try {
      await withdrawChange(api, row.instanceId, '');
      return { kind: 'done' };
    } catch (error) {
      return error instanceof OfflineError ? { kind: 'offline' } : { kind: 'refused', code: refusalCode(error) };
    }
  }

  // ---------------------------------------------------------------- the photo (item 15)
  /** Takes or picks a picture and checks it on the device (type, size, resolution, a flat picture): the server and HR judge the picture itself. */
  async choosePhoto(source: 'camera' | 'file'): Promise<PhotoOutcome> {
    const result = source === 'camera' ? await this.d.files.capture(PHOTO_MAX_BYTES) : await this.d.files.pick(['image/jpeg', 'image/png'], PHOTO_MAX_BYTES);
    if (result.kind !== 'file') return result;
    const problems = photoProblems(result.file.bytes);
    return problems.length > 0 ? { kind: 'problems', problems, file: result.file } : { kind: 'ready', file: result.file };
  }

  /** Uploads the picture to the person's own record, then asks for the change (it waits for HR while the company's setting says so). Needs a connection. */
  async sendPhoto(personId: string, file: PickedFile): Promise<SendOutcome> {
    if (this.busy) return { kind: 'busy' };
    const api = this.d.api();
    const uploader = this.d.uploader();
    if (!api) return { kind: 'refused', code: 'errors.client.offline', field: null };
    if (!uploader) return { kind: 'unavailable' };
    this.busy = true;
    try {
      const fileId = await uploadPhoto(uploader, personId, file.bytes, file.name);
      const sent = await sendChange(api, { kind: 'photo', entityId: null, proposed: { fileId } });
      return { kind: 'sent', status: sent.status };
    } catch (error) {
      if (error instanceof OfflineError) return { kind: 'refused', code: 'errors.client.offline', field: null };
      return { kind: 'refused', code: refusalCode(error), field: refusedField(error) };
    } finally {
      this.busy = false;
    }
  }
}
