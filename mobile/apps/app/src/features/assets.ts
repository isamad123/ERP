// The person's own assets (S1.71c) as a feature of the build (S1.78c item 8).
import { assetsOfflineFeatures, registerAssets } from '../assets/register';
import type { AppFeature } from './types';

export const feature: AppFeature = {
  code: 'assets',
  register: (shell) => void registerAssets(shell),
  offline: assetsOfflineFeatures,
};
