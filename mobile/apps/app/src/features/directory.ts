// The directory function (S1.71a) as a feature of the build (S1.78c item 8).
import { directoryOfflineFeatures, registerDirectory } from '../directory/register';
import type { AppFeature } from './types';

export const feature: AppFeature = {
  code: 'directory',
  register: (shell) => void registerDirectory(shell),
  offline: directoryOfflineFeatures,
};
