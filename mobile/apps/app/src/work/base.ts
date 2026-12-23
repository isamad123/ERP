// The shared base of the controllers of slice S1.71b (learning, performance, internal jobs, benefits and tax declarations). A read gives the server's answer or says there is no
// connection or why the server refused; an action runs one at a time (a second tap while one runs does nothing) and never decides anything the server decides.
import { ApiError, OfflineError } from '@erp/mobile-api-client';
import type { ApiClient } from '@erp/mobile-api-client';
import { refusalCode } from '../leave/controller';
import type { Loaded } from '../leave/controller';

export type { Loaded };
export { refusalCode };

export type Acted<T> = { kind: 'done'; value: T } | { kind: 'offline' } | { kind: 'busy' } | { kind: 'refused'; code: string };

/** The server asks for a fresh proof (step-up, S1.61a) before it opens the data. */
export const STEP_UP = 'errors.iam.step_up.required';

export class Guarded {
  private busy = false;

  constructor(protected readonly apiOf: () => ApiClient | null) {}

  protected async read<T>(call: (api: ApiClient) => Promise<T>): Promise<Loaded<T>> {
    const api = this.apiOf();
    if (!api) return { kind: 'offline' };
    try {
      return { kind: 'server', value: await call(api) };
    } catch (error) {
      return error instanceof OfflineError ? { kind: 'offline' } : { kind: 'error', code: refusalCode(error) };
    }
  }

  protected async act<T>(call: (api: ApiClient) => Promise<T>): Promise<Acted<T>> {
    if (this.busy) return { kind: 'busy' };
    const api = this.apiOf();
    if (!api) return { kind: 'offline' };
    this.busy = true;
    try {
      return { kind: 'done', value: await call(api) };
    } catch (error) {
      return error instanceof OfflineError ? { kind: 'offline' } : { kind: 'refused', code: refusalCode(error) };
    } finally {
      this.busy = false;
    }
  }

  /** A status the server answered as a wall of authorisation: a revoked phone or a person no longer allowed. */
  static isDenied(error: unknown): boolean {
    return error instanceof ApiError && (error.status === 401 || error.status === 403);
  }
}
