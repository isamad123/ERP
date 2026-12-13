// The customer's side of vendor support access (slice S1.63b Build item 10; routes in src/Platform/Erp.Kernel.Api/Access/SupportGrantEndpoints.cs;
// FR-ADM-SEC-09, FR-KRN-TEN-12): the vendor's requests and grants, and the administrator's approve, reject and revoke. The vendor's signed instruction
// is never part of an answer; `instructionVerified` says whether it checked.
import { requestJson } from './client';

const base = '/api/iam/support-grants';
const enc = encodeURIComponent;

export type SupportGrantStatus = 'requested' | 'approved' | 'rejected' | 'revoked' | 'expired' | 'withdrawn';

export interface SupportGrantView {
  id: string;
  grantRef: string;
  vendorName: string;
  areas: string[];
  reason: string;
  durationMinutes: number;
  requestedAt: string;
  status: SupportGrantStatus;
  decidedBy: string | null;
  decidedByName: string | null;
  decidedAt: string | null;
  decisionNote: string | null;
  expiresAt: string | null;
  revokedAt: string | null;
  lastUsedAt: string | null;
  instructionVerified: boolean;
}

export type SupportDecision = 'approve' | 'reject' | 'revoke';

/** The decisions a grant in this state offers (the server checks again). */
export function decisionsFor(status: SupportGrantStatus): SupportDecision[] {
  if (status === 'requested') return ['approve', 'reject'];
  if (status === 'approved') return ['revoke'];
  return [];
}

export const supportAccess = {
  list: (signal?: AbortSignal) => requestJson<{ items: SupportGrantView[] }>('GET', base, signal ? { signal } : {}).then((a) => a.items),
  decide: (id: string, decision: SupportDecision, note: string) =>
    requestJson<SupportGrantView>('POST', `${base}/${enc(id)}/${decision}`, { body: { note: note || null } }),
};
