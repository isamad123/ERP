// The pay controller of the app (slice S1.68d Build items 18 to 20; FR-HRM-MOB-80, -81, PAY-40, MSEC-09, MD-27; R-1210 to R-1219). It reads the person's own pay summary, asks for a fresh proof
// when the server wants one (step-up, S1.61a: the server decides, the phone only asks for the password or a code and sends it once), opens a payslip or tax certificate in memory, and hands the
// password-protected payslip to another app only where the company allows it. It decides nothing the server decides: what a person may see, and every amount, are the server's answers.
// Nothing of pay stays on the phone unless the company set minutes for it (MD-27, `PayCache`); a file is never written to the phone's store.
import { ApiError, OfflineError, PayCache, exactJson, fetchCertificateFile, fetchPaySummaryText, fetchPayslipFile, readPaySummary } from '@erp/mobile-api-client';
import type { ApiClient, Clock, KeyValueStore, PaySummary } from '@erp/mobile-api-client';
import type { FilePort } from '../files/port';
import { refusalCode } from '../leave/controller';

export interface PayDeps {
  api(): ApiClient | null;
  store(): KeyValueStore | null;
  clock: Clock;
  files: FilePort;
}

const STEP_UP = 'errors.iam.step_up.required';

export type PayLoad =
  | { kind: 'server'; value: PaySummary }
  /** No connection, and the company lets the phone keep the last summary for a few minutes: shown with the time it was read. */
  | { kind: 'cached'; value: PaySummary; savedAt: string }
  /** The server wants a fresh proof first (MOB-81): the screen asks for the password or a code. */
  | { kind: 'needs_proof' }
  | { kind: 'offline' }
  | { kind: 'error'; code: string };

export type ProofOutcome = { kind: 'ok' } | { kind: 'failed' } | { kind: 'offline' } | { kind: 'busy' } | { kind: 'refused'; code: string };

export type FileOutcome =
  | { kind: 'file'; bytes: Uint8Array }
  | { kind: 'needs_proof' }
  | { kind: 'offline' }
  | { kind: 'busy' }
  /** The company does not let a payslip leave the app (`hrm.mobile.download_allowed_types` has no pdf). */
  | { kind: 'not_allowed' }
  | { kind: 'shared' }
  | { kind: 'share_failed' }
  | { kind: 'refused'; code: string };

export class PayController {
  private busy = false;

  constructor(private readonly d: PayDeps) {}

  private cache(): PayCache | null {
    const store = this.d.store();
    return store ? new PayCache(store) : null;
  }

  /**
   * The summary; `payslipId` picks the payslip whose breakdown is shown (the latest when null). Only the latest summary may be kept, and only for the company's minutes (0 = never, the
   * default: anything left from an earlier setting is removed at once). Without a connection the kept summary is shown while its minutes last; nothing is kept otherwise.
   */
  async load(payslipId: string | null = null): Promise<PayLoad> {
    const api = this.d.api();
    if (!api) return { kind: 'offline' };
    try {
      const text = await fetchPaySummaryText(api, { payslipId });
      const value = readPaySummary(exactJson(text));
      if (payslipId === null) await this.cache()?.save(text, value.mobile.cachePayrollMinutes, this.d.clock.now());
      return { kind: 'server', value };
    } catch (error) {
      if (error instanceof OfflineError) {
        const kept = payslipId === null ? await this.cache()?.read(this.d.clock.now()) : null;
        return kept ? { kind: 'cached', value: kept.summary, savedAt: kept.savedAt } : { kind: 'offline' };
      }
      const code = refusalCode(error);
      if (code === STEP_UP) return { kind: 'needs_proof' };
      if (error instanceof ApiError && (error.status === 401 || error.status === 403)) await this.cache()?.clear(); // a revoked phone or a person no longer allowed keeps nothing
      return { kind: 'error', code };
    }
  }

  /** Sends the proof once to the step-up endpoint; it is never kept. A wrong password is `failed`. */
  async prove(proof: { password?: string; code?: string }): Promise<ProofOutcome> {
    if (this.busy) return { kind: 'busy' };
    const api = this.d.api();
    if (!api) return { kind: 'offline' };
    this.busy = true;
    try {
      await api.stepUp(proof);
      return { kind: 'ok' };
    } catch (error) {
      if (error instanceof OfflineError) return { kind: 'offline' };
      return error instanceof ApiError && error.status === 400 ? { kind: 'failed' } : { kind: 'refused', code: refusalCode(error) };
    } finally {
      this.busy = false;
    }
  }

  private async file(read: (api: ApiClient) => Promise<Uint8Array>): Promise<FileOutcome> {
    if (this.busy) return { kind: 'busy' };
    const api = this.d.api();
    if (!api) return { kind: 'offline' };
    this.busy = true;
    try {
      return { kind: 'file', bytes: await read(api) };
    } catch (error) {
      if (error instanceof OfflineError) return { kind: 'offline' };
      const code = refusalCode(error);
      return code === STEP_UP ? { kind: 'needs_proof' } : { kind: 'refused', code };
    } finally {
      this.busy = false;
    }
  }

  /** A payslip's stored PDF, read into memory for the in-app viewer (the server writes the access log). */
  openPayslip(payslipId: string): Promise<FileOutcome> {
    return this.file((api) => fetchPayslipFile(api, payslipId, false));
  }

  /** A tax certificate's PDF, read into memory for the in-app viewer. */
  openCertificate(certificateId: string): Promise<FileOutcome> {
    return this.file((api) => fetchCertificateFile(api, certificateId));
  }

  /**
   * Hands the password-protected copy of a payslip to another app (the system's share sheet), only where the company allows a PDF to leave the app. The copy the share sheet needs is
   * deleted after; the person's slip password is needed to open it (S1.40b).
   */
  async sharePayslip(summary: PaySummary, payslipId: string, name: string): Promise<FileOutcome> {
    if (!summary.mobile.downloadAllowed) return { kind: 'not_allowed' };
    const read = await this.file((api) => fetchPayslipFile(api, payslipId, true));
    if (read.kind !== 'file') return read;
    return (await this.d.files.share({ name, contentType: 'application/pdf', bytes: read.bytes })) === 'shared' ? { kind: 'shared' } : { kind: 'share_failed' };
  }
}
