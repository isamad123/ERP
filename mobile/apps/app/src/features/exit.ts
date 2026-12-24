// The exit function (S1.71c) as a feature of the build (S1.78c item 8).
import { exitOfflineFeatures, registerExit } from '../exit/register';
import type { AppFeature } from './types';

export const feature: AppFeature = {
  code: 'exit',
  register: (shell, p) => void registerExit(shell, p.proof),
  offline: exitOfflineFeatures,
};
