// The work-time trail (S1.81e, CR-199 Part B2) as a feature of the build (S1.78c item 8).
import { registerTrails, trailsOfflineFeatures } from '../trails/register';
import type { AppFeature } from './types';

export const feature: AppFeature = {
  code: 'trails',
  register: (shell, p) => void registerTrails(shell, { location: p.location, language: p.language }),
  offline: trailsOfflineFeatures,
};
