// "What works without a connection" (S1.65c item 16; FR-HRM-OFF-01): generated from the policy's feature list and the registered features, never typed by hand.
import { offers } from '@erp/mobile-api-client';
import type { PolicyView } from '@erp/mobile-api-client';
import type { MessageKey } from '@erp/mobile-i18n';

export type OfflineMode = 'full' | 'read_only' | 'queue' | 'online_only';

/** A feature a slice registers with how it behaves without a connection. `queue` means the action is captured on the phone and sent later (mobile command kinds capture and request). */
export interface OfflineFeature {
  code: string;
  label: MessageKey;
  feature: string;
  mode: OfflineMode;
}

export interface MatrixRow {
  code: string;
  label: MessageKey;
  mode: OfflineMode;
}

/**
 * The rows of the screen. With no offline limit set on the server (`maxOfflineHours` null) nothing is kept for offline use, so every row is `online_only` (the server refuses late
 * captures too: runbook section 3). Unlicensed features are left out (GHR-16).
 */
export function offlineMatrix(policy: PolicyView, features: readonly OfflineFeature[]): MatrixRow[] {
  return features
    .filter((f) => offers(policy, f.feature))
    .map((f) => ({ code: f.code, label: f.label, mode: policy.maxOfflineHours === null ? 'online_only' : f.mode }));
}

/** The features of the shell itself. Function screens add theirs when they register (S1.68 and later). */
export const shellOfflineFeatures: readonly OfflineFeature[] = [
  { code: 'home', label: 'matrix.home', feature: 'platform.base', mode: 'read_only' },
  { code: 'sync_status', label: 'matrix.sync_status', feature: 'platform.base', mode: 'full' },
  { code: 'settings', label: 'matrix.settings', feature: 'platform.base', mode: 'full' },
  { code: 'notifications', label: 'matrix.notifications', feature: 'platform.base', mode: 'read_only' },
];
