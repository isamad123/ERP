// The learning function (S1.71b) as a feature of the build (S1.78c item 8).
import { learningOfflineFeatures, registerLearning } from '../learning/register';
import type { AppFeature } from './types';

export const feature: AppFeature = {
  code: 'learning',
  register: (shell, p) => void registerLearning(shell, { clock: p.clock }),
  offline: learningOfflineFeatures,
};
