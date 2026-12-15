// Registers the leave function with the shell (slice S1.68b; S1.65c's contract: a slice registers its screens, its offline behaviour and its home card, never a new shell).
import { createElement } from 'react';
import type { Clock } from '@erp/mobile-api-client';
import type { OfflineFeature } from '../shell/offlineMatrix';
import type { ShellRuntime } from '../shell/runtime';
import type { ProofController } from '../files/proof';
import { LeaveController } from './controller';
import { LeaveDecisionScreen, LeaveScreen } from './screens';

/**
 * What works without a connection (MD-08, OFF-01): a draft is kept on the phone (the person's form values only); balances, the history, the effect on the balance, sending,
 * cancelling and an approver's decision all need the server, which holds the balance and the rules.
 */
export const leaveOfflineFeatures: readonly OfflineFeature[] = [
  { code: 'leave.draft', label: 'lv.matrix.draft', feature: 'hrm.core', mode: 'full' },
  { code: 'leave.summary', label: 'lv.matrix.summary', feature: 'hrm.core', mode: 'online_only' },
  { code: 'leave.history', label: 'lv.matrix.history', feature: 'hrm.core', mode: 'online_only' },
  { code: 'leave.apply', label: 'lv.matrix.apply', feature: 'hrm.core', mode: 'online_only' },
  { code: 'leave.decision', label: 'lv.matrix.decision', feature: 'hrm.core', mode: 'online_only' },
];

export function registerLeave(runtime: ShellRuntime, deps: { clock: Clock; newId: () => string; proof?: ProofController }): LeaveController {
  const controller = new LeaveController({ api: () => runtime.client, store: () => runtime.keyValues, clock: deps.clock, newId: deps.newId });
  // `leave` is the tab; a link to one request (`/time/leave/requests/<id>`) opens that request. `leave.decision` is the approver's page: the approvals inbox links it with the task's id.
  runtime.screens.register('leave', (id) => createElement(LeaveScreen, { controller, requestId: id, proof: deps.proof, key: id ?? 'none' }));
  runtime.screens.register('leave.decision', (id) => (id ? createElement(LeaveDecisionScreen, { controller, taskId: id, key: id }) : null));
  return controller;
}
