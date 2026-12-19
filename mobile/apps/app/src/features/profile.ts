// The profile function (S1.68c: payment accounts, change requests, photo) as a feature of the build (S1.78c item 8).
import { profileOfflineFeatures, registerProfile } from '../profile/register';
import type { AppFeature } from './types';

export const feature: AppFeature = {
  code: 'profile',
  register: (shell, p) => void registerProfile(shell, { clock: p.clock, newId: p.newId, files: p.files }),
  offline: profileOfflineFeatures,
};
