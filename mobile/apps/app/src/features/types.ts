// What a function of the app gives the shell (S1.78c item 8, CR-171): its screens through `runtime.screens.register` (inside `register`) and its offline behaviour.
// A build chooses its functions by the module list `chosen.g.ts` (scripts/features.mjs), never by a branch inside a function; the licence check at run time is unchanged.
import type { ComponentType } from 'react';
import type { Clock } from '@erp/mobile-api-client';
import type { LocationPort } from '../attendance/location';
import type { FilePort } from '../files/port';
import type { ProofController } from '../files/proof';
import type { OfflineFeature } from '../shell/offlineMatrix';
import type { ShellRuntime } from '../shell/runtime';

/** The phone's parts a function may use (the same ports App.tsx passed to each function before S1.78c). */
export interface FeaturePorts {
  clock: Clock;
  location: LocationPort;
  files: FilePort;
  language: () => string;
  newId: () => string;
  proof: ProofController;
}

/** The stack spike's check screen: only in the package of the device workflow (S1.76b, R-2310); null in every other build. */
export type TechnologyCheckScreen = ComponentType<{ onClose?: () => void }>;

export interface AppFeature {
  /** The code a private build names in ERP_FEATURES (scripts/features.mjs). */
  code: string;
  register(shell: ShellRuntime, ports: FeaturePorts): void;
  offline: readonly OfflineFeature[];
}
