// The role workspaces (My team, HR queues, executive dashboard) as a feature of the build (S1.69d item 21; S1.78c item 8).
import { registerWorkspaces, workspaceOfflineFeatures } from '../workspace/register';
import type { AppFeature } from './types';

export const feature: AppFeature = {
  code: 'workspace',
  register: (shell, ports) => void registerWorkspaces(shell, ports.clock),
  offline: workspaceOfflineFeatures,
};
