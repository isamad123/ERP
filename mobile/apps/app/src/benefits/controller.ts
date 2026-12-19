// The benefits and tax-declaration controller of the app (slice S1.71b Build items 10 and 11; FR-HRM-CMP-05, MOB-80 rules, MSEC-09, MSEC-10, OFF-01). It reads the person's own benefits
// and tax declarations and sends the submit of a declaration. Both sit behind the phone gate of pay: the server asks for a fresh proof (step-up, S1.61a) and the app only asks the person
// for their password and sends it once. Nothing of either is kept on the phone. It decides nothing the server decides: what a person may see, every amount, and whether a declaration
// may be submitted are the server's answers.
import { ApiError, OfflineError, fetchMyBenefits, fetchMyDeclarations, submitDeclaration } from '@erp/mobile-api-client';
import type { ApiClient, MyBenefits, MyDeclarations } from '@erp/mobile-api-client';
import { Guarded, STEP_UP, refusalCode } from '../work/base';
import type { Acted } from '../work/base';

/** What a read gives: the data, or that the server wants a fresh proof first, or why not. */
export type Gated<T> = { kind: 'server'; value: T } | { kind: 'needs_proof' } | { kind: 'offline' } | { kind: 'error'; code: string };

export type ProofOutcome = { kind: 'ok' } | { kind: 'failed' } | { kind: 'offline' } | { kind: 'busy' } | { kind: 'refused'; code: string };

export class BenefitsController extends Guarded {
  private proving = false;

  constructor(private readonly getApi: () => ApiClient | null) {
    super(getApi);
  }

  private async gated<T>(call: (api: ApiClient) => Promise<T>): Promise<Gated<T>> {
    const api = this.getApi();
    if (!api) return { kind: 'offline' };
    try {
      return { kind: 'server', value: await call(api) };
    } catch (error) {
      if (error instanceof OfflineError) return { kind: 'offline' };
      const code = refusalCode(error);
      return code === STEP_UP ? { kind: 'needs_proof' } : { kind: 'error', code };
    }
  }

  benefits(): Promise<Gated<MyBenefits>> {
    return this.gated((api) => fetchMyBenefits(api));
  }

  declarations(): Promise<Gated<MyDeclarations>> {
    return this.gated((api) => fetchMyDeclarations(api));
  }

  /** Sends the proof once to the step-up endpoint; it is never kept. A wrong password is `failed`. */
  async prove(proof: { password?: string; code?: string }): Promise<ProofOutcome> {
    if (this.proving) return { kind: 'busy' };
    const api = this.getApi();
    if (!api) return { kind: 'offline' };
    this.proving = true;
    try {
      await api.stepUp(proof);
      return { kind: 'ok' };
    } catch (error) {
      if (error instanceof OfflineError) return { kind: 'offline' };
      return error instanceof ApiError && error.status === 400 ? { kind: 'failed' } : { kind: 'refused', code: refusalCode(error) };
    } finally {
      this.proving = false;
    }
  }

  /** Sends a draft declaration for verification (needs a connection). The server checks the lines and their proofs again. */
  submit(taxYear: number, employmentId: string | null): Promise<Acted<void>> {
    return this.act((api) => submitDeclaration(api, taxYear, employmentId));
  }
}
