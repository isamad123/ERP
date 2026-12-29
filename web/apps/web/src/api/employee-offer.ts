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
  pay: { items: number; structures: StructureChoice[] } | null;
  own: { employmentId: string; personId: string; employeeNo: string; current: boolean; sameCompany: boolean } | null;
}
export type PayState = 'none' | 'assigned' | 'waiting_for_approval' | 'failed';
export interface OfferHireBody { hire: unknown; structureId: string | null; reasonCode: string | null; rowVersion: number; move?: { kind: string; reasonCode: string } }

const at = (id: string) => `/api/hrm/recruitment/offers/${encodeURIComponent(id)}`;
export const offerHireApi = {
  prefill: (id: string, signal?: AbortSignal) => requestJson<HirePrefill>('GET', `${at(id)}/hire`, { ...(signal ? { signal } : {}) }),
  hire: (id: string, body: OfferHireBody) => requestJson<{ employmentId: string; move: string | null; compensation: PayState }>('POST', `${at(id)}/hire`, { body }),
  /** Asks for the pay again after the request was refused or could not be made (the hire itself stands). */
  askPay: (id: string, body: OfferHireBody) => requestJson<unknown>('POST', `${at(id)}/compensation`, { body }),
};
