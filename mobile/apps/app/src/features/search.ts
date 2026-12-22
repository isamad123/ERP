// The search function (S1.71a) as a feature of the build (S1.78c item 8).
import { searchOfflineFeatures, registerSearch } from '../search/register';
import type { AppFeature } from './types';

export const feature: AppFeature = {
  code: 'search',
  register: (shell) => void registerSearch(shell),
  offline: searchOfflineFeatures,
};
