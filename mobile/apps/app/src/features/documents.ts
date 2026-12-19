// The documents and letters function (S1.68c) as a feature of the build (S1.78c item 8).
import { documentsOfflineFeatures, registerDocuments } from '../documents/register';
import type { AppFeature } from './types';

export const feature: AppFeature = {
  code: 'documents',
  register: (shell, p) => void registerDocuments(shell, { clock: p.clock, files: p.files, language: p.language, proof: p.proof }),
  offline: documentsOfflineFeatures,
};
