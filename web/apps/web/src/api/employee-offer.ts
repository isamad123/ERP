// Hand-written client of the hire from an accepted offer (slices S1.66c and G15; FR-HRM-REC-11, FR-HRM-PAY-04): the form filled in from the candidate and the offer, the hire itself and the request for
// the pay. The salary structures come by name only; what is in them and the amounts stay with payroll (R-3466, R-3528).
import { requestJson } from './client';

export interface StructureChoice { id: string; code: string; name: Record<string, string>; problem: string | null }
export interface HirePrefill {
  offerId: string; candidateId: string; rowVersion: number; ready: boolean;
  hire: {
    person: { firstName: string | null; lastName: string | null }; contacts: { kind: string; value: string }[]; companyId: string; joiningDate: string; employeeType: string | null;
    assignment: { orgUnitId: string; positionId: string | null; gradeId: string | null; locationId: string | null; title: string; managerEmploymentId: string | null };
  };
  city: string | null; nationalId: { kind: string; last4: string | null } | null;
  profile: { education?: string[]; experience?: string[]; skills?: string[] } | null;
  /** `later`: a salary change from the offer's first day or later is recorded already, so the pay of the offer needs a day after it; `laterFrom` its day, for whoever may see it (R-3574). */
  pay: { items: number; structures: StructureChoice[]; later: boolean; laterFrom: string | null } | null;
  own: { employmentId: string; personId: string; employeeNo: string; current: boolean; sameCompany: boolean } | null;
}
/** What became of the pay of an offer (`PayStateAsync` of the server; `WebWordTests`). */
export type PayState = 'none' | 'assigned' | 'waiting_for_approval' | 'waiting_for_move' | 'move_refused' | 'later_pay' | 'failed';
/** The states in which HR may ask payroll for the pay again. */
export const canAskPay = (state: PayState | null) => state === 'failed' || state === 'later_pay';
export interface OfferHireBody { hire: unknown; structureId: string | null; reasonCode: string | null; rowVersion: number; payFrom?: string | null; move?: { kind: string; reasonCode: string; employmentId?: string } }

const at = (id: string) => `/api/hrm/recruitment/offers/${encodeURIComponent(id)}`;
export const offerHireApi = {
  /** `employee`: the employment HR names for an offer whose application does not say whose it is (R-3576). */
  prefill: (id: string, employee: string | null, signal?: AbortSignal) => requestJson<HirePrefill>('GET', `${at(id)}/hire${employee ? `?employmentId=${encodeURIComponent(employee)}` : ''}`, { ...(signal ? { signal } : {}) }),
  hire: (id: string, body: OfferHireBody) => requestJson<{ employmentId: string; move: string | null; compensation: PayState }>('POST', `${at(id)}/hire`, { body }),
  /** What stands now, read again after an answer that did not come. */
  state: (id: string) => requestJson<{ employmentId: string | null; compensationState: PayState | null; moveState: 'waiting' | 'done' | 'refused' | null; rowVersion: number }>('GET', at(id)),
  /** Asks for the pay again after the request was refused or could not be made (the hire itself stands). */
  askPay: (id: string, body: OfferHireBody) => requestJson<unknown>('POST', `${at(id)}/compensation`, { body }),
};
