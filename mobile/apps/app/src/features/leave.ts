// The leave function (S1.68b: balances, requests, apply, and the approver's decision page) as a feature of the build (S1.78c item 8).
import { leaveOfflineFeatures, registerLeave } from '../leave/register';
import type { AppFeature } from './types';

export const feature: AppFeature = {
  code: 'leave',
  register: (shell, p) => void registerLeave(shell, { clock: p.clock, newId: p.newId, proof: p.proof }),
  offline: leaveOfflineFeatures,
};
