// The person's own grievances (S1.71c) as a feature of the build (S1.78c item 8).
import { casesOfflineFeatures, registerCases } from '../cases/register';
import type { AppFeature } from './types';

export const feature: AppFeature = {
  code: 'cases',
  register: (shell) => void registerCases(shell),
  offline: casesOfflineFeatures,
};
