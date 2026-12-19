// The field tasks function (S1.70a list, calendar, one task, handover; S1.70b camera, file chooser, foreground location) as a feature of the build (S1.78c item 8).
import { registerTasks, tasksOfflineFeatures } from '../tasks/register';
import type { AppFeature } from './types';

export const feature: AppFeature = {
  code: 'tasks',
  register: (shell, p) => void registerTasks(shell, { clock: p.clock, location: p.location, files: p.files, language: p.language, newRef: p.newId, proof: p.proof }),
  offline: tasksOfflineFeatures,
};
