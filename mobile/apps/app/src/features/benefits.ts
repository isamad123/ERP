// The benefits and tax declaration function (S1.71b) as a feature of the build (S1.78c item 8).
import { benefitsOfflineFeatures, registerBenefits } from '../benefits/register';
import type { AppFeature } from './types';

export const feature: AppFeature = {
  code: 'benefits',
  register: (shell) => void registerBenefits(shell),
  offline: benefitsOfflineFeatures,
};
