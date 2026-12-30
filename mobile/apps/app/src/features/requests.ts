// The requests function (S1.71a) as a feature of the build (S1.78c item 8).
import { requestsOfflineFeatures, registerRequests } from '../requests/register';
import type { AppFeature } from './types';

export const feature: AppFeature = {
  code: 'requests',
  register: (shell, p) => void registerRequests(shell, p.files),
  offline: requestsOfflineFeatures,
};
