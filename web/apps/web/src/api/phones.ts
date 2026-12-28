// The phones registered for the mobile app (slice S1.61a; FR-KRN-SYN-01, FR-HRM-MOB-24, MOB-25, MOB-28): the administrators' list of one person's phones and
// the decisions trust, block and revoke (the revoke ends the phone's sessions and erases the app's data at its next connection). The installation
// identifier is never part of an answer.
import { requestJson } from './client';

export type TrustState = 'pending' | 'trusted' | 'blocked' | 'revoked';

export interface DeviceLine {
  id: string;
  userId: string;
  userName: string | null;
  platform: string;
  appVersion: string;
  osVersion: string | null;
  model: string | null;
  label: string | null;
  trustState: TrustState;
  riskSignals: string[];
  riskFlaggedAt: string | null;
  registeredAt: string;
  lastSeenAt: string;
  lastSyncAt: string | null;
  clockSkewSeconds: number | null;
  trustDecidedAt: string | null;
  revokedAt: string | null;
  revokedReason: string | null;
  wipeRequestedAt: string | null;
  wipeConfirmedAt: string | null;
  isCurrent: boolean;
  pendingTrustRequestId: string | null;
}

export interface DevicePage {
  items: DeviceLine[];
  next: string | null;
}

export type DeviceDecision = 'trust' | 'block' | 'revoke';

/** A decision answer: nothing (done) or the request that waits for a second administrator. */
export interface DeviceDecisionAnswer {
  outcome: 'pending';
  requestId: string;
}

const id = (value: string) => encodeURIComponent(value);

export const phones = {
  ofUser: (userId: string) => requestJson<DevicePage>('GET', `/api/iam/devices?userId=${id(userId)}&limit=200`),
  /** The signed-in person's own phones (S1.61a; page S1.99); removing one ends its sign-in and tells the app to erase its data. */
  mine: () => requestJson<DeviceLine[]>('GET', '/api/iam/me/devices'),
  removeMine: (deviceId: string) => requestJson<unknown>('POST', `/api/iam/me/devices/${id(deviceId)}/revoke`, { body: { reason: null } }),
  decide: (deviceId: string, decision: DeviceDecision, reason: string) =>
    requestJson<DeviceDecisionAnswer | undefined>('POST', `/api/iam/devices/${id(deviceId)}/${decision}`, { body: { reason } }),
};

/** The decisions an administrator may take on a phone in its state (the server checks them again). */
export function decisionsFor(state: TrustState): DeviceDecision[] {
  switch (state) {
    case 'pending': return ['trust', 'block', 'revoke'];
    case 'trusted': return ['block', 'revoke'];
    case 'blocked': return ['trust', 'revoke'];
    default: return [];
  }
}
