// The performance function (S1.71b: goals, reviews, the person's own result) as a feature of the build (S1.78c item 8).
import { performanceOfflineFeatures, registerPerformance } from '../performance/register';
import type { AppFeature } from './types';

export const feature: AppFeature = {
  code: 'performance',
  register: (shell, p) => void registerPerformance(shell, { clock: p.clock }),
  offline: performanceOfflineFeatures,
};
