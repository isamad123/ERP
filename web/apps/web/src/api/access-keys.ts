// The keys page (S1.74a1, S1.74a2, screen S1.74d3; FR-ADM-SEC-04, R-1265, R-1380). Never key material: versions and dates only.
import { requestJson } from './client';

export interface KeyStatus { purpose: string; version: string; since: string | null; rotationDue: string | null; overdue: boolean; rotatedBy: string; count: number | null }
export interface KeyRotation {
  requestId: string; requestStatus: string; requestedAt: string; jobStatus: string | null; progressPct: number | null; fromVersion: number | null; toVersion: number | null;
  reencrypted: number | null; keptLocked: number | null; keptUnreadable: number | null; columnsNotCovered: string[];
}
export interface KeysPage { at: string; rotationDays: number; keys: KeyStatus[]; fieldKeyRotationAllowed: boolean; fieldKeyRotation: KeyRotation | null }

export const keysApi = {
  read: () => requestJson<KeysPage>('GET', '/api/iam/keys'),
  rotate: (reason: string) => requestJson<unknown>('POST', '/api/iam/keys/field-key/rotation', { body: { reason } }),
};
