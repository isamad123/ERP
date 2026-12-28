// Hand-written client of leave restrictions (slice S1.73b; FR-HRM-LVE-09): the generated list and writes of `/api/hrm/leave-restrictions`. The server checks the permission, the company's
// data scope and the database rules again; refusals are server keys shown through `useText().server(key)`.
import { requestJson } from './client';
import type { Names } from './workflow';

const enc = encodeURIComponent;

export interface RestrictionRow {
  id: string; companyId: string; code: string; nameI18n: Names; kind: 'blackout' | 'max_concurrent'; fromDate: string; toDate: string;
  appliesRule: { conditions?: { attribute: string; operator: string; values: unknown[] }[] }; leaveTypes: string[] | null; maxPeople: number | null; reason: string | null; isActive: boolean; rowVersion: number;
}
export interface RestrictionBody {
  companyId: string; code: string; nameI18n: Names; kind: string; fromDate: string; toDate: string; appliesRule: { conditions: unknown[] }; leaveTypes: string[]; maxPeople: number | null; reason: string | null; isActive: boolean; rowVersion?: number;
}

export const leaveRestrictionsApi = {
  list: async (companyId: string, signal?: AbortSignal): Promise<RestrictionRow[]> =>
    (await requestJson<{ items: RestrictionRow[] }>('GET', `/api/hrm/leave-restrictions?companyId=${enc(companyId)}&limit=200&sort=code`, { signal })).items,
  create: (body: RestrictionBody) => requestJson<RestrictionRow>('POST', '/api/hrm/leave-restrictions', { body }),
  /** Takes the restriction off the list; the row and its history stay in the database. */
  remove: (id: string, rowVersion: number) => requestJson<unknown>('DELETE', `/api/hrm/leave-restrictions/${enc(id)}?rowVersion=${rowVersion}`),
  update: (id: string, body: RestrictionBody) => requestJson<RestrictionRow>('PUT', `/api/hrm/leave-restrictions/${enc(id)}`, { body }),
};
