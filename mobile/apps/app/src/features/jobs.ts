// The internal jobs function (S1.71b) as a feature of the build (S1.78c item 8).
import { jobsOfflineFeatures, registerJobs } from '../jobs/register';
import type { AppFeature } from './types';

export const feature: AppFeature = {
  code: 'jobs',
  register: (shell) => void registerJobs(shell),
  offline: jobsOfflineFeatures,
};
