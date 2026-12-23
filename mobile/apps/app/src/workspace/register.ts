// Registers the role workspaces with the shell (slice S1.69d item 21; S1.65c's contract: a slice registers its screens and its offline behaviour, never a new shell). The shell's My view /
// workspace switch (MUX-02) shows a workspace only to a person whose role has it, when it is registered and licensed; the screens load when first opened and the company may switch one off
// for phones (`hrm.ssp.workspace.<code>.mobile`).
import { createElement } from 'react';
import type { Clock } from '@erp/mobile-api-client';
import type { OfflineFeature } from '../shell/offlineMatrix';
import type { ShellRuntime } from '../shell/runtime';
import { WorkspaceController } from './controller';
import type { ExecutiveWorkspace as ExecutiveType, HrWorkspace as HrType, ManagerWorkspace as ManagerType } from './screens';

/**
 * What works without a connection (WSP-32, OFF-01): the last executive dashboard is shown from the phone's copy with its time (aggregated tiles only, never pay or a drill-down); the team's
 * day, the approvals, the HR queues, the definitions and the site counts are the company's and need a connection.
 */
export const workspaceOfflineFeatures: readonly OfflineFeature[] = [
  { code: 'workspace.team', label: 'ws.matrix.team', feature: 'hrm.core', mode: 'online_only' },
  { code: 'workspace.approvals', label: 'ws.matrix.approvals', feature: 'hrm.core', mode: 'online_only' },
  { code: 'workspace.hr', label: 'ws.matrix.hr', feature: 'hrm.core', mode: 'online_only' },
  { code: 'workspace.executive', label: 'ws.matrix.executive', feature: 'hrm.core', mode: 'read_only' },
];

export function registerWorkspaces(runtime: ShellRuntime, clock: Clock): WorkspaceController {
  const controller = new WorkspaceController(() => runtime.client, { store: () => runtime.keyValues, clock });
  const timeZone = () => runtime.state.timeZone;
  // eslint-disable-next-line @typescript-eslint/no-require-imports -- the screens are loaded when first opened
  const load = () => require('./screens') as { ManagerWorkspace: typeof ManagerType; HrWorkspace: typeof HrType; ExecutiveWorkspace: typeof ExecutiveType };
  runtime.screens.register('workspace.manager', () => createElement(load().ManagerWorkspace, { controller, timeZone }));
  runtime.screens.register('workspace.hr', () => createElement(load().HrWorkspace, { controller, timeZone }));
  runtime.screens.register('workspace.executive', () => createElement(load().ExecutiveWorkspace, { controller, timeZone }));
  return controller;
}
